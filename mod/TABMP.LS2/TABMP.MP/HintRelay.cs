using System.Collections.Generic;
using TABMP.Net;

namespace TABMP.MP;

/// <summary>
/// 0.26.0: the command flow of the hint sync, behind the lockstep's interface so the session and the capture code keep
/// working unchanged. There is no waiting and no input delay on the host: it runs every player's commands at its next
/// tick in the order they reach it, then sends them to every joining player with that tick
/// (<see cref="HintSync.RelayCommands"/>). A joining PC's game runs a few ticks behind the host's and runs each command at
/// the host's tick, in order with the host's hints (<see cref="HintSync.BeforeTick"/>). A joining player's own commands go
/// to the host and come back with the host's order and tick, so every PC runs them in the same order at the same tick.
/// </summary>
public sealed class HintRelay : ILockstep
{
	private readonly object _lock = new object();

	/// <summary>The host's commands for its next tick (its own and the players', in arrival order).</summary>
	private readonly List<NetCommand> _ready = new List<NetCommand>();

	private readonly int _me;

	private readonly bool _host;

	private readonly bool _solo;

	private readonly int[] _players;

	private uint _seq;

	public HintRelay(int me, bool host, bool solo, int[] players)
	{
		_me = me;
		_host = host;
		_solo = solo;
		_players = (players == null || players.Length == 0) ? new int[2] { 0, 1 } : players;
	}

	public long NextTick { get; private set; }

	public int Delay => 0;

	public int Gaps => 0;

	public int[] Players => _players;

	public void Preload(IDictionary<long, List<NetCommand>> byTick, long lastTick)
	{
	}

	public void Queue(ushort kind, byte[] data, long issueTime)
	{
		NetCommand c;
		lock (_lock)
		{
			c = new NetCommand
			{
				Player = (byte)_me,
				Kind = kind,
				Data = data,
				IssueTime = issueTime,
				Seq = _seq++
			};
			if (_host || _solo)
			{
				_ready.Add(c);
			}
		}
		if (!_host && !_solo)
		{
			HintSync.SendCommandUp(c);
		}
	}

	/// <summary>Host: a player's command arrived; it runs at the next tick (and was relayed to the others).</summary>
	public void AddRemote(NetCommand c)
	{
		lock (_lock)
		{
			_ready.Add(c);
		}
	}

	public bool CanRun(long tick)
	{
		return true;
	}

	public bool WaitingForPartner(long tick)
	{
		return false;
	}

	public bool InAt(int player, long tick)
	{
		return true;
	}

	public int[] WaitingFor(long tick)
	{
		return new int[0];
	}

	public void SetDelay(int delay)
	{
	}

	public (long tick, List<NetCommand> cmds) CommitFor(long tick)
	{
		return (-1L, null);
	}

	public void ReceiveRemote(long tick, List<NetCommand> cmds)
	{
	}

	public bool Has(long tick, ushort kind)
	{
		return false;
	}

	public List<NetCommand> Take(long tick)
	{
		lock (_lock)
		{
			NextTick = tick + 1;
			if (_ready.Count == 0)
			{
				return _empty;
			}
			List<NetCommand> list = new List<NetCommand>(_ready);
			_ready.Clear();
			// every joining PC runs them at this same tick of its game
			if (_host && !_solo)
			{
				HintSync.RelayCommands(list, tick);
			}
			return list;
		}
	}

	private static readonly List<NetCommand> _empty = new List<NetCommand>();
}
