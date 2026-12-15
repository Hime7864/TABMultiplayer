using System.Collections.Generic;
using TABMP.Net;

namespace TABMP.MP;

/// <summary>
/// The lockstep: collects every player's commands per tick and tells the driver when a tick may run (when every
/// player's commands for it are known). <see cref="Lockstep"/> is the 2-player mode, <see cref="LockstepHub"/> the 3+
/// player mode (the host sequences every player's commands into one frame per tick).
/// </summary>
public interface ILockstep
{
	/// <summary>The next tick to run.</summary>
	long NextTick { get; }

	/// <summary>Replay: every tick's commands are known in advance (from the recording).</summary>
	void Preload(IDictionary<long, List<NetCommand>> byTick, long lastTick);

	/// <summary>Queues a command for the next commit and returns its per-player sequence, including zero.</summary>
	uint Queue(ushort kind, byte[] data, long issueTime);

	/// <summary>True when every player's commands for the tick are here.</summary>
	bool CanRun(long tick);

	/// <summary>True if the tick is held up by another player's commands.</summary>
	bool WaitingForPartner(long tick);

	/// <summary>The input delay in ticks.</summary>
	int Delay { get; }

	/// <summary>Commits that skipped ticks (a grown delay), for the diagnostics.</summary>
	int Gaps { get; }

	/// <summary>The player numbers taking part.</summary>
	int[] Players { get; }

	/// <summary>True when the player takes part in the tick (false after its leave tick).</summary>
	bool InAt(int player, long tick);

	/// <summary>The players whose commands hold the tick back.</summary>
	int[] WaitingFor(long tick);

	/// <summary>Changes the input delay (the automatic delay).</summary>
	void SetDelay(int delay);

	/// <summary>When tick n runs, this player's commands for tick n + delay are final: returns that tick and the commands to send (tick -1 if nothing to commit).</summary>
	(long tick, List<NetCommand> cmds) CommitFor(long tick);

	/// <summary>Another player's commands for a tick arrived.</summary>
	void ReceiveRemote(long tick, List<NetCommand> cmds);

	/// <summary>True if the tick has a command of this kind (from anyone).</summary>
	bool Has(long tick, ushort kind);

	/// <summary>The tick's commands of every player, in run order (issue time, player, sequence).</summary>
	List<NetCommand> Take(long tick);
}
