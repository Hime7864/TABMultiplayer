using System.Drawing;
using DXVision;
using ZX;
using ZX.Components;
using ZX.Entities;

internal static class ZXColonySurvival
{
	internal const int GuardRadius = 6, ClearRadius = 8, RepairSeconds = 8;
	internal const int RepairTicks = RepairSeconds * DXGame.IAUpdatesPerSecond;
	internal enum Rescue { None, ClearEnemies, SendGuard, ClearSite, Repairing }

	private struct Seat
	{
		internal CommandCenter Center;
		internal Point Cell;
		internal PointF Redirect;
		internal Rescue Status;
		internal int GuardSince, Revivals;
	}

	private static readonly Seat[] seats = new Seat[CoopSetup.MaxPlayers];
	private static int count;
	private static int lostMask;

	internal static bool Defeated { get; private set; }

	internal static void Initialize()
	{
		Reset();
		count = ZXCoop.PlayerCount;
		foreach (CommandCenter center in DXGame.Current.EntitiesOfType<CommandCenter>())
		{
			if (center.Team == ZXTeamType.Player)
				seats[center.Colony] = new Seat { Center = center, Cell = center.Cell };
		}
	}

	internal static void Reset()
	{
		System.Array.Clear(seats, 0, count);
		count = lostMask = 0;
		Defeated = false;
	}

	internal static CommandCenter Center(byte colony)
	{
		CommandCenter center = seats[colony].Center;
		return center != null && center.InScene && !center.Disposed && center.Team == ZXTeamType.Player &&
			!center.Infected && center.GetLife().IsAlive ? center : null;
	}

	internal static bool Alive(byte colony) => Center(colony) != null;

	internal static Point Cell(byte colony) => seats[colony].Cell;

	// Lost centers count too: their cells stay the target until a wave is redirected.
	internal static bool IsCenterCell(Point cell)
	{
		for (int i = 0; i < count; i++)
			if (seats[i].Center != null && seats[i].Cell == cell) return true;
		return false;
	}

	internal static Rescue Status(byte colony) => seats[colony].Status;
	internal static int Progress(byte colony) => Status(colony) == Rescue.Repairing
		? DXGame.Current.IAIterationInt - seats[colony].GuardSince : 0;

	// The checkpoint already includes the simulation tick. The elapsed part
	// is at most RepairTicks; a never-lost seat contributes zero.
	internal static int RescueState(byte colony) =>
		(seats[colony].Revivals * 5 + (int)Status(colony)) * (RepairTicks + 1) + Progress(colony);

	internal static void Focus(byte colony) =>
		DXScene.Current.CameraCenter = DXWorldGrid.ScenePointFromWorldCell(seats[colony].Cell);

	internal static CommandCenter Nearest(Point cell)
	{
		CommandCenter nearest = null;
		int best = int.MaxValue;
		for (byte colony = 0; colony < count; colony++)
		{
			var center = Center(colony);
			if (center == null) continue;
			int distance = cell.Distance2To(center.Cell);
			if (distance >= best) continue;
			best = distance;
			nearest = center;
		}
		return nearest;
	}

	internal static CommandCenter Next(byte after)
	{
		for (int offset = 1; offset <= count; offset++)
		{
			var center = Center((byte)((after + offset) % count));
			if (center != null) return center;
		}
		return null;
	}

	// Running waves retain their old destination. Recompute on loss or rescue,
	// not for each infected, including routes that led to a later casualty.
	internal static PointF Redirect(PointF destination)
	{
		if (lostMask == 0 || Defeated) return destination;
		for (int i = 0; i < count; i++)
			if ((lostMask & (1 << i)) != 0 && destination == seats[i].Cell)
				return seats[i].Redirect;
		return destination;
	}

