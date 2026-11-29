namespace TABMP.MP;

public enum CmdKind : ushort
{
	HudExecute = 1,
	HudRightClick = 2,
	ChooseMayor = 3,
	SyncState = 4,
	Correct = 5,
	RepairAll = 6,
	TestEnd = 7,
	CancelOrder = 8,
	DebugDump = 50,
	Custom = 100
}
