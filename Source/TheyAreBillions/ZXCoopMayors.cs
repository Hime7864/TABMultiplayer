using System;
using System.Drawing;
using DXVision;
using DXVision.GUI;
using ZX;
using ZX.GUI;
using ZX.GameSystems;

internal static partial class ZXCoop
{
	// Election state belongs to a permanent colony, never a peer connection or
	// a window. Replaying the same turn creates the same offers without any UI.
	private static readonly (ZXMayor First, ZXMayor Second)[] elections = new (ZXMayor, ZXMayor)[CoopSetup.MaxPlayers];
	private static int pendingMayors;
	private static bool ChoosingMayor => (pendingMayors & (1 << ZXColonies.Local)) != 0;
	private static ZXWindow mayorWindow;
	private static int displayedWait;

	internal static void CheckElections(ZXLevelState state)
	{
		for (byte seat = 0; seat < PlayerCount; seat++)
		{
			if (!ZXColonies.Alive(seat) || (pendingMayors & (1 << seat)) != 0) continue;
			using var scope = ZXColonies.Use(seat);
			int level = state.MayorStates.Count + 1;
			if (level > 4 || state.GetValue284() < ZXMayor.GetValue600(level)) continue;
			// Never draw from the world or presentation RNG: another player's
			// timing, election or choice cannot change this pair.
			int seed = unchecked(session.Seed ^ ((seat + 1) * 0x45d9f3b) ^ (level * 0x1b873593));
			elections[seat] = ZXMayor.Candidates(level, new DXRandom(seed));
			pendingMayors |= 1 << seat;
		}
	}

	internal static bool Mayor(byte level, bool second) => ChoosingMayor && elections[ZXColonies.Local].First.Level == level &&
		Queue(new CoopLockstep.Order { Action = CoopLockstep.Kind.Mayor, Slot = level, Value = second ? 1 : 0 });

	private static void ApplyMayor(byte seat, byte level, bool second)
	{
		var pair = elections[seat];
		// The authenticated sender selects only from its current tier. Ignore
		// duplicates and delayed orders, even if another election has opened.
		if (pair.First?.Level != level || !ZXColonies.Alive(seat)) return;
		ZXGame.GetInstance().ElectMayor(second ? pair.Second : pair.First, second ? pair.First : pair.Second);
		CancelElection(seat);
	}

	internal static void CancelElection(byte seat)
	{
		pendingMayors &= ~(1 << seat);
		elections[seat] = default;
	}

	private static void PumpMayors()
	{
		if (pendingMayors == 0 && mayorWindow == null && displayedWait == 0) return;
		using var presentation = DXSimulationRandom.Presentation();
		if (!ChoosingMayor && mayorWindow != null)
		{
			mayorWindow.DoAction546(null);
			mayorWindow = null;
		}
		int wait = ChoosingMayor ? 0 : pendingMayors;
		if (displayedWait != wait)
		{
			displayedWait = wait;
			var level = ZXSystem_GameLevel.GetInstance();
			if (wait == 0) level.DoAction528();
			else
			{
				byte seat = 0;
				while ((wait & (1 << seat)) == 0) seat++;
				level.DoAction590($"Waiting for {ZXColonyPortraits.Name(seat)} to choose a mayor…", Color.Gold, 0);
			}
		}
		if (!ChoosingMayor || mayorWindow != null || DXModalScreen.IsInModal) return;
		using var scope = ZXColonies.Use(ZXColonies.Local);
		var pair = elections[ZXColonies.Local];
		mayorWindow = ZXGame.GetInstance().ShowMayorChoice(pair.First, pair.Second);
	}

	private static void CloseElectionWindow()
	{
		displayedWait = 0;
		if (mayorWindow?.Scene != null) DXModalScreen.RemoveModal(mayorWindow);
		mayorWindow = null;
	}

	private static void ResetElections()
	{
		pendingMayors = 0;
		Array.Clear(elections, 0, elections.Length);
		CloseElectionWindow();
		var game = ZXGame.GetInstance();
		foreach (var definition in game.Dictionary11.Values) definition.ColonyParams = null;
		foreach (var command in game.List3) command.ColonyCommands = null;
	}
}
