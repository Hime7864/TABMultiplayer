using System;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using DXVision;
using TABMP.Game;

namespace TABMP.Sim;

/// <summary>
/// 0.20.1 (issue #2, a 3-player game that desynced at tick 6 at the start): the game's behaviour-node table.
/// <para>
/// Every unit's AI state (DXBehaviourData) is saved as node numbers, and a node's number is its place in creation order
/// (DXNode.CacheNode: (DicNodeByID.Count + 1) * 10000 + name hash). All of the game's nodes (31,367) are made by
/// ZXBehaviour's static constructor, which the game only runs at the first AI update of a process. So a game that has
/// just started has 10 nodes (DXBehaviour's own) while it loads a save, and one that has already played has all of them.
/// Loading the same save, the started game can't find the saved nodes and the other one can: the units' AI (the ravens'
/// at the start) went on differently on the PC that had played before - a desync at tick 6, and only a resync (after
/// which every PC has played) fixed it. A player who joins after a game, or whose game was restarted, met this.
/// </para>
/// <para>
/// Fix: the mod runs that static constructor when it starts, before any save is loaded or written, so every PC has the
/// whole table, numbered alike (the order is the constructor's own, the same on the Steam and GOG builds), at every
/// load. DXBehaviourData also keeps a checksum of the table (the sum of the node numbers), taken the first time it is
/// needed and kept; it's checked here and taken again if it was taken from an incomplete table.
/// </para>
/// </summary>
public static class BehaviourTable
{
	private static bool _done;

	/// <summary>Makes the game's whole behaviour-node table now (once per process).</summary>
	public static void Prepare(string when)
	{
		if (_done)
		{
			return;
		}
		_done = true;
		if (Config.Current != null && !Config.Current.BehaviourTable)
		{
			Log.Info($"Behaviour nodes: the table is left to the game (--no-behaviour-table): {DXNode.DicNodeByID.Count} nodes now ({when})");
			return;
		}
		try
		{
			int before = DXNode.DicNodeByID.Count;
			Type bdata = G.T("ZX.Behaviours.BData");
			RuntimeHelpers.RunClassConstructor(typeof(DXBehaviour<>).MakeGenericType(bdata).TypeHandle);
			Type zb = G.T("ZX.Behaviours.ZXBehaviour");
			if (zb == null)
			{
				Log.Warn("Behaviour nodes: ZXBehaviour not found - the table is left to the game");
				return;
			}
			RuntimeHelpers.RunClassConstructor(zb.TypeHandle);
			int after = DXNode.DicNodeByID.Count;
			string sum = FixChecksum();
			Log.Info($"Behaviour nodes: the game's whole table made {when}: {before} -> {after} nodes; {sum}");
		}
		catch (Exception e)
		{
			Log.Error("Behaviour nodes: making the table failed", e);
		}
	}

	/// <summary>
	/// DXBehaviourData's kept table checksum (a private static uint, taken at first use): if it was already taken from
	/// fewer nodes, it's cleared so the next use takes it from the whole table.
	/// </summary>
	private static string FixChecksum()
	{
		FieldInfo[] fields = typeof(DXBehaviourData).GetFields(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public).Where((FieldInfo f) => f.FieldType == typeof(uint) && !f.IsLiteral && !f.IsInitOnly).ToArray();
		if (fields.Length != 1)
		{
			return $"table checksum field not found ({fields.Length} candidates) - left as it is";
		}
		uint kept = (uint)fields[0].GetValue(null);
		int sumAll = 0;
		foreach (uint k in DXNode.DicNodeByID.Keys)
		{
			sumAll = unchecked(sumAll + (int)k);   // as the game: an int sum that may wrap
		}
		uint whole = (uint)sumAll;
		if (kept == 0)
		{
			return $"table checksum not taken yet (it will be {whole:X8})";
		}
		if (kept == whole)
		{
			return $"table checksum {whole:X8} (already taken, from the whole table)";
		}
		fields[0].SetValue(null, 0u);
		return $"table checksum {kept:X8} had been taken from an incomplete table - cleared (it will be {whole:X8})";
	}
}
