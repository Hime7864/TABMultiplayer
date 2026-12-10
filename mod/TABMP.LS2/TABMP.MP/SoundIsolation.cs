using System;
using System.Threading;
using DXVision;
using HarmonyLib;
using TABMP.Game;
using TABMP.Sim;

namespace TABMP.MP;

/// <summary>
/// Client-client isolation of presentation: on each PC, the sounds and HUD notifications another player causes don't
/// play. A sound or notice belongs to another player when it is raised in the simulation while that player acts (their
/// command running, or - multi-colony - their entity updating: a unit of theirs dying, a building of theirs finishing),
/// or when its entity is theirs (a building of theirs attacked, infected, built, a unit of theirs trained).
/// <list type="bullet">
/// <item>Class51 (sound manager): the 2D sounds (voices, unique sounds, notifications, custom event sounds) and the
/// entity-positioned ones. Point-positioned 3D sounds (shots, impacts, traps, activity loops) are not attributable and
/// still play when on screen.</item>
/// <item>Class55 (map events): "under attack" / "infected" alerts for another player's entity are skipped; the
/// "built/trained" and "research complete" notices run with their sounds and messages muted.</item>
/// <item>Class54.method_67 (the HUD message queue) is skipped for another player's notices.</item>
/// </list>
/// Presentation only: every Class51 method and Class55.method_6 already run in visual scope (local ids and randoms),
/// and the message queue is put in visual scope here, so skipping them on one PC changes no simulation state. The
/// Class55 notices that can touch the simulation (a command center finished makes an entity, research looks up entity
/// templates) still run; only their sounds and messages are muted. Off outside a co-op game.
/// </summary>
public static class SoundIsolation
{
	/// <summary>Depth of "presentation here belongs to another player" scopes on this thread.</summary>
	[ThreadStatic]
	private static int _scope;

	private static long _sounds;

	private static long _notices;

	private static int _lastLog = int.MinValue;

	private static long _logged = -1L;

	public static void Patch(Harmony h)
	{
		int ok = 0;
		int failed = 0;
		void Do(string spec, string prefix, string finalizer = null, int priority = Priority.Last)
		{
			try
			{
				h.Patch(G.M(spec), new HarmonyMethod(AccessTools.Method(typeof(SoundIsolation), prefix), priority), null, null, (finalizer == null) ? null : new HarmonyMethod(AccessTools.Method(typeof(SoundIsolation), finalizer)));
				ok++;
			}
			catch (Exception e)
			{
				failed++;
				Log.Error("Sound isolation: couldn't patch " + spec, e);
			}
		}
		// Low priority: the mute prefixes run after Visual_Prefix, so a skip never leaves the visual scope unbalanced.
		Do("Class51::method_14", "MuteInt_Prefix");
		Do("Class51::method_15", "MuteInt_Prefix");
		Do("Class51::method_16", "MuteEntity_Prefix");
		Do("Class51::method_17", "MuteEntity_Prefix");
		Do("Class51::method_22", "MuteInt_Prefix");
		Do("Class51::method_23", "MuteInt_Prefix");
		Do("Class51::method_24", "MuteInt_Prefix");
		Do("Class51::method_25", "MuteInt_Prefix");
		Do("Class51::method_26", "MuteInt_Prefix");
		Do("Class51::method_32", "MuteInt_Prefix");
		Do("Class55::method_2", "SkipAlert_Prefix");
		Do("Class55::method_6", "SkipAlert_Prefix");
		Do("Class55::method_7", "Scope_Prefix", "Scope_Finalizer");
		Do("Class55::method_8", "Scope_Prefix", "Scope_Finalizer");
		Do("Class54::method_67", "Message_Prefix", "Message_Finalizer", Priority.First);
		Log.Info($"Sound isolation: other players' sounds and notifications are muted on this PC ({ok} patches, {failed} failed)");
	}

	private static bool Coop
	{
		get
		{
			Session s = Session.Instance;
			return s != null && (s.HostMode || s.IsClient);
		}
	}

	private static bool IsOther(int colony)
	{
		return colony >= 0 && colony != Session.Instance.MyColony;
	}

	/// <summary>Presentation raised here belongs to another player (see the class summary).</summary>
	private static bool Remote()
	{
		if (_scope > 0)
		{
			return true;
		}
		if (!SimContext.InSim || !Coop)
		{
			return false;
		}
		return IsOther(Ownership.Acting);
	}

	/// <summary>The entity is another player's (multi-colony).</summary>
	private static bool OthersEntity(DXEntity e)
	{
		return e != null && Ownership.On && Coop && IsOther(Ownership.Of(e));
	}

	private static void Count(ref long counter)
	{
		Interlocked.Increment(ref counter);
		int now = Environment.TickCount;
		if (_lastLog == int.MinValue || now - _lastLog >= 120000)
		{
			_lastLog = now;
			Report();
		}
	}

	/// <summary>Logs the totals muted so far (once per change).</summary>
	public static void Report()
	{
		long sounds = Interlocked.Read(ref _sounds);
		long notices = Interlocked.Read(ref _notices);
		if (sounds + notices == _logged)
		{
			return;
		}
		_logged = sounds + notices;
		Log.Info($"Sound isolation: muted {sounds} sounds and {notices} notifications of other players so far");
	}

	/// <summary>Class51 plays returning a sound id: 0 (what the game returns for "nothing played") when muted.</summary>
	private static bool MuteInt_Prefix(ref int __result)
	{
		if (!Remote())
		{
			return true;
		}
		__result = 0;
		Count(ref _sounds);
		return false;
	}

	/// <summary>Class51 plays at an entity: muted for another player's entity too.</summary>
	private static bool MuteEntity_Prefix(DXEntity __1, ref int __result)
	{
		if (!Remote() && !OthersEntity(__1))
		{
			return true;
		}
		__result = 0;
		Count(ref _sounds);
		return false;
	}

	/// <summary>Class55 "attacked" / "infected" alerts: skipped for another player's entity (UI state only; the game's own camera check already makes them differ per PC).</summary>
	private static bool SkipAlert_Prefix(object __0, ref bool __result)
	{
		if (!OthersEntity(__0 as DXEntity) && !Remote())
		{
			return true;
		}
		__result = false;
		Count(ref _notices);
		return false;
	}

	/// <summary>Class55 "built/trained" and "research complete": run, with their sounds and messages muted for another player's.</summary>
	private static void Scope_Prefix(object __0, out bool __state)
	{
		__state = OthersEntity(__0 as DXEntity);
		if (__state)
		{
			_scope++;
		}
	}

	private static Exception Scope_Finalizer(Exception __exception, bool __state)
	{
		if (__state && _scope > 0)
		{
			_scope--;
		}
		return __exception;
	}

	/// <summary>The HUD message queue: visual scope (it is UI), skipped for another player's notices.</summary>
	private static bool Message_Prefix()
	{
		SimContext.EnterVisual();
		if (!Remote())
		{
			return true;
		}
		Count(ref _notices);
		return false;
	}

	private static Exception Message_Finalizer(Exception __exception)
	{
		SimContext.ExitVisual();
		return __exception;
	}
}
