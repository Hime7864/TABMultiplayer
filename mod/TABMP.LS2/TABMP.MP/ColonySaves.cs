using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using DXVision;
using HarmonyLib;
using TABMP.Game;

namespace TABMP.MP;

/// <summary>
/// mc42 (step 7): manual saves of a multi-colony game keep both colonies.
///
/// The game's save (.zxsav) holds the level state the accessor gives outside the simulation and every entity, but not
/// the other colonies' own states (Colonies) or who owns what (Ownership): entity ids change with a save and load, so
/// both are carried by type and position, as the resync already does through start.bin. With colonies on, every save
/// (Class39.method_25: the game's Save, Save and exit, the auto-save) also writes "&lt;save&gt;.tabmp" beside it - the
/// owners, the other colonies' states, and who played each seat - in start.bin's format. Loading a save
/// (Class39.method_30, the launcher's "Load a save" or the game's own load) marks its .tabmp; the next session the host
/// starts (not a resync) takes it as the carry, so start.bin passes it to the other players.
/// <para>Seats are given by role and join order (the host is player 0), so the players of a loaded save may sit in other
/// seats than when it was saved. At the lockstep's start the host gives every saved colony back to the player who had it
/// (by player name: the Steam name, or the launcher's name without Steam), a player who isn't in the save a colony
/// nobody here had, and sends that with Begin so every PC moves the carry the same way (<see cref="BeginSeats"/>).</para>
/// </summary>
public static class ColonySaves
{
	private const int Magic = 0x53504D54;

	/// <summary>The seats' tag: after the team panel's section in a .tabmp, and at the end of the Begin message.</summary>
	private const int SeatsMagic = 0x54414553;

	/// <summary>The loaded save's .tabmp (taken by the next session start), and the save's file name (for the log).</summary>
	private static string _pending;

	private static string _loaded;

	/// <summary>Host: who had each seat in the loaded save (its .tabmp), until the session's start; null: not known.</summary>
	private static string[] _savedSeats;

	/// <summary>Who plays (or played) each seat's colony in this game - the host's table, sent with Begin, so the same on
	/// every PC. Every save's .tabmp keeps it.</summary>
	private static string[] _seatNames;

	/// <summary>Host: the seats decided at the last Begin ([the save's seat] = the seat now; null: the same), sent with it.</summary>
	private static int[] _map;

	/// <summary>Client: the seats and the seat names received with Begin.</summary>
	private static int[] _rxMap;

	private static string[] _rxNames;

	public static void Patch(Harmony h)
	{
		try
		{
			h.Patch(G.M("Class39::method_25"), new HarmonyMethod(typeof(ColonySaves), "Save_Prefix"), null, null, new HarmonyMethod(typeof(ColonySaves), "Save_Finalizer"));
			h.Patch(G.M("Class39::method_30"), new HarmonyMethod(typeof(ColonySaves), "Load_Prefix"));
			Log.Info("Colony saves: saves of a multi-colony game also keep the other colonies, the owners and the seats (<save>.tabmp)");
		}
		catch (Exception e)
		{
			Log.Error("Colony saves: patching failed - saves keep only the first colony", e);
		}
	}

	/// <summary>
	/// The .tabmp beside a save, named as the game names the .zxsav (Class39.method_25 and method_30): the name's
	/// extension changed, in the save folder - "Co-op 1.5" is saved as "Co-op 1.zxsav", so its colonies go to "Co-op 1.tabmp".
	/// </summary>
	private static string SidecarFor(string name)
	{
		if (string.IsNullOrEmpty(name))
		{
			name = "Game";
		}
		return Path.Combine(Session.SaveDir(), Path.ChangeExtension(Path.GetFileName(name), ".tabmp"));
	}

	/// <summary>The .tabmp of a save being loaded: the game loads a name ending in .zxsav as it is, any other from the save folder.</summary>
	private static string SidecarForLoad(string name)
	{
		if (name.EndsWith(".zxsav", StringComparison.Ordinal) && Path.IsPathRooted(name))
		{
			return Path.ChangeExtension(name, ".tabmp");
		}
		return SidecarFor(name);
	}

