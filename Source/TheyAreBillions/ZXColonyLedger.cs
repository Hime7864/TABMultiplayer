using System;
using DXVision;
using ZX;
using ZX.Entities;

internal static class ZXColonyLedger
{
	internal enum Resource : byte { Gold, Wood, Stone, Iron, Oil }

	// Lives with the economy, not the HUD. Population comes from upkeep;
	// structures and soldiers change on scene, construction and death events.
	internal struct Account
	{
		internal int Army, ArmyValue, StructureValue, Kills, BuildingsLost, UnitsLost, Penalty;
	}

	internal static bool Pending { get; private set; }
	internal static event Action<byte, byte, Resource, int, int> Transferred;

	internal static void Reset() => Pending = false;

	internal static (int Colonists, int Army, int Kills, int BuildingsLost, int UnitsLost, int Score) Stats(byte seat)
	{
		if (!ZXCoop.Started || seat >= ZXCoop.PlayerCount) return default;
		using var scope = ZXColonies.Use(seat);
		var state = ZXLevelState.GetInstance();
		ref var account = ref state.Ledger(seat);
		int colonists = state.GetValue284();
		return (colonists, account.Army, account.Kills, account.BuildingsLost, account.UnitsLost,
			colonists + account.ArmyValue + account.StructureValue + account.Kills - account.Penalty);
	}

	private static int Points(ZXEntityDefaultParams p) => (p.GoldCost + p.WoodCost + p.StoneCost + p.IronCost + p.OilCost) / 10;

	// The telescope is built on top of an existing command center.
	private static bool Completed(Structure structure) =>
		(!structure.IsBeingBuilt || structure is CommandCenter) && structure is not Building { Infected: true };

	// Walls and traps are Structures but not Buildings, so an economy-only
	// tally would miss them. Remember the contribution to make removals and
	// infection idempotent even if disposal is deferred to the following tick.
	internal static void Refresh(ZXEntity actor, bool removed = false)
	{
		if (actor.Team != ZXTeamType.Player) return;
		removed |= actor.Disposed;
		if (actor is HumanArmyUnit soldier)
		{
			int points = removed || soldier.GetLife().DeathProccessed ? 0 : Math.Max(2, Points(soldier.GetParams()));
			if (soldier.LedgerValue == points) return;
			ref var account = ref ZXLevelState.GetInstance().Ledger(soldier.Colony);
			if (soldier.LedgerValue == 0) account.Army++;
			else if (points == 0) account.Army--;
			account.ArmyValue += points - soldier.LedgerValue;
			soldier.LedgerValue = points;
			return;
		}
		if (actor is not Structure structure) return;
		int value = 0;
		if (!removed && Completed(structure))
		{
			value = Points(structure.GetParams());
			if (structure is CommandCenter { TelescopeEnabled: true, IsBeingBuilt: false })
				value += Points(ZXGame.GetInstance().GetDefaultParams(typeof(TheGreatTelescope)));
		}
		if (structure.LedgerValue == value) return;
		ZXLevelState.GetInstance().Ledger(structure.Colony).StructureValue += value - structure.LedgerValue;
		structure.LedgerValue = value;
	}

	internal static void Lost(ZXEntity entity, byte? attacker = null)
	{
		if (!ZXCoop.Started) return;
		var state = ZXLevelState.GetInstance();
		if (entity is Zombie { Team: ZXTeamType.Zombie } && attacker is byte killer)
		{
			state.Ledger(killer).Kills++;
			return;
		}
		if (entity.Team != ZXTeamType.Player) return;
		ref var account = ref state.Ledger(entity.Colony);
		switch (entity)
		{
			case Structure structure when Completed(structure):
				account.BuildingsLost++;
				account.Penalty += structure.LedgerValue;
				Refresh(structure, removed: true);
				// Match the game's civilian death count, not the number of
				// decorative walkers or extra infected spawned by a building.
				if (structure is Building and not Dwelling { ColonistsAvailable: false })
				{
					var p = structure.GetParams();
					account.Penalty += Math.Max(0, p.WorkersNeeded + p.Colonists - p.WorkersSupply);
				}
				break;
			case HumanArmyUnit soldier:
				account.UnitsLost++;
				account.Penalty += soldier.LedgerValue;
				Refresh(soldier, removed: true);
				break;
			case Colonist or WorkerRunner:
				account.Penalty++;
				break;
		}
	}

	internal static int Stock(byte seat, Resource resource) => ZXCoop.Started && seat < ZXCoop.PlayerCount && resource <= Resource.Oil
		? ZXLevelState.GetInstance().TradeStock(seat, resource) : 0;

	internal static int Capacity(byte seat, Resource resource)
	{
		if (!ZXCoop.Started || seat >= ZXCoop.PlayerCount || resource > Resource.Oil) return 0;
		using var scope = ZXColonies.Use(seat);
		var state = ZXLevelState.GetInstance();
		return resource == Resource.Gold ? state.TotalGoldStorage : state.GetValue1616();
	}

	internal static (int Sent, int Delivered, int Limit) Quote(byte from, byte to, Resource resource, int amount)
	{
		if (!ZXCoop.Started || from == to || from >= ZXCoop.PlayerCount || to >= ZXCoop.PlayerCount ||
			resource > Resource.Oil || !ZXColonies.Alive(from) || !ZXColonies.Alive(to)) return default;
		int free = Capacity(to, resource) - Stock(to, resource);
		if (free <= 0) return default;
		// ceil(free * 4/3) is the smallest gross debit that fills storage.
		int limit = (int)Math.Min(Stock(from, resource), (4L * free + 2) / 3);
		if (limit < 2) return default;
		int sent = Math.Min(amount, limit);
		return sent < 2 ? (0, 0, limit) : (sent, (int)(3L * sent / 4), limit);
	}

	internal static bool Send(byte to, Resource resource, int amount)
	{
		byte from = ZXColonies.Local;
		if (Pending || amount < 2 || amount > Stock(from, resource)) return false;
		var quote = Quote(from, to, resource, amount);
		if (quote.Sent == 0) return false;
		Pending = ZXCoop.QueueTrade(to, resource, quote.Sent);
		return Pending;
	}

	internal static void Apply(byte from, byte to, Resource resource, int amount)
	{
		// Actor identity comes from the sealed frame. Never expand a quote or
		// substitute a smaller donation when other orders spent the sender's funds.
		var quote = Quote(from, to, resource, amount);
		int sent = 0, delivered = 0;
		if (quote.Sent > 0 && Stock(from, resource) >= amount)
		{
			var state = ZXLevelState.GetInstance();
			sent = quote.Sent;
			delivered = quote.Delivered;
			state.TradeStock(from, resource) -= sent;
			state.TradeStock(to, resource) += delivered;
		}
		Settle(from, to, resource, sent, delivered);
	}

	// Every sealed trade ends here, including one that moved nothing. The
	// sender's panel stays locked until it does.
	internal static void Settle(byte from, byte to, Resource resource, int sent, int delivered)
	{
		if (ZXCoop.Restoring) return;
		if (from == ZXColonies.Local) Pending = false;
		else if (to != ZXColonies.Local || sent == 0) return;
		using var presentation = DXSimulationRandom.Presentation();
		Transferred?.Invoke(from, to, resource, sent, delivered);
	}
}
