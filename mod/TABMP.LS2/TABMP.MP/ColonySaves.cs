using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using DXVision;
using HarmonyLib;
using TABMP.Game;
using TABMP.Net;
using TABMP.Sim;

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
/// <para>The .tabmp also keeps the level's teams (<see cref="ColonyMap.Table"/>: each colony's colour and who played it),
/// so a reload keeps them: colony ids never move; at the lockstep's start the host gives every player the colony saved
/// under their name (the Steam name, or the launcher's name without Steam), and the others the colony of their colour or
/// one nobody here plays (<see cref="ColonyMap"/>). A .tabmp saved before teams is read as one colony per seat.</para>
/// </summary>
public static class ColonySaves
{
	private const int Magic = 0x53504D54;

	/// <summary>The old seats' tag (seat n = player n's colony, before teams): read only.</summary>
	private const int SeatsMagic = 0x54414553;

	/// <summary>The teams' tag: after the team panel's section in a .tabmp.</summary>
	private const int TeamsMagic = 0x534D4554;

	/// <summary>The loaded save's .tabmp (taken by the next session start), and the save's file name (for the log).</summary>
	private static string _pending;

	private static string _loaded;

	/// <summary>Host: a loaded save's .tabmp waits for the session's start (its teams aren't known before).</summary>
	public static bool LoadPending => _pending != null;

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
	internal static string SidecarFor(string name)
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
	private static bool Save_Prefix(string __0, bool __2, out int __state)
	{
		__state = -1;
		if (__2)
		{
			return true;
		}
		// The game pauses around its save, and that pause waits for the running tick. In a co-op game the pause is
		// skipped (PauseGate), so the wait is made here: the save reads the game between two ticks.
		if (Session.LockstepRunning && DXGame.Current != null)
		{
			try
			{
				Driver.WaitForSimulation();
			}
			catch (Exception e)
			{
				Log.Error("Save skipped: the simulation did not reach a safe boundary", e);
				return false;
			}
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
				return true;
			}
			// mc43: also right after the session (the game's "save and exit" saves again once the level is left: mc42
			// emptied the .tabmp there) - the colonies are still in memory; a single-colony game writes nothing (a
			// stale .tabmp beside a single-colony save is ignored at the load: its owners match nothing there)
			if (!Ownership.On)
			{
				SaveShots.Request(text, path, null);
				return true;
			}
			Ownership.SnapshotForSave();
			Colonies.SnapshotForSave();
			WaveSplit.SnapshotForSave();
			TeamHud.SnapshotForSave(resync: true);
			if (Ownership.CarryCount == 0)
			{
				Log.Info("Colony saves: \"" + text + "\" - no owners to keep (not a multi-colony game any more); its .tabmp is left as it is");
				SaveShots.Request(text, path, null);
				return true;
			}
			string[] array = NamesForSave();
			SaveShots.Request(text, path, array);
			using (BinaryWriter binaryWriter = new BinaryWriter(File.Create(path)))
			{
				binaryWriter.Write(Magic);
				binaryWriter.Write(1);
				Ownership.Write(binaryWriter);
				Colonies.Write(binaryWriter);
				WaveSplit.Write(binaryWriter);
				TeamHud.Write(binaryWriter);
				binaryWriter.Write(TeamsMagic);
				ColonyMap.WriteTable(binaryWriter, ColonyMap.Current);
			}
			Log.Info($"Colony saves: \"{text}\" saved with its colonies: {Ownership.CarryCount} owners, teams {TeamsText(ColonyMap.Current)} ({new FileInfo(path).Length} bytes in {Path.GetFileName(path)})");
		}
		catch (Exception ex)
		{
			Log.Warn("Colony saves: writing the colonies beside \"" + __0 + "\" failed: " + ex.Message);
		}
		return true;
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

	/// <summary>A new game: no save's colonies, no teams known.</summary>
	public static void Clear()
	{
		_pending = null;
		_loaded = null;
		ColonyMap.Reset();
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
		ColonyMap.Reset();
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
			ColonyMap.Table table = ReadTeams(binaryReader);
			ColonyMap.Load(table);
			Log.Info($"Colony saves: the save's colonies and owners carried into this session ({fileName}): {num2} of {carryCount} owners match the loaded game, {num} command centers; teams in the save: " + ((table != null) ? TeamsText(table) : "not kept (saved by an older TABMP): the colonies go to the players by their colours"));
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
			ColonyMap.Reset();
			Log.Warn("Colony saves: reading " + fileName + " failed: " + ex.Message + " - owners by the nearest command center");
		}
	}

	/// <summary>Each colony's team (names), for the save's pictures: the players in it here, or else who played it.</summary>
	private static string[] NamesForSave()
	{
		string[] array = new string[Math.Max(Colonies.Players, Math.Max(Ownership.CarrySeats, ColonyMap.Current.Colors.Length))];
		for (int i = 0; i < array.Length; i++)
		{
			array[i] = ColonyMap.NamesOf(i) ?? "";
		}
		return array;
	}

	/// <summary>The teams section of a .tabmp; one saved before teams: seat n = player n's colony; none: null.</summary>
	private static ColonyMap.Table ReadTeams(BinaryReader r)
	{
		Stream baseStream = r.BaseStream;
		if (baseStream.Length - baseStream.Position < 4)
		{
			return null;
		}
		int num = r.ReadInt32();
		if (num == TeamsMagic)
		{
			return ColonyMap.ReadTable(r);
		}
		if (num != SeatsMagic)
		{
			return null;
		}
		int num2 = r.ReadInt32();
		if (num2 <= 0 || num2 > 255)
		{
			return null;
		}
		string[] array = new string[num2];
		for (int i = 0; i < num2; i++)
		{
			array[i] = r.ReadStringBounded(256);
		}
		return ColonyMap.FromSeats(array);
	}

	private static string TeamsText(ColonyMap.Table t)
	{
		if (t.Colors.Length == 0)
		{
			return "(none known)";
		}
		return string.Join(", ", t.Colors.Select((int c, int i) => $"colony {i} {((c >= 0) ? Pings.ColorNames[c] : "no colour")}: " + string.Join(" + ", (from k in t.Known
			where k.colony == i
			select k.name).DefaultIfEmpty("nobody"))));
	}
}