	/// <summary>
	/// Class39.method_25(name, then, withWindow, gather): the real save (not the window that calls it again).
	/// <para>The game gathers the level's buildings, units and zombies into "the" colony state (ZXLevelState.vmethod_0,
	/// through the accessor Colonies patches) and writes the game state's own one (player 0's). On a client the accessor
	/// answered with the client's colony copy, so a client's save kept the units of the last start state (its last load)
	/// and no zombies at all - and its .tabmp, made from the live game, no longer matched it. The save runs as player 0, so
	/// the gathered state is the one written.</para>
	/// </summary>
	private static void Save_Prefix(string __0, bool __2, out int __state)
	{
		__state = -1;
		if (__2)
		{
			return;
		}
		if (Colonies.On)
		{
			__state = Ownership.Enter(0);
		}
		try
		{
			string text = DXHelper_Path.FixFileName(__0) ?? "Game";
			string path = SidecarFor(text);
			if (string.Equals(Path.GetFileNameWithoutExtension(path), Session.RecSave, StringComparison.OrdinalIgnoreCase))
			{
				return;
			}
			// mc43: also right after the session (the game's "save and exit" saves again once the level is left: mc42
			// emptied the .tabmp there) - the colonies are still in memory; a single-colony game writes nothing (a
			// stale .tabmp beside a single-colony save is ignored at the load: its owners match nothing there)
			if (!Ownership.On)
			{
				return;
			}
			Ownership.SnapshotForSave();
			Colonies.SnapshotForSave();
			WaveSplit.SnapshotForSave();
			TeamHud.SnapshotForSave(resync: true);
			if (Ownership.CarryCount == 0)
			{
				Log.Info("Colony saves: \"" + text + "\" - no owners to keep (not a multi-colony game any more); its .tabmp is left as it is");
				return;
			}
			string[] array = SeatsForSave();
			using (BinaryWriter binaryWriter = new BinaryWriter(File.Create(path)))
			{
				binaryWriter.Write(Magic);
				binaryWriter.Write(1);
				Ownership.Write(binaryWriter);
				Colonies.Write(binaryWriter);
				WaveSplit.Write(binaryWriter);
				TeamHud.Write(binaryWriter);
				WriteNames(binaryWriter, array);
			}
			Log.Info($"Colony saves: \"{text}\" saved with its colonies: {Ownership.CarryCount} owners, seats {SeatsText(array)} ({new FileInfo(path).Length} bytes in {Path.GetFileName(path)})");
		}
		catch (Exception ex)
		{
			Log.Warn("Colony saves: writing the colonies beside \"" + __0 + "\" failed: " + ex.Message);
		}
	}

	private static Exception Save_Finalizer(Exception __exception, int __state)
	{
		if (__state >= 0)
		{
			Ownership.Restore(__state);
		}
		return __exception;
	}

	/// <summary>Class39.method_30(name): a save is being loaded - its .tabmp is taken by the next session's start.</summary>
	private static void Load_Prefix(string __0)
	{
		try
		{
			string text = __0 ?? "";
			string fileName = Path.GetFileName(text);
			if (fileName.EndsWith(".zxcampaign", StringComparison.OrdinalIgnoreCase) || string.Equals(Path.GetFileNameWithoutExtension(fileName), Session.RecSave, StringComparison.OrdinalIgnoreCase))
			{
				return;
			}
			string text2 = SidecarForLoad(text);
			_loaded = fileName;
			_pending = ((File.Exists(text2) && new FileInfo(text2).Length > 8) ? text2 : null);
			Log.Info("Colony saves: loading \"" + fileName + "\" - " + ((_pending != null) ? ("its colonies come from " + Path.GetFileName(text2)) : ("no " + Path.GetFileName(text2) + " beside it (a single-colony save, or saved without TABMP)")));
		}
		catch (Exception ex)
		{
			_pending = null;
			Log.Warn("Colony saves: " + ex.Message);
		}
	}

	/// <summary>A new game: no save's colonies.</summary>
	public static void Clear()
	{
		_pending = null;
		_loaded = null;
		_savedSeats = null;
		_seatNames = null;
		_map = null;
	}

