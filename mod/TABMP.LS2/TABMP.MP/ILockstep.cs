using System.Collections.Generic;
using TABMP.Net;

namespace TABMP.MP;

public interface ILockstep
{
	long NextTick { get; }

	void Preload(IDictionary<long, List<NetCommand>> byTick, long lastTick);

	void Queue(ushort kind, byte[] data, long issueTime);

	bool CanRun(long tick);

	bool WaitingForPartner(long tick);

	(long tick, List<NetCommand> cmds) CommitFor(long tick);

	void ReceiveRemote(long tick, List<NetCommand> cmds);

	bool Has(long tick, ushort kind);

	List<NetCommand> Take(long tick);
}
