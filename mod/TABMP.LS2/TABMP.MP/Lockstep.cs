using System;
using System.Collections.Generic;
using TABMP.Net;
using TABMP.Sim;

namespace TABMP.MP;

/// <summary>
/// The 2-player lockstep. Commands a player gives are queued; when the driver runs tick n, the player's queued commands
/// are committed for tick n + Delay and sent. A tick can run only when both players have committed up to it, so both
/// PCs run every tick with the same commands. The input delay hides the network round trip: with a delay of d ticks a
/// command takes d x 33 ms to take effect, and the game only waits if the other player's commit takes longer than that.
/// <para>A commit finalizes every tick through its horizon. Missing entries are empty. Solo (recording)
/// and replay modes have no other player.</para>
/// </summary>
public sealed class Lockstep : ILockstep
{
	public readonly int Me;

	/// <summary>The last tick each player has committed (their commands up to it are final).</summary>
	private readonly long[] _committed = new long[2];

	/// <summary>Each player's commands per tick, until the tick runs.</summary>
	private readonly Dictionary<long, List<NetCommand>>[] _inputs = new Dictionary<long, List<NetCommand>>[2]
	{
		new Dictionary<long, List<NetCommand>>(),
		new Dictionary<long, List<NetCommand>>()
	};

	/// <summary>This player's commands not yet committed.</summary>
	private readonly List<NetCommand> _pending = new List<NetCommand>();

	/// <summary>0.25.18: when the other player's commit for a tick arrived (<see cref="Driver.WallMs"/>), for the last
	/// <see cref="ArrivalSlots"/> ticks (slot = tick % slots, with the tick it holds): the tick clocks' margin (<see cref="ClockSync"/>).</summary>
	private const int ArrivalSlots = 256;

	private readonly long[] _arrivalTick = new long[ArrivalSlots];

	private readonly double[] _arrivalMs = new double[ArrivalSlots];

	private readonly object _lock = new object();

	private uint _seq;

	/// <summary>Commits from the other player that skipped ticks (normal when their delay grew).</summary>
	public int Gaps;
	int ILockstep.Gaps => Gaps;

	/// <summary>Even at 120 Hz a normal change of input delay only skips a handful of ticks.</summary>
	private const long MaxGap = ArrivalSlots;

	/// <summary>0.12.0: no commits of this player for ticks from here on (the repair holds the game; long.MaxValue = none).</summary>
	public long HoldAt = long.MaxValue;

	public readonly bool Solo;

	public readonly bool ReplayMode;

	public int Other => 1 - Me;

	/// <summary>The input delay in ticks (changed by the automatic delay; each player has their own).</summary>
	public int Delay { get; private set; }

	public long NextTick { get; private set; }

	public int PendingCount
	{
		get
		{
			lock (_lock)
			{
				return _pending.Count;
			}
		}
	}

	public void SetDelay(int d)
	{
		lock (_lock)
		{
			Delay = Math.Max(1, d);
		}
	}

	/// <param name="me">This player's number (0 = host, 1 = client).</param>
	/// <param name="startTick">The first tick; both players start committed up to startTick + delay - 1 (empty), so the first ticks can run at once.</param>
	public Lockstep(int me, int delay, long startTick, bool solo = false, bool replay = false)
	{
		Me = me;
		Delay = Math.Max(1, delay);
		NextTick = startTick;
		Solo = solo || replay;
		ReplayMode = replay;
		_committed[0] = (_committed[1] = startTick + Delay - 1);
		if (Solo)
		{
			_committed[Other] = long.MaxValue;
		}
	}

	public void Preload(IDictionary<long, List<NetCommand>> byTick, long lastTick)
	{
		lock (_lock)
		{
			foreach (KeyValuePair<long, List<NetCommand>> item in byTick)
			{
				if (item.Value.Count != 0) _inputs[Me][item.Key] = item.Value;
			}
			_committed[Me] = lastTick;
		}
	}

	/// <summary>The last tick player <paramref name="p"/> has committed.</summary>
	public long Committed(int p)
	{
		lock (_lock)
		{
			return _committed[p];
		}
	}

