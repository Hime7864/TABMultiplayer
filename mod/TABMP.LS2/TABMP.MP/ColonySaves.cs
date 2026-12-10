using System;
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
/// (Class39.method_25: the game's Save, Save and exit, the backup) also writes "&lt;save&gt;.tabmp" beside it - the
/// owners and the other colonies' states, in start.bin's format. Loading a save (Class39.method_30, the launcher's
/// "Load a save" or the game's own load) marks its .tabmp; the next session the host starts (not a resync) takes it
/// as the carry, so start.bin passes it to the other player and both PCs start with the save's colonies.
/// </summary>
public static class ColonySaves
{
	private const int Magic = 0x53504D54;

	private static string _pending;

	public static void Patch(Harmony h)
	{
		try
		{
			h.Patch(G.M("Class39::method_25"), new HarmonyMethod(typeof(ColonySaves), "Save_Prefix"));
			h.Patch(G.M("Class39::method_30"), new HarmonyMethod(typeof(ColonySaves), "Load_Prefix"));
			Log.Info("Colony saves: saves of a multi-colony game also keep the other colonies and the owners (<save>.tabmp)");
		}
		catch (Exception e)
		{
			Log.Error("Colony saves: patching failed - saves keep only the first colony", e);
		}
	}

	private static string SidecarFor(string name)
	{
		if (string.IsNullOrEmpty(name))
		{
			name = "Game";
		}
		string text = Path.GetFileName(name);
		if (text.EndsWith(".zxsav", StringComparison.OrdinalIgnoreCase))
		{
			text = text.Substring(0, text.Length - 6);
		}
		return Path.Combine(Session.SaveDir(), text + ".tabmp");
	}

	/// <summary>Class39.method_25(name, then, withWindow, ...): the real save (not the window that calls it again).</summary>
	private static void Save_Prefix(string __0, bool __2)
	{
		if (__2)
		{
			return;
		}
		try
		{
			string text = DXHelper_Path.FixFileName(__0) ?? "Game";
			if (string.Equals(text, Session.RecSave, StringComparison.OrdinalIgnoreCase))
			{
				return;
			}
			string path = SidecarFor(text);
			// mc43: also right after the session (the game's "save and exit" saves again once the level is left: mc42
			// emptied the .tabmp there) - the colonies are still in memory; a single-colony game writes nothing (a
			// stale .tabmp beside a single-colony save is ignored at the load: the level has one command center)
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
			using (BinaryWriter binaryWriter = new BinaryWriter(File.Create(path)))
			{
				binaryWriter.Write(Magic);
				binaryWriter.Write(1);
				Ownership.Write(binaryWriter);
				Colonies.Write(binaryWriter);
				WaveSplit.Write(binaryWriter);
				TeamHud.Write(binaryWriter);
			}
			Log.Info($"Colony saves: \"{text}\" saved with its colonies ({new FileInfo(path).Length} bytes in {Path.GetFileName(path)})");
		}
		catch (Exception ex)
		{
			Log.Warn("Colony saves: writing the colonies beside \"" + __0 + "\" failed: " + ex.Message);
		}
	}

	/// <summary>Class39.method_30(name): a save is being loaded - its .tabmp is taken by the next session's start.</summary>
	private static void Load_Prefix(string __0)
	{
		try
		{
			string fileName = Path.GetFileName(__0 ?? "");
			if (fileName.EndsWith(".zxcampaign", StringComparison.OrdinalIgnoreCase) || string.Equals(Path.GetFileNameWithoutExtension(fileName), Session.RecSave, StringComparison.OrdinalIgnoreCase))
			{
				return;
			}
			string text = SidecarFor(fileName);
			_pending = ((File.Exists(text) && new FileInfo(text).Length > 8) ? text : null);
			Log.Info("Colony saves: loading \"" + fileName + "\" - " + ((_pending != null) ? "its colonies come from " + Path.GetFileName(text) : "no colonies file (a single-colony save)"));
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
	}

	/// <summary>
	/// Session.StartRecording, after the owners' and colonies' snapshots, on the host's first start of a session (not a
	/// resync): a loaded save's colonies become the carry written to start.bin.
	/// </summary>
	public static void TakePending()
	{
		string pending = _pending;
		_pending = null;
		if (pending == null)
		{
			return;
		}
		try
		{
			Type type = G.T("ZX.Entities.CommandCenter");
			int num = ((type != null) ? DXGame.Current.EntitiesOfType(type).Count() : 0);
			if (num < 2)
			{
				Log.Info($"Colony saves: {Path.GetFileName(pending)} ignored - the loaded game has {num} command center(s) (a single-colony save under that name)");
				return;
			}
			using BinaryReader binaryReader = new BinaryReader(File.OpenRead(pending));
			if (binaryReader.ReadInt32() != Magic || binaryReader.ReadInt32() != 1)
			{
				Log.Warn("Colony saves: " + Path.GetFileName(pending) + " isn't a colonies file of this version - ignored");
				return;
			}
			Ownership.Read(binaryReader);
			Colonies.Read(binaryReader);
			WaveSplit.Read(binaryReader);
			TeamHud.Read(binaryReader);
			Log.Info("Colony saves: the save's colonies and owners carried into this session (" + Path.GetFileName(pending) + ")");
		}
		catch (Exception ex)
		{
			Log.Warn("Colony saves: reading " + Path.GetFileName(pending) + " failed: " + ex.Message);
		}
	}
}
