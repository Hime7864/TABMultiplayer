using System;
using System.Collections.Generic;
using System.Linq;
using TABMP.Net;

namespace TABMP.MP;

public sealed class Lockstep : ILockstep
{
	public readonly int Me;

	private readonly long[] _committed = new long[2];

	private readonly Dictionary<long, List<NetCommand>>[] _inputs = new Dictionary<long, List<NetCommand>>[2]
	{
		new Dictionary<long, List<NetCommand>>(),
		new Dictionary<long, List<NetCommand>>()
	};

	private readonly List<NetCommand> _pending = new List<NetCommand>();

	private readonly object _lock = new object();

	private uint _seq;

	public int Gaps;

	/// <summary>0.12.0: no commits of this player for ticks from here on (the repair holds the game; long.MaxValue = none).</summary>
	public long HoldAt = long.MaxValue;

	public readonly bool Solo;

	public readonly bool ReplayMode;

	public int Other => 1 - Me;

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

	public void ReceiveRemote(long tick, List<NetCommand> cmds)
	{
		lock (_lock)
		{
			if (tick <= _committed[Other])
			{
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
