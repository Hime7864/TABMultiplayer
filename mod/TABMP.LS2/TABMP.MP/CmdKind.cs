namespace TABMP.MP;

/// <summary>The kinds of lockstep commands (<see cref="TABMP.Net.NetCommand.Kind"/>). The values are the protocol and the recording format: never renumber them.</summary>
public enum CmdKind : ushort
{
	/// <summary>A HUD command executed on a target (build, train, ability...): a <see cref="HudSnapshot"/>.</summary>
	HudExecute = 1,
	/// <summary>A right click with units selected (move, attack): a <see cref="HudSnapshot"/>.</summary>
	HudRightClick = 2,
	/// <summary>The mayor chosen in the mayor window (see <see cref="Mayors"/>).</summary>
	ChooseMayor = 3,
	/// <summary>Reserved (an early state-sync experiment; ignored).</summary>
	SyncState = 4,
	/// <summary>Reserved (an early correction experiment; ignored).</summary>
	Correct = 5,
	/// <summary>The HUD's "repair all buildings".</summary>
	RepairAll = 6,
	/// <summary>Test keys: win or lose the game now (<see cref="EndGame"/>).</summary>
	TestEnd = 7,
	/// <summary>Cancel a queued production order (<see cref="Queue"/>).</summary>
	CancelOrder = 8,
	/// <summary>mc37 test key: a command center overrun or destroyed as by the zombies (<see cref="Fallen"/>): the game ends.</summary>
	TestFallCC = 9,
	/// <summary>0.22.0: resources sent to a teammate's colony, taxed (<see cref="Supplies"/>).</summary>
	SendSupplies = 10,
	/// <summary>Reserved (a diagnostics dump; ignored).</summary>
	DebugDump = 50,
	Custom = 100
}