	/// <summary>
	/// Session.StartRecording, after the owners' and colonies' snapshots, on the host's first start of a session (not a
	/// resync): the level is a new one (a new game or a loaded save), so whatever the tables hold is from a game played
	/// before in this run, whose entity ids now belong to other entities - it is dropped. A loaded save's .tabmp becomes
	/// the carry written to start.bin, if its owners are this save's.
	/// </summary>
	public static void TakePending()
	{
		string pending = _pending;
		string loaded = _loaded;
		_pending = null;
		_loaded = null;
		int carried = Ownership.CarryCount;
		if (Ownership.On || carried > 0)
		{
			Log.Info($"Colony saves: a new level - the owners and colonies left from the previous game in this run are dropped ({carried} owners)");
		}
		Ownership.Reset();
		Colonies.Reset();
		WaveSplit.Reset();
		_savedSeats = null;
		_seatNames = null;
		_map = null;
		List<DXEntity> all = Engine.Entities(DXGame.Current);
		int num = all.Count((DXEntity e) => e != null && !e.Disposed && e.GetType().Name == "CommandCenter");
		if (pending == null)
		{
			if (loaded != null && num >= 2)
			{
				Log.Warn($"Colony saves: the loaded save \"{loaded}\" has {num} command centers but no colonies file - who owns what can't be restored: the command centers in id order become players 0, 1, ... and every other building and unit goes to the nearest command center's player");
			}
			return;
		}
		string fileName = Path.GetFileName(pending);
		try
		{
			using BinaryReader binaryReader = new BinaryReader(File.OpenRead(pending));
			if (binaryReader.ReadInt32() != Magic || binaryReader.ReadInt32() != 1)
			{
				Log.Warn("Colony saves: " + fileName + " isn't a colonies file of this version - ignored");
				return;
			}
			Ownership.Read(binaryReader);
			int carryCount = Ownership.CarryCount;
			int num2 = Ownership.CarryMatches(all);
			// a .tabmp left beside a later save of another game under the same name (a single-colony game, or one saved
			// without TABMP, writes none) matches next to nothing there; a save of this game matches most of it
			if (carryCount == 0 || num2 * 4 < carryCount)
			{
				Ownership.Reset();
				Log.Warn($"Colony saves: {fileName} isn't this save's - only {num2} of its {carryCount} owners match a building or unit of the loaded game ({num} command centers); ignored: the command centers in id order become players 0, 1, ... and everything else goes to the nearest one's player");
				return;
			}
			Colonies.Read(binaryReader);
			WaveSplit.Read(binaryReader);
			TeamHud.Read(binaryReader);
			_savedSeats = ReadNames(binaryReader);
			Log.Info($"Colony saves: the save's colonies and owners carried into this session ({fileName}): {num2} of {carryCount} owners match the loaded game, {num} command centers; seats in the save: " + ((_savedSeats != null) ? SeatsText(_savedSeats) : "not kept (saved by an older TABMP): every colony stays with the seat number it had - the host is player 0"));
			if (num2 * 10 < carryCount * 9)
			{
				Log.Warn($"Colony saves: {carryCount - num2} of the save's {carryCount} owners match nothing in the loaded game - its .zxsav doesn't hold the game its .tabmp was made from (a client's save made before the client-save fix kept the units of that player's last start state); those buildings and units are missing or go to the nearest command center's player");
			}
		}
		catch (Exception ex)
		{
			Ownership.Reset();
			Colonies.Reset();
			WaveSplit.Reset();
			// (the team panel's losses start from zero)
			TeamHud.SnapshotForSave(resync: false);
			_savedSeats = null;
			Log.Warn("Colony saves: reading " + fileName + " failed: " + ex.Message + " - owners by the nearest command center");
		}
	}

	/// <summary>
	/// Session.BeginLockstep, before the owners and colonies are rebuilt (every PC, a resync too): the seats of a loaded
	/// save's colonies in this game. The host decides (from the save's seat names and the players now) and keeps the
	/// decision in the recording's header (<paramref name="headerDir"/>) for a replay; a client takes what came with Begin
	/// (<see cref="ReadSeats"/>); a replay the header's (<paramref name="recorded"/>). The carried owners, colony states,
	/// wave split and losses then move to those seats.
	/// </summary>
	public static void BeginSeats(string recorded, string headerDir)
	{
		string[] saved = _savedSeats;
		_savedSeats = null;
		Session instance = Session.Instance;
		int[] map;
		string who;
		if (instance != null && instance.IsClient)
		{
			map = _rxMap;
			_seatNames = _rxNames;
			_rxMap = null;
			_rxNames = null;
			who = "the host's decision";
		}
		else if (recorded != null)
		{
			map = ParseMap(recorded);
			who = "the recording's";
		}
		else
		{
			List<(int seat, string name)> list = Players(instance);
			map = null;
			_seatNames = ((saved != null) ? Decide(saved, list, out map) : Merge(_seatNames, list));
			who = "decided here";
			if (map != null && headerDir != null && !Same(map))
			{
				try
				{
					File.AppendAllText(Path.Combine(headerDir, "header.txt"), "seats=" + string.Join(",", map) + "\r\n");
				}
				catch (Exception ex)
				{
					Log.Warn("Colony saves: the seats couldn't go into the recording's header: " + ex.Message);
				}
			}
		}
		_map = map;
		if (map == null || Same(map))
		{
			if (map != null || saved != null)
			{
				Log.Info("Seats: every saved colony stays at its seat number (" + who + "); players " + SeatsText(_seatNames));
			}
			return;
		}
		Ownership.Reseat(map);
		Colonies.Reseat(map);
		WaveSplit.Reseat(map);
		TeamHud.Reseat(map);
		Log.Info("Seats: the save's colonies move (" + who + "): " + string.Join(", ", map.Select((int q, int s) => $"the save's player {s} -> player {q}")) + "; players " + SeatsText(_seatNames));
	}

