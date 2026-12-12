using System;
using System.Collections.Generic;
using System.Linq;
using TABMP.Net;

namespace TABMP.MP;

/// <summary>
/// The 2-player lockstep. Commands a player gives are queued; when the driver runs tick n, the player's queued commands
/// are committed for tick n + Delay and sent. A tick can run only when both players have committed up to it, so both
/// PCs run every tick with the same commands. The input delay hides the network round trip: with a delay of d ticks a
/// command takes d x 33 ms to take effect, and the game only waits if the other player's commit takes longer than that.
/// <para>A commit covers one tick; when the delay grows, the ticks it skips over are committed empty (by both sides,
/// see the gap filling). Solo (recording) and replay modes have no other player.</para>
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

	private readonly object _lock = new object();

	private uint _seq;

	/// <summary>Commits from the other player that skipped ticks (normal when their delay grew).</summary>
	public int Gaps;
	int ILockstep.Gaps => Gaps;

	/// <summary>The most ticks a commit may skip: a real gap is a few ticks of grown delay, so anything near this is a broken or hostile message (the gap is filled one entry per tick).</summary>
	private const long MaxGap = 100000L;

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
				_inputs[Me][item.Key] = new List<NetCommand>(item.Value);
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

	public void Queue(ushort kind, byte[] data, long issueTime)
	{
		lock (_lock)
		{
			_pending.Add(new NetCommand
			{
				Player = (byte)Me,
				Kind = kind,
				Data = data,
				IssueTime = issueTime,
				Seq = _seq++
			});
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

	public int[] Players => new int[2] { 0, 1 };

	public bool InAt(int player, long tick)
	{
		return player == 0 || player == 1;
	}

	public int[] WaitingFor(long tick)
	{
		lock (_lock)
		{
			return _committed[Other] < tick ? new int[1] { Other } : new int[0];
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
			for (long num2 = _committed[Me] + 1; num2 < num; num2++)
			{
				_inputs[Me][num2] = new List<NetCommand>();
			}
			List<NetCommand> list = new List<NetCommand>(_pending);
			_pending.Clear();
			_inputs[Me][num] = list;
			_ = _committed[Me];
			_committed[Me] = num;
			return (tick: num, cmds: list);
		}
	}

	/// <summary>A player's committed commands for a range of ticks (to resend them).</summary>
	public List<(long, List<NetCommand>)> TakeRange(int player, long from, long to)
	{
		List<(long, List<NetCommand>)> list = new List<(long, List<NetCommand>)>();
		lock (_lock)
		{
			for (long num = from; num <= to; num++)
			{
				if (_inputs[player].TryGetValue(num, out var value))
				{
					list.Add((num, value));
				}
			}
			return list;
		}
	}

	/// <summary>The other player's commit for <paramref name="tick"/>: older or repeated commits are ignored, skipped ticks are filled empty.</summary>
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
				Log.Warn("Co-op: ignored a commit for tick " + tick + " (" + (tick - _committed[Other]) + " ticks past the last one, " + _committed[Other] + ")");
				return;
			}
			if (tick != _committed[Other] + 1)
			{
				Gaps++;
				for (long num = _committed[Other] + 1; num < tick; num++)
				{
					_inputs[Other][num] = new List<NetCommand>();
				}
			}
			foreach (NetCommand cmd in cmds)
			{
				// The sender's player number isn't trusted: it is whoever this connection is.
				cmd.Player = (byte)Other;
			}
			_inputs[Other][tick] = cmds;
			_committed[Other] = tick;
		}
	}

	public bool Has(long tick, ushort kind)
	{
		lock (_lock)
		{
			for (int i = 0; i < 2; i++)
			{
				if (_inputs[i].TryGetValue(tick, out var value) && value.Any((NetCommand c) => c.Kind == kind))
				{
					return true;
				}
			}
			return false;
		}
	}

	public List<NetCommand> Take(long tick)
	{
		lock (_lock)
		{
			List<NetCommand> list = new List<NetCommand>();
			for (int i = 0; i < 2; i++)
			{
				if (_inputs[i].TryGetValue(tick, out var value))
				{
					list.AddRange(value);
					_inputs[i].Remove(tick);
				}
			}
			NextTick = tick + 1;
			return (from c in list
				orderby c.IssueTime, c.Player, c.Seq
				select c).ToList();
		}
	}
}
