using System.Drawing;
using DXVision;
using ZX;
using ZX.Entities;

internal static class ZXColonySurvival
{
	private struct Seat
	{
		internal CommandCenter Center;
		internal Point Cell;
		internal PointF Redirect;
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

	// Running waves retain their old destination. Recompute the routes on loss,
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
				seats[colony].Center = null;
				ZXCoop.CancelElection(colony);
				newlyLost |= 1 << colony;
			}
		}
		if (newlyLost == 0) return;
		if (remaining == 0)
		{
			Defeated = true;
			ZXSystem_GameLevel.GetInstance().DoAction238(arg265: false);
			return;
		}
		lostMask |= newlyLost;
		for (byte colony = 0; colony < count; colony++)
		{
			if ((lostMask & (1 << colony)) == 0) continue;
			Point cell = seats[colony].Cell;
			var survivor = Nearest(cell);
			seats[colony].Redirect = survivor.Cell;
			if ((newlyLost & (1 << colony)) == 0) continue;
			NotifyLoss(colony, cell, survivor, remaining);
		}
	}

	private static void NotifyLoss(byte colony, Point cell, CommandCenter survivor, int remaining)
	{
		using var presentation = DXSimulationRandom.Presentation();
		string status = remaining == 1 ? $"{ZXParty.ColorName(survivor.Colony)} is still in play." : $"{remaining} colonies remain.";
		ZXSystem_GameLevel.GetInstance().DoAction446($"{ZXParty.ColorName(colony)} command center lost. {status}",
			ZXColonies.ColorFor(survivor.Colony), survivor.GetImage184(), delegate
			{
				var target = Nearest(cell);
				if (target != null) DXScene.Current.CameraCenter = target.SceneObject.Center;
			});
	}
}