	/// <summary>The host's Begin message, at its end: the seats decided (<see cref="BeginSeats"/>) and the seat names.</summary>
	public static void WriteSeats(BinaryWriter w)
	{
		int[] array = _map ?? new int[0];
		string[] array2 = _seatNames ?? new string[0];
		w.Write(SeatsMagic);
		w.Write((byte)Math.Min(array.Length, 255));
		for (int i = 0; i < array.Length && i < 255; i++)
		{
			w.Write((byte)array[i]);
		}
		w.Write((byte)Math.Min(array2.Length, 255));
		for (int j = 0; j < array2.Length && j < 255; j++)
		{
			w.Write(array2[j] ?? "");
		}
	}

	/// <summary>A client's Begin message, after the start parameters: the host's seats (none from an older host).</summary>
	public static void ReadSeats(BinaryReader r)
	{
		_rxMap = null;
		_rxNames = null;
		try
		{
			Stream baseStream = r.BaseStream;
			if (baseStream.Length - baseStream.Position < 6 || r.ReadInt32() != SeatsMagic)
			{
				return;
			}
			int[] array = new int[r.ReadByte()];
			for (int i = 0; i < array.Length; i++)
			{
				array[i] = r.ReadByte();
			}
			string[] array2 = new string[r.ReadByte()];
			for (int j = 0; j < array2.Length; j++)
			{
				array2[j] = Norm(r.ReadString());
			}
			_rxMap = ((array.Length > 0 && array.Distinct().Count() == array.Length) ? array : null);
			_rxNames = array2;
		}
		catch (Exception ex)
		{
			Log.Warn("Colony saves: the host's seats couldn't be read: " + ex.Message);
		}
	}

	/// <summary>
	/// The host's seats for a loaded save: <paramref name="map"/>[the save's seat] = the seat now. A player gets the colony
	/// saved under their name; a player who isn't in the save (or under another name) the colony of their own seat number
	/// if nobody here had it, else the first one nobody here had; the colonies of players who aren't here go to seat
	/// numbers nobody plays. Returns the seat names now.
	/// </summary>
	private static string[] Decide(string[] saved, List<(int seat, string name)> players, out int[] map)
	{
		int num = saved.Length;
		map = Enumerable.Repeat(-1, num).ToArray();
		List<(int seat, string name)> list = new List<(int, string)>();
		foreach (var player in players)
		{
			int num2 = -1;
			for (int i = 0; i < num; i++)
			{
				if (player.name.Length > 0 && map[i] < 0 && string.Equals(saved[i], player.name, StringComparison.OrdinalIgnoreCase))
				{
					num2 = i;
					break;
				}
			}
			if (num2 >= 0)
			{
				map[num2] = player.seat;
			}
			else
			{
				list.Add(player);
			}
		}
		foreach (var item in list)
		{
			int num3 = ((item.seat < num && map[item.seat] < 0) ? item.seat : Array.IndexOf(map, -1));
			if (num3 < 0)
			{
				Log.Warn($"Seats: no colony left for {Label(item.name)} (player {item.seat}): the save has {num} colonies");
				continue;
			}
			map[num3] = item.seat;
			Log.Info($"Seats: {Label(item.name)} isn't in the save - takes the save's player {num3}'s colony" + ((saved[num3].Length > 0) ? (" (" + saved[num3] + "'s, who isn't here)") : ""));
		}
		HashSet<int> hashSet = new HashSet<int>(players.Select(((int seat, string name) p) => p.seat).Concat(map.Where((int q) => q >= 0)));
		int num4 = 0;
		for (int j = 0; j < num; j++)
		{
			if (map[j] < 0)
			{
				while (hashSet.Contains(num4))
				{
					num4++;
				}
				map[j] = num4;
				hashSet.Add(num4);
				Log.Info($"Seats: the save's player {j} ({Label(saved[j])}) isn't here - the colony goes to player {num4}, nobody's seat now");
			}
		}
		int num5 = Math.Max(map.DefaultIfEmpty(-1).Max(), players.Select(((int seat, string name) p) => p.seat).DefaultIfEmpty(-1).Max()) + 1;
		string[] array = Enumerable.Repeat("", num5).ToArray();
		for (int k = 0; k < num; k++)
		{
			array[map[k]] = saved[k];
		}
		foreach (var player2 in players)
		{
			if (player2.name.Length > 0)
			{
				array[player2.seat] = player2.name;
			}
		}
		return array;
	}

