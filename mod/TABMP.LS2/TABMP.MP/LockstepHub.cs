using System;
using System.Collections.Generic;
using System.Linq;
using TABMP.Net;

namespace TABMP.MP;

/// <summary>
/// The lockstep of a game with 3 or more players, for any number of them. The host sequences: every player sends only
/// its own commands to the host (with how far its game has run), and the host puts every player's commands into one
/// frame per tick and sends that frame to each player. A player runs a tick once it has the host's frame for it.
/// <list type="bullet">
/// <item>Traffic grows linearly with the players: a player sends and receives one stream whatever the number of
/// players; the host sends one frame per tick to each player. (Each player's commit to every other player through the
/// host grew with the square of the players.)</item>
/// <item>A player waits for the host only. The host runs at most <see cref="Delay"/> + <see cref="Slack"/> ticks ahead
/// of the slowest player's acknowledged tick, so one slow link holds the game only when it falls that far behind, not
/// at every late commit.</item>
/// <item>A frame lists the players who leave at its tick, so who plays at a tick (<see cref="InAt"/>) is the same on
/// every PC.</item>
/// </list>
/// The host's frame for tick n + <see cref="Delay"/> is made when the host runs tick n (<see cref="CommitFor"/>); ticks a
/// grown delay skips are empty. A player's own commands take the trip to the host and back.
/// </summary>
public sealed class LockstepHub : ILockstep
{
	/// <summary>Half a second of progress at the default rate, scaled to the session clock.</summary>
	public const int Slack = 15;
	private readonly int _slack;

	/// <summary>A player acknowledges its progress at least every this many ticks (sooner when it has commands).</summary>
	public const int AckEvery = 3;

	public readonly int Me;

	public readonly bool Host;

	/// <summary>The players in the game (this one included), in slot order.</summary>
	private readonly int[] _roster;

	/// <summary>Sorted snapshot, replaced only when membership changes.</summary>
	private int[] _players;

	/// <summary>Per player: the first tick it no longer plays (long.MaxValue while it plays).</summary>
	private readonly Dictionary<int, long> _leftAt = new Dictionary<int, long>();

	/// <summary>Host: per other player, the last tick it reported running.</summary>
	private readonly Dictionary<int, long> _ranTo = new Dictionary<int, long>();

	/// <summary>The frames not run yet, by tick.</summary>
	private readonly Dictionary<long, List<NetCommand>> _frames = new Dictionary<long, List<NetCommand>>();

	/// <summary>The last tick whose frame is final here (host: made; player: received).</summary>
	private long _last;

	/// <summary>This player's commands not sent yet; on the host also the players' commands not put in a frame yet.</summary>
	private readonly List<NetCommand> _pending = new List<NetCommand>();

	/// <summary>Host: the players leaving, announced in the first new frame without their commands.</summary>
	private readonly List<int> _leaving = new List<int>();

	private readonly object _lock = new object();

	private uint _seq;

	/// <summary>Player: the last tick reported to the host.</summary>
	private long _acked;

	/// <summary>Frames that skipped ticks (the host's delay grew).</summary>
	public int Gaps;
	int ILockstep.Gaps => Gaps;

	public long NextTick { get; private set; }

	/// <summary>Host: the input delay in ticks (the automatic delay sets it from the slowest player's round trip). A player has none of its own.</summary>
	public int Delay { get; private set; }

	public LockstepHub(int me, bool host, int delay, long startTick, IEnumerable<int> players)
	{
		Me = me;
		Host = host;
		_slack = Math.Max(1, (Slack * Sim.Driver.TickRate + Config.DefaultTickRate - 1) / Config.DefaultTickRate);
		Delay = Math.Max(1, delay);
		NextTick = startTick;
		_roster = players.Concat(new int[1] { me }).Distinct().OrderBy((int p) => p).ToArray();
		_players = _roster;
		foreach (int p in _roster)
		{
			_leftAt[p] = long.MaxValue;
			if (p != me)
			{
				_ranTo[p] = startTick - 1;
			}
		}
		// Every PC starts with the same empty frames up to the start delay, so the first ticks can run at once.
		_last = startTick + Delay - 1;
		_acked = startTick - AckEvery;
	}