	internal static void Tick()
	{
		if (count == 0 || Defeated) return;
		int newlyLost = 0;
		int remaining = 0;
		for (byte colony = 0; colony < count; colony++)
		{
			if ((lostMask & (1 << colony)) != 0) continue;
			if (Alive(colony)) remaining++;
			else
			{
				ZXCoop.CancelElection(colony);
				newlyLost |= 1 << colony;
			}
		}
		if ((newlyLost | lostMask) == 0) return;
		if (remaining == 0)
		{
			Defeated = true;
			ZXSystem_GameLevel.GetInstance().DoAction238(arg265: false);
			return;
		}
		// Evaluate every rescue against the same surviving colonies. In
		// particular a simultaneous final loss always beats a finishing repair.
		lostMask |= newlyLost;
		int rescued = 0;
		for (byte colony = 0; colony < count; colony++)
		{
			int bit = 1 << colony;
			if ((lostMask & bit) == 0) continue;
			if ((newlyLost & bit) != 0) Notify(colony, restored: false);
			if (Guarded(ref seats[colony])) rescued |= bit;
		}
		if ((newlyLost | rescued) == 0) return;
		lostMask &= ~rescued;
		if (rescued != 0)
		{
			for (byte colony = 0; colony < count; colony++)
				if ((rescued & (1 << colony)) != 0) Restore(colony);
			ZXLevelState.GetInstance().DoAction149();
		}
		for (byte colony = 0; colony < count; colony++)
			if ((lostMask & (1 << colony)) != 0)
				seats[colony].Redirect = Nearest(seats[colony].Cell).Cell;
		// Marching infected sleep between watches. They must notice the new goal.
		foreach (Zombie zombie in DXGame.Current.EntitiesOfType(typeof(Zombie))) zombie.IdleUntil = 0;
	}

	private static bool Guarded(ref Seat seat)
	{
		Rescue status = Inspect(seat.Center);
		// Network turns can keep arriving while paused. Only completed AI
		// ticks count; leaving or being contested breaks the continuous hold.
		int now = DXGame.Current.IAIterationInt;
		if (status != seat.Status)
		{
			seat.Status = status;
			seat.GuardSince = now;
		}
		return status == Rescue.Repairing && now - seat.GuardSince >= RepairTicks;
	}

	private static Rescue Inspect(CommandCenter center)
	{
		// Attachment is deferred; do not begin before the infection has
		// released its occupants into the world.
		if (!center.Infected || !center.GetComponent<CInfected>().ZombiesRaised ||
			DXWorldGrid.AnyEntityInCellCircle(center.Cell, ClearRadius, (uint)(ZXBodyMask.Zombie | ZXBodyMask.Scavenger)))
			return Rescue.ClearEnemies;

		bool guard = false;
		Rectangle footprint = center.CellArea;
		foreach (var item in DXWorldGrid.GetEntitiesInCircle(center.Cell, GuardRadius, (uint)ZXBodyMask.Unit))
		{
			if (item is not Unit unit || !unit.InScene || unit.Disposed || !unit.GetLife().IsAlive) continue;
			// Infection removed the static body. Never rebuild around a unit.
			if (footprint.Contains(unit.Cell)) return Rescue.ClearSite;
			if (unit is HumanArmyUnit && unit.Team == ZXTeamType.Player &&
				(lostMask & (1 << unit.Colony)) == 0) guard = true;
		}
		return guard ? Rescue.Repairing : Rescue.SendGuard;
	}

	private static void Restore(byte colony)
	{
		using var scope = ZXColonies.Use(colony);
		ref Seat seat = ref seats[colony];
		var center = seat.Center;
		// Keep the original actor, ownership, upgrades and economy. Detaching
		// infection restores its normal collision body, grid mask and ledger.
		center.GetLife().RestoreLife();
		center.RemoveComponent<CInfected>();
		center.DoAction388();
		center.GetSelectable().Enabled = true;
		center.GetComponent<CEnergyTransferer>()?.DoAction147();
		seat.Status = Rescue.None;
		seat.Revivals++;
		Notify(colony, restored: true);
	}

	private static void Notify(byte colony, bool restored)
	{
		if (ZXCoop.Restoring) return;
		using var presentation = DXSimulationRandom.Presentation();
		string color = ZXParty.ColorName(colony);
		string message = restored ? $"{color} Command Center restored." :
			$"{color} fell. Clear the ruins and guard them with an allied unit for {RepairSeconds}s.";
		ZXSystem_GameLevel.GetInstance().DoAction446(seats[colony].Cell, message,
			ZXColonies.ColorFor(colony), seats[colony].Center.GetImage184());
	}
}
