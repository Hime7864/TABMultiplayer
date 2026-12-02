using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using DXVision;
using HarmonyLib;
using TABMP.Game;

namespace TABMP.Sim;

/// <summary>
/// 0.18.0: dormant scenery. Most of a big map's ~82k entities are plain scenery (trees, rocks, decals: exact DXEntity,
/// no OnUpdate override, no update handlers) whose whole update is <c>LastH = H</c>, a no-op once done. The tick used to
/// visit all of them every tick just to find that out. Now such an entity goes dormant after its update: it leaves the
/// tick's working list (<see cref="Active"/>), which keeps the game list's order for everything else, and the tick skips
/// it until something changes:
/// <list type="bullet">
/// <item>an update handler is added to it (the EventOnUpdate add accessor): the list is rebuilt before the next tick;</item>
/// <item>every <see cref="SweepTicks"/> ticks (60 s), and whenever the bookkeeping doesn't add up (counts, a re-added entity, a
/// cleared list), a full pass like the old one rebuilds it (and catches a changed H).</item>
/// </list>
/// The game's list only ever appends and removes (keeping order), so appending new entities and dropping removed ones
/// keeps the working list in the same order as the game's. Off with --no-dormant-scenery (A/B).
/// </summary>
public static class Scenery
{
	private sealed class RefEq : IEqualityComparer<DXEntity>
	{
		public static readonly RefEq I = new RefEq();

		public bool Equals(DXEntity a, DXEntity b)
		{
			return a == b;
		}

		public int GetHashCode(DXEntity o)
		{
			return RuntimeHelpers.GetHashCode(o);
		}
	}

	/// <summary>Full rebuild at least this often (60 s; 0.18.0: 10 s). A rebuild costs a few ms (re-filling the dormant set).</summary>
	public const int SweepTicks = 1800;

	private static readonly AccessTools.FieldRef<DXEntity, int> _index = AccessTools.FieldRefAccess<DXEntity, int>("_Index");

	/// <summary>The non-dormant entities in the game list's order (shared units, effects, entities with handlers).</summary>
	public static readonly List<DXEntity> Active = new List<DXEntity>();

	private static readonly HashSet<DXEntity> _dormant = new HashSet<DXEntity>(RefEq.I);

	/// <summary>Entities added to the game list since the last tick, in order.</summary>
	private static readonly List<DXEntity> _added = new List<DXEntity>();

	/// <summary>Active entities removed since the last tick (to spot one re-added from the pool before it was dropped).</summary>
	private static readonly HashSet<DXEntity> _removedActive = new HashSet<DXEntity>(RefEq.I);

	private static readonly object _sync = new object();

	private static volatile bool _rebuild = true;

	private static long _builtAt = long.MinValue;

	public static string LastRebuildWhy = "start";

	/// <summary>Statistics for the stats+ line and the profile.</summary>
	public static long Rebuilds;

	public static long WokenByHandler;

	public static long Mismatches;

	public static int DormantCount => _dormant.Count;

	public static bool On
	{
		get
		{
			if (Config.Current != null)
			{
				return Config.Current.DormantScenery;
			}
			return false;
		}
	}

	public static void Patch(Harmony h)
	{
		h.Patch(AccessTools.Method(typeof(DXGame), "AddEntityToList"), null, new HarmonyMethod(typeof(Scenery), "Added_Postfix"));
		h.Patch(AccessTools.Method(typeof(DXGame), "RemoveEntityFromList"), null, new HarmonyMethod(typeof(Scenery), "Removed_Postfix"));
		h.Patch(AccessTools.Method(typeof(DXGame), "ClearEntities"), null, new HarmonyMethod(typeof(Scenery), "Cleared_Postfix"));
		h.Patch(AccessTools.Method(typeof(DXEntity), "add_EventOnUpdate"), null, new HarmonyMethod(typeof(Scenery), "HandlerAdded_Postfix"));
	}

	/// <summary>A new game or a reordered list: rebuild before the next tick.</summary>
	public static void Reset(string why)
	{
		lock (_sync)
		{
			_rebuild = true;
			LastRebuildWhy = why;
			_added.Clear();
			_removedActive.Clear();
		}
	}