	public uint Queue(ushort kind, byte[] data, long issueTime)
	{
		lock (_lock)
		{
			uint seq = _seq++;
			_pending.Add(new NetCommand
			{
				Player = (byte)Me,
				Kind = kind,
				Data = data,
				IssueTime = issueTime,
				Seq = seq
			});
			return seq;
		}
	}

	public bool CanRun(long tick)
	{
		lock (_lock)
		{
			return _committed[0] >= tick && _committed[1] >= tick;
		}
	}

	public bool WaitingForPartner(long tick)
	{
		lock (_lock)
		{
			return _committed[Other] < tick;
		}
	}

	public int[] Players { get; } = new[] { 0, 1 };

	public bool InAt(int player, long tick)
	{
		return player == 0 || player == 1;
	}

	public int[] WaitingFor(long tick)
	{
		lock (_lock)
		{
			return _committed[Other] < tick ? new[] { Other } : Array.Empty<int>();
		}
	}

	public (long tick, List<NetCommand> cmds) CommitFor(long tick)
	{
		lock (_lock)
		{
			if (ReplayMode)
			{
				_pending.Clear();
				return (tick: -1L, cmds: null);
			}
			long num = tick + Delay;
			// A repair is holding the game: never commit past the hold tick.
			if (num >= HoldAt)
			{
				num = HoldAt - 1;
			}
			if (num <= _committed[Me])
			{
				return (tick: -1L, cmds: null);
			}
			List<NetCommand> list = new List<NetCommand>(_pending);
			_pending.Clear();
			if (list.Count != 0) _inputs[Me][num] = list;
			_committed[Me] = num;
			return (tick: num, cmds: list);
		}
	}

	/// <summary>Older or repeated commits are ignored. Skipped ticks were committed empty.</summary>
	public void ReceiveRemote(long tick, List<NetCommand> cmds)
	{
		lock (_lock)
		{
			if (tick <= _committed[Other])
			{
				return;
			}
			if (tick - _committed[Other] > MaxGap)
			{
				throw new System.IO.InvalidDataException($"Commit advanced from {_committed[Other]} to {tick}");
			}
			if (tick != _committed[Other] + 1)
			{
				Gaps++;
			}
			// every tick this commit makes runnable arrived now (a gap's ticks too; one far behind keeps the last slots)
			double now = Driver.WallMs;
			for (long num2 = Math.Max(_committed[Other] + 1, tick - ArrivalSlots + 1); num2 <= tick; num2++)
			{
				int slot = (int)(num2 % ArrivalSlots);
				_arrivalTick[slot] = num2 + 1;
				_arrivalMs[slot] = now;
			}
			foreach (NetCommand cmd in cmds)
			{
				// The sender's player number isn't trusted: it is whoever this connection is.
				cmd.Player = (byte)Other;
			}
			if (cmds.Count != 0) _inputs[Other][tick] = cmds;
			_committed[Other] = tick;
		}
	}

	/// <summary>When the other player's commit for <paramref name="tick"/> arrived (false: not known - a tick both
	/// started with, or too long ago).</summary>
	public bool RemoteArrival(long tick, out double ms)
	{
		lock (_lock)
		{
			int slot = (int)(tick % ArrivalSlots);
			ms = _arrivalMs[slot];
			return tick >= 0 && _arrivalTick[slot] == tick + 1;
		}
	}

	public bool Has(long tick, ushort kind)
	{
		lock (_lock)
		{
			for (int i = 0; i < 2; i++)
			{
				if (!_inputs[i].TryGetValue(tick, out var commands)) continue;
				foreach (NetCommand command in commands)
				{
					if (command.Kind == kind) return true;
				}
			}
			return false;
		}
	}

	public List<NetCommand> Take(long tick)
	{
		lock (_lock)
		{
			List<NetCommand> list = null;
			for (int i = 0; i < 2; i++)
			{
				if (!_inputs[i].TryGetValue(tick, out var value)) continue;
				_inputs[i].Remove(tick);
				if (list == null) list = value;
				else list.AddRange(value);
			}
			NextTick = tick + 1;
			if (list == null) return new List<NetCommand>();
			// A replay already has the exact run order, including recordings made with wall-clock timestamps.
			if (!ReplayMode && list.Count > 1)
			{
				list.Sort(NetCommand.Compare);
			}
			return list;
		}
	}
}