	/// <summary>The seat names without a save's: the ones before (this level's, at a resync) with the players now on top.</summary>
	private static string[] Merge(string[] before, List<(int seat, string name)> players)
	{
		int num = Math.Max(before?.Length ?? 0, players.Select(((int seat, string name) p) => p.seat).DefaultIfEmpty(-1).Max() + 1);
		string[] array = Enumerable.Repeat("", num).ToArray();
		before?.CopyTo(array, 0);
		foreach (var player in players)
		{
			if (player.name.Length > 0)
			{
				array[player.seat] = player.name;
			}
		}
		return array;
	}

	/// <summary>This game's players (seat, name), the host first.</summary>
	private static List<(int seat, string name)> Players(Session s)
	{
		int[] source = ((s?.Lock is LockstepN lockstepN) ? lockstepN.Players : ((s != null && s.Coop) ? new int[2] { 0, 1 } : new int[1] { s?.Me ?? 0 }));
		return source.Select((int q) => (q, Norm(s?.PlayerNameOf(q)))).ToList();
	}

	/// <summary>Who had each colony, for a save's .tabmp: this game's seat table, or (no session start yet) the names known.</summary>
	private static string[] SeatsForSave()
	{
		string[] array = new string[Math.Max(Colonies.Players, Ownership.CarrySeats)];
		for (int i = 0; i < array.Length; i++)
		{
			array[i] = ((_seatNames != null) ? ((i < _seatNames.Length) ? _seatNames[i] : "") : Norm(Session.Instance?.PlayerNameOf(i)));
		}
		return array;
	}

	private static void WriteNames(BinaryWriter w, string[] names)
	{
		w.Write(SeatsMagic);
		w.Write(names.Length);
		foreach (string value in names)
		{
			w.Write(value ?? "");
		}
	}

	/// <summary>The seats section of a .tabmp; null in one saved before it existed.</summary>
	private static string[] ReadNames(BinaryReader r)
	{
		Stream baseStream = r.BaseStream;
		if (baseStream.Length - baseStream.Position < 8 || r.ReadInt32() != SeatsMagic)
		{
			return null;
		}
		int num = r.ReadInt32();
		if (num <= 0 || num > 255)
		{
			return null;
		}
		string[] array = new string[num];
		for (int i = 0; i < num; i++)
		{
			array[i] = Norm(r.ReadString());
		}
		return array;
	}

	/// <summary>A player name as every PC has it (the protocol cuts names to 24 characters, without control characters).</summary>
	private static string Norm(string name)
	{
		string text = new string((name ?? "").Where((char ch) => !char.IsControl(ch)).ToArray()).Trim();
		if (text.Length <= 24)
		{
			return text;
		}
		return text.Substring(0, 24);
	}

	private static bool Same(int[] map)
	{
		for (int i = 0; i < map.Length; i++)
		{
			if (map[i] != i)
			{
				return false;
			}
		}
		return true;
	}

	private static int[] ParseMap(string text)
	{
		if (string.IsNullOrEmpty(text))
		{
			return null;
		}
		try
		{
			int[] array = text.Split(',').Select((string v) => int.Parse(v.Trim(), System.Globalization.CultureInfo.InvariantCulture)).ToArray();
			return (array.All((int q) => q >= 0 && q <= 250) && array.Distinct().Count() == array.Length) ? array : null;
		}
		catch (FormatException)
		{
			return null;
		}
	}

	private static string Label(string name)
	{
		if (!string.IsNullOrEmpty(name))
		{
			return name;
		}
		return "(name not known)";
	}

	private static string SeatsText(string[] names)
	{
		if (names == null || names.Length == 0)
		{
			return "(none known)";
		}
		return string.Join(", ", names.Select((string n, int i) => $"{i} {Label(n)}"));
	}
}