	public static void Added_Postfix(DXEntity __0)
	{
		if (__0 == null)
		{
			return;
		}
		lock (_sync)
		{
			if (_rebuild)
			{
				return;
			}
			if (_removedActive.Contains(__0) || _dormant.Contains(__0))
			{
				// Back from the pool before the bookkeeping caught up: start over.
				_rebuild = true;
				LastRebuildWhy = "re-added entity";
				return;
			}
			_added.Add(__0);
		}
	}

	public static void Removed_Postfix(DXEntity __0)
	{
		if (__0 == null)
		{
			return;
		}
		lock (_sync)
		{
			if (!_dormant.Remove(__0) && !_rebuild)
			{
				_removedActive.Add(__0);
			}
		}
	}

	public static void Cleared_Postfix()
	{
		Reset("entity list cleared");
	}

	public static void HandlerAdded_Postfix(DXEntity __instance)
	{
		// Only plain entities go dormant (exact DXEntity type): the type check keeps this cheap for units.
		if ((object)__instance == null || (object)__instance.GetType() != typeof(DXEntity))
		{
			return;
		}
		lock (_sync)
		{
			if (!_rebuild && _dormant.Contains(__instance))
			{
				_rebuild = true;
				LastRebuildWhy = "update handler added to a dormant entity";
				WokenByHandler++;
			}
		}
	}

	/// <summary>
	/// Before tick <paramref name="tick"/>'s local pass: true when <see cref="Active"/> is up to date (dropped removals,
	/// appended additions) and the pass may use it; false when a full pass over <paramref name="all"/> is needed (then
	/// call <see cref="Rebuilt"/> after it).
	/// </summary>
	public static bool Prepare(long tick, List<DXEntity> all)
	{
		lock (_sync)
		{
			if (_rebuild || tick - _builtAt >= SweepTicks || tick < _builtAt)
			{
				if (!_rebuild)
				{
					LastRebuildWhy = "sweep";
				}
				return false;
			}
			// Drop the removed ones (the game sets _Index to -1), keeping the order.
			int w = 0;
			for (int i = 0; i < Active.Count; i++)
			{
				DXEntity e = Active[i];
				if (e != null && _index(e) >= 0)
				{
					Active[w++] = e;
				}
			}
			Active.RemoveRange(w, Active.Count - w);
			for (int j = 0; j < _added.Count; j++)
			{
				DXEntity e2 = _added[j];
				if (e2 != null && _index(e2) >= 0)
				{
					Active.Add(e2);
				}
			}
			_added.Clear();
			_removedActive.Clear();
			if (Active.Count + _dormant.Count != all.Count)
			{
				Mismatches++;
				LastRebuildWhy = $"count mismatch (game {all.Count}, active {Active.Count} + dormant {_dormant.Count})";
				return false;
			}
			return true;
		}
	}

	/// <summary>After a full pass: the new working list (everything but the entities that went dormant), in list order.</summary>
	public static void BeginRebuild(long tick)
	{
		lock (_sync)
		{
			Active.Clear();
			_dormant.Clear();
			_added.Clear();
			_removedActive.Clear();
			_rebuild = false;
			_builtAt = tick;
			Rebuilds++;
		}
	}

	/// <summary>After the pass: the kept entities (in order) become the working list; the new dormant ones are added.</summary>
	public static void Finish(DXEntity[][] keep, int[] keepN, DXEntity[][] dorm, int[] dormN, int chunks)
	{
		lock (_sync)
		{
			_next.Clear();
			for (int i = 0; i < chunks; i++)
			{
				DXEntity[] a = keep[i];
				int n = keepN[i];
				for (int j = 0; j < n; j++)
				{
					_next.Add(a[j]);
					a[j] = null;
				}
				DXEntity[] d = dorm[i];
				int m = dormN[i];
				for (int k = 0; k < m; k++)
				{
					_dormant.Add(d[k]);
					d[k] = null;
				}
			}
			Active.Clear();
			Active.AddRange(_next);
			_next.Clear();
		}
	}

	private static readonly List<DXEntity> _next = new List<DXEntity>();

	public static string StatsText()
	{
		if (!On)
		{
			return "";
		}
		return $"; dormant scenery {_dormant.Count}, working list {Active.Count}, rebuilds {Rebuilds} (last: {LastRebuildWhy}; woken by a handler {WokenByHandler}, count mismatches {Mismatches}); tiles that needed an id sort {Driver.TilesSorted}";
	}
}