	public void SetDelay(int d)
	{
		lock (_lock)
		{
			Delay = Math.Max(1, d);
		}
	}

	/// <summary>The players still playing (not left, nor leaving in a frame made already).</summary>
	public int[] Players
	{
		get
		{
			lock (_lock)
			{
				return _players;
			}
		}
	}

	public bool IsIn(int p)
	{
		lock (_lock)
		{
			return Array.IndexOf(_players, p) >= 0;
		}
	}

	/// <summary>The player's commands run at this tick: it is in the game and its leave (from the frame stream) is after the tick. The same on every PC.</summary>
	public bool InAt(int p, long tick)
	{
		lock (_lock)
		{
			return _leftAt.TryGetValue(p, out var at) && tick < at;
		}
	}

	public void Preload(IDictionary<long, List<NetCommand>> byTick, long lastTick)
	{
		throw new NotSupportedException("replays use Lockstep");
	}

	public void ReceiveRemote(long tick, List<NetCommand> cmds)
	{
		throw new NotSupportedException("LockstepHub: the host takes ReceiveFrom, a player ReceiveFrame");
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

	/// <summary>Host: the players whose progress holds the tick (more than delay + slack behind it).</summary>
	private bool Behind(int p, long tick)
	{
		return p != Me && tick - _ranTo[p] > Delay + _slack;
	}

	public bool CanRun(long tick)
	{
		lock (_lock)
		{
			return tick <= _last && (!Host || !HeldByPlayer(tick));
		}
	}

	public bool WaitingForPartner(long tick)
	{
		lock (_lock)
		{
			return Host ? HeldByPlayer(tick) : tick > _last;
		}
	}

	private bool HeldByPlayer(long tick)
	{
		foreach (int p in _players)
		{
			if (Behind(p, tick)) return true;
		}
		return false;
	}

	/// <summary>Who the tick waits for: the host for a player; the players too far behind for the host.</summary>
	public int[] WaitingFor(long tick)
	{
		lock (_lock)
		{
			if (!Host)
			{
				return (tick > _last) ? new int[1] : Array.Empty<int>();
			}
			List<int> waiting = null;
			foreach (int p in _players)
			{
				if (Behind(p, tick))
				{
					if (waiting == null) waiting = new List<int>();
					waiting.Add(p);
				}
			}
			return waiting == null ? Array.Empty<int>() : waiting.ToArray();
		}
	}

	/// <summary>Client only. The game thread can hand off input before its next tick is due, including
	/// when waiting for a frame. Never claim to have run a tick just because its packet arrived.</summary>
	internal bool TryFlushInput(out long progress, out List<NetCommand> orders)
	{
		lock (_lock)
		{
			progress = NextTick - 1;
			if (Host || _pending.Count == 0)
			{
				orders = null;
				return false;
			}
			orders = DrainInput(progress);
			return true;
		}
	}

	private List<NetCommand> DrainInput(long tick)
	{
		_acked = tick;
		var orders = new List<NetCommand>(_pending);
		_pending.Clear();
		return orders;
	}

	/// <summary>
	/// Tick <paramref name="tick"/> is starting. Host: the frame for tick + delay is made from the host's and the players'
	/// commands so far, and returned to be sent to every player (tick -1 if the delay shrank and it exists already).
	/// Player: its new commands are returned to be sent to the host (tick = the tick it is running, its progress), or
	/// tick -1 when there is nothing to send and no acknowledgement is due.
	/// </summary>
	public (long tick, List<NetCommand> cmds) CommitFor(long tick)
	{
		lock (_lock)
		{
			if (!Host)
			{
				// Normally piggyback on orders or report every third tick. When several frames
				// are queued, let the host see catch-up without waiting for another two ticks.
				int interval = _last - tick >= _slack ? 1 : AckEvery;
				if (_pending.Count == 0 && tick - _acked < interval)
				{
					return (tick: -1L, cmds: null);
				}
				return (tick: tick, cmds: DrainInput(tick));
			}
			long num = tick + Delay;
			if (num <= _last)
			{
				return (tick: -1L, cmds: null);
			}
			// _last covers skipped ticks; Take treats a missing frame as empty.
			List<NetCommand> frame = new List<NetCommand>(_pending);
			_pending.Clear();
			if (frame.Count > 1)
			{
				frame.Sort(NetCommand.Compare);
			}
			_frames[num] = frame;
			_last = num;
			for (int i = _leaving.Count - 1; i >= 0; i--)
			{
				int p = _leaving[i];
				// A leave is effective at the start of its frame. Finish accepted orders
				// while the sender is still in-game, without waiting for another ack.
				if (frame.Exists(c => c.Player == p)) continue;
				_leftAt[p] = num;
				_leaving.RemoveAt(i);
			}
			return (tick: num, cmds: frame);
		}
	}

	/// <summary>Host: the players whose leave the frame of this tick carries.</summary>
	public int[] LeavingAt(long tick)
	{
		lock (_lock)
		{
			List<int> leaving = null;
			foreach (int p in _roster)
			{
				if (_leftAt[p] == tick)
				{
					if (leaving == null) leaving = new List<int>();
					leaving.Add(p);
				}
			}
			return leaving == null ? Array.Empty<int>() : leaving.ToArray();
		}
	}

	/// <summary>Host: a player's commands and progress (it is running <paramref name="ranTo"/>). Its commands go into the next frame.</summary>
	public void ReceiveFrom(int player, long ranTo, List<NetCommand> cmds)
	{
		lock (_lock)
		{
			if (!Host || !_ranTo.ContainsKey(player) || _leftAt[player] != long.MaxValue || _leaving.Contains(player))
			{
				return;
			}
			// _last is the last frame this host has actually issued. Future reports must not
			// disable backpressure or prevent a later genuine acknowledgement being applied.
			if (ranTo > _ranTo[player] && ranTo <= _last)
			{
				_ranTo[player] = ranTo;
			}
			foreach (NetCommand cmd in cmds)
			{
				// The sender's player number isn't trusted: it is whoever this connection is.
				cmd.Player = (byte)player;
				_pending.Add(cmd);
			}
		}
	}

	/// <summary>Host: stop waiting now, then sequence the departure after the player's final commands.</summary>
	public void Leave(int player)
	{
		lock (_lock)
		{
			if (Host && player != Me && Array.IndexOf(_players, player) >= 0)
			{
				_players = Array.FindAll(_players, p => p != player);
				_leaving.Add(player);
				Log.Info($"LockstepHub: player {player} leaving after pending orders (last frame {_last}, next tick {NextTick})");
			}
		}
	}

	/// <summary>Player: the host's frame for a tick and who leaves at it. Frames come in order; ticks skipped (the host's delay grew) are empty.</summary>
	public void ReceiveFrame(long tick, int[] leaving, List<NetCommand> cmds)
	{
		lock (_lock)
		{
			if (Host || tick <= _last)
			{
				return;
			}
			if (tick != _last + 1)
			{
				Gaps++;
			}
			_frames[tick] = cmds;
			_last = tick;
			foreach (int p in leaving)
			{
				if (_leftAt.TryGetValue(p, out var at) && at == long.MaxValue)
				{
					_leftAt[p] = tick;
				}
			}
			if (leaving.Length != 0)
			{
				_players = Array.FindAll(_players, p => _leftAt[p] == long.MaxValue);
			}
		}
	}

	public bool Has(long tick, ushort kind)
	{
		lock (_lock)
		{
			if (_frames.TryGetValue(tick, out var frame))
			{
				foreach (NetCommand c in frame)
				{
					if (c.Kind == kind) return true;
				}
			}
			return false;
		}
	}

	public List<NetCommand> Take(long tick)
	{
		lock (_lock)
		{
			if (!_frames.TryGetValue(tick, out var value))
			{
				value = new List<NetCommand>();
			}
			_frames.Remove(tick);
			NextTick = tick + 1;
			return value;
		}
	}
}
