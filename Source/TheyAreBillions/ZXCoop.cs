using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using DXVision;
using ZX;
using ZX.Behaviours;
using ZX.Commands;
using ZX.Components;
using ZX.Entities;
using ZX.GameSystems;
using Kind = CoopLockstep.Kind;
using Order = CoopLockstep.Order;
using Part = CoopCheckpoint.Part;
using NetworkStepResult = DXVision.DXGame.NetworkStepResult;

internal static partial class ZXCoop
{
	private static CoopLockstep session;
	private static readonly Stopwatch waiting = new Stopwatch();
	private static bool leaving, shift;
	private static string failure;
	private static string matchInfo;
	internal static ZXCoopDiagnostics Diagnostics { get; private set; }
	internal static bool Active => session != null;
	internal static int PlayerCount => session?.PlayerCount ?? 1;
	internal static bool Started => waiting.IsRunning;
	internal static bool SharedRoutes { get; private set; }
	internal static bool Shift => Active ? shift : DXInputState.Current.IsKeyPressed(DXKeys.Shift);

	internal static ZXRandomLevelParams MapParameters(CoopSetup setup, int playerCount) => new ZXRandomLevelParams
	{
		Name = "Steam Co-op", CoopPlayers = playerCount, Spawn = setup.Spawn, Seed = setup.Seed,
		Distribution = setup.Distribution, LegacyTerrain = setup.LegacyTerrain || setup.IsWorkshop,
		ThemeType = setup.Theme, NCells = CoopSetup.Sizes[setup.SizeIndex],
		FactorGameDuration = CoopSetup.Days[setup.DaysIndex] / 100f,
		FactorZombiePopulation = CoopSetup.Population[setup.PopulationIndex] / 100f,
		DifficultyType = (ZXSurvivalDifficultyType)Math.Min(setup.DaysIndex, setup.PopulationIndex)
	};

	internal static void Start(CoopSetup setup)
	{
		int seed = setup.Seed;
		byte local = ZXParty.LocalSeat;
		int playerCount = ZXParty.PlayerCount;
		var game = ZXGame.GetInstance();
		bool rebuild = Active;
		void ResetWorld()
		{
			if (rebuild)
			{
				game.DoAction192();
				game.ClearEntities();
			}
			game.ResetNetworkClock();
			// Warm pooled clones consume a different number of IDs than new ones.
			DXEntityPool.Clear();
			DXSimulationRandom.Reset(seed);
		}
		if (!rebuild)
		{
			ResetWorld();
			ZXCoopDiagnostics.OpenLog();
			DXLog.Write($"Co-op build {typeof(ZXCoop).Module.ModuleVersionId:N} · {DateTime.UtcNow:O}");
		}
		Diagnostics = playerCount > 1 ? new ZXCoopDiagnostics() : null;
		reported = false;
		matchInfo = $"Multiplayer: seat {local} of {playerCount} players, seed {seed}, {setup.Theme}, {CoopSetup.Sizes[setup.SizeIndex]} cells, {CoopSetup.Days[setup.DaysIndex]} days, {CoopSetup.Population[setup.PopulationIndex]}% infected, {setup.Distribution} density, {setup.Spawn} starts.";
		DXLog.Write(matchInfo);
		ZXGame.DoAction673(ZXGame.ZXPlayerModeType.Multiplayer);
		ZXColonies.Local = local;
		SharedRoutes = !setup.LegacyRoutes;
		bool SendFrame(byte[] data)
		{
			bool sent = ZXParty.Send(data);
			// Native transport callbacks run inside the tick, before order placement and physics.
			DXSimulationRandom.SetSimulationMath();
			return sent;
		}
		PrepareHistory();
		workshop = setup.IsWorkshop ? new WorkshopEvents() : null;
		session = new CoopLockstep(seed, playerCount, ZXParty.LocalLink, SendFrame, Apply, CaptureSaveCheckpoint, ZXParty.Seats, journal);
		game.InputEnabled = false;
		game.ResetInput();
		var column = ZXGame.GetValue1524("LoadingMessages", "Text");
		var tips = game.TableManagerStrings["LoadingMessages"].Rows.Select(row => row.Value[column]).ToList();
		Exception loadError = null;
		game.DoAction113(20, delegate
		{
			DXSimulationRandom.Enter();
			try
			{
				if (setup.IsWorkshop)
				{
					ZXCoopWorkshop.Start(setup, playerCount);
					return;
				}
				var map = MapParameters(setup, playerCount);
				ZXGameState.SetInstance(new ZXGameState(map.Name) { GameMode = ZXGameModeType.Survival, SurvivalModeParams = map });
				ZXLevelState.SetInstance(new ZXLevelState());
				ZXLevelState.GetInstance().DoAction187();
				var level = DXSystem.Load<ZXSystem_GameLevel>(enabled: false);
				game.CurrentGameSystem = level;
				level.DoAction665(ZXRandomLevelGenerator.DoAction186(map));
			}
			catch (Exception ex) { loadError = ex; }
			finally { DXSimulationRandom.Exit(); }
		}, delegate
		{
			if (loadError != null)
			{
				DXLog.Write("Co-op map generation failed: " + loadError);
				failure = "Could not load the co-op map: " + loadError.Message;
				return;
			}
			if (leaving) return;
			// The loader and game thread have separate thread-static behaviour RNGs.
			DXBehaviour<BData>.Seed = seed;
			DXSimulationRandom.Enter();
			try { game.CurrentGameSystem.DoAction805(); }
			finally { DXSimulationRandom.Exit(); }
		}, tips, arg162: true, beforeLoad: rebuild ? ResetWorld : null);
	}

	internal static void Ready()
	{
		if (!Active || leaving || waiting.IsRunning) return;
		ZXLevelState.GetInstance().ApplyCoopMapReveal();
		ZXColonySurvival.Initialize();
		DXSimulationRandom.BeginGameplay(session.Seed);
		DXBehaviour<BData>.GlobalRandom.Initialize(session.Seed);
		if (PlayerCount > 1)
			ZXSystem_GameLevel.GetInstance().DoAction590("Waiting for all colonies to be ready...", Color.Gold, 0);
		waiting.Restart();
		foreach (Structure structure in ZXColonies.Entities<Structure>()) ZXColonyLedger.Refresh(structure);
		foreach (HumanArmyUnit soldier in ZXColonies.Entities<HumanArmyUnit>()) ZXColonyLedger.Refresh(soldier);
		// The fade ends on the presentation clock. Queue the opening event now;
		// its first action runs only after the initial state barrier is sealed.
		workshop?.Enqueue(ZXLevelExtension.GetInstance().ScriptOnGameStart);
		DXGame.Current.NetworkStep = Step;
		DXGame.Current.RestoringNetwork = Restoring;
	}

	internal static bool Receive(byte sender, byte[] data, int offset, int length, bool bundled)
	{
		if (!Active || leaving || failure != null || session.Desynced) return false;
		try
		{
			if (bundled) session.ReceiveBundle(data, offset, length);
			else session.Receive(sender, data, offset, length);
			DXGame.Current.NotifyNetworkInput();
			return true;
		}
		catch (Exception ex) when (ex is IOException || ex is InvalidDataException) { failure = ex.Message; return false; }
	}

	private static NetworkStepResult Step()
	{
		if (!Started || rebuildPending || ZXParty.Recovering || ZXParty.LinkInterrupted || session.Desynced)
			return NetworkStepResult.Hold;
		if (leaving || failure != null || ZXLevelState.GetInstance().EndStatus != 0)
		{
			if (Restoring)
			{
				DXGame.Current.RestoringNetwork = false;
				if (!leaving && failure == null) failure = "The match ended before the saved turn.";
			}
			return NetworkStepResult.Hold;
		}
		try
		{
			if (Restoring) return RestoreTurn();
			int previous = session.Turn;
#if COLONY_CHECK
			CheckInputs(previous);
			if (HoldScenario || ZXParty.Recovering || rebuildPending || session.Desynced) return NetworkStepResult.Hold;
#endif
			if (ZXParty.IsHost) session.SuggestedLead = ZXParty.SuggestedLead;
			session.Step();
			if (session.Turn != previous)
			{
				if (previous == 0)
				{
					using var presentation = DXSimulationRandom.Presentation();
					var game = DXGame.Current;
					game.ResetInput();
					// A button held through loading isn't a fresh click.
					if (game.Focused) game.Platform.ReadInputState(game.InputState);
					game.InputEnabled = true;
					if (PlayerCount > 1 || ZXParty.Resume != null) ZXSystem_GameLevel.GetInstance().DoAction528();
				}
				waiting.Restart();
				FinishTurn();
#if COLONY_CHECK
				CheckResult(session.Turn);
#endif
			}
			else
			{
				// Slow peers can still be restoring. Lobby heartbeats detect disconnects
				// until their initial checkpoint arrives.
				if (previous == 0 && ZXParty.Resume == null && waiting.Elapsed.TotalSeconds > 180)
					failure = "Timed out waiting for the other player.";
				return NetworkStepResult.AwaitInput;
			}
			return !DXGame.Current.Paused && !ZXColonySurvival.Defeated ? NetworkStepResult.Advance : NetworkStepResult.Hold;
		}
		catch (Exception ex) when (ex is IOException || ex is InvalidDataException)
		{
			DXGame.Current.RestoringNetwork = false;
			if (!session.Desynced) failure = ex.Message;
			return NetworkStepResult.Hold;
		}
	}

	internal static bool IsCurrentCheckpoint(int number) => Active && session.IsCurrentCheckpoint(number);
	internal static int ConflictTurn => session.DesyncTurn;

	// Read scalar state only. A crash can occur while a world is being replaced
	// or with a simulation lock held. Do not enumerate entities or call Steam.
	internal static void WriteCrashContext(TextWriter report)
	{
		var current = session;
		report.WriteLine($"Party: {ZXParty.State} | Tick: {DXGame.Current?.IAIterationInt} | Physics: {DXPhysicWorld.Iteration}");
		if (current == null) return;
		report.WriteLine(matchInfo);
		report.WriteLine($"Role: {(ZXParty.IsHost ? "Host" : "Guest")} | World turn: {WorldTurn} | Session turn: {current.Turn} | Paused: {current.Paused} | Restoring: {Restoring}");
		var setup = ZXParty.Setup;
		if (setup?.IsWorkshop == true) report.WriteLine($"Workshop: {setup.WorkshopId}");
	}

	private static void RecordDesync() => LogDifference(session.DesyncReport(), session.Turn == 0);

	internal static void LogDifference(string detail, bool opening = false)
	{
		bool append = reported;
		reported = true;
		string report = append ? detail :
			$"{DateTime.UtcNow:O}  Build {typeof(ZXCoop).Module.ModuleVersionId:N}\n{matchInfo}\n{Diagnostics?.Summary}\n{detail}";
		DXLog.Write(report);
		try
		{
			using (var log = new StreamWriter(Path.Combine(ZXGame.GetText542(), "CoopDesync.txt"), append))
				log.WriteLine(report);
			if (opening) Diagnostics?.SaveOpening();
		}
		catch (Exception ex) when (CoopSave.FileError(ex))
		{
			DXLog.Write("Could not save the desync report: " + ex.Message);
		}
	}

	internal static string Disconnected(string reason)
	{
		if (Active)
		{
			if (session.Desynced && !reported) RecordDesync();
			string recovery = SaveOnDeparture();
			if (recovery != null && (failure ?? reason) != null) reason = (failure ?? reason) + " " + recovery;
			else reason = failure ?? reason;
			leaving = true;
		}
		return reason;
	}

	// Do not transition scenes during the simulation callback or race a loader.
	internal static void Pump()
	{
		if (!Active) return;
#if COLONY_CHECK
		if (CheckRequested && Started && !leaving)
		{
			try { ZXParty.PumpCheck(); }
			catch (Exception ex) when (CoopSave.FileError(ex)) { FinishCheck(ex.Message); }
		}
#endif
		if (rebuildPending && !leaving)
		{
			RebuildWorld();
			return;
		}
		if (!leaving && failure == null && !ZXParty.Recovering && Started && !Restoring && !MatchOver)
		{
			if (session.Desynced)
			{
				if (!reported) RecordDesync();
				if (session.Turn == 0) failure = "Initial colony states differ. No orders were accepted.";
				else ZXParty.RequestSync(true);
			}
			// A solo match has no peer to wait for. Its long stalls are local, such as the PC sleeping.
			else if (PlayerCount > 1 && session.Turn > 0 && waiting.Elapsed.TotalSeconds > 30) ZXParty.RequestSync(false);
			else PumpPeriodicSave();
		}
		if (failure != null && !leaving)
		{
#if COLONY_CHECK
			if (CheckRequested) FinishCheck(failure);
#endif
			leaving = true;
			ZXParty.Fail(failure);
		}
		if (!leaving && Started && !Restoring && !ZXParty.Recovering && session.CanIssueOrders)
		{
			workshop?.Present();
			if (workshop?.Waiting != true || mayorWindow != null) PumpMayors();
		}
		if (leaving && !ZXGame.GetInstance().Flag15) ZXGame.GetInstance().DoAction717(null, arg123: true);
	}

	internal static void Stop()
	{
		if (!Active) return;
		SaveOnDeparture();
		ClearHistory();
		ResetElections();
		workshop?.CloseWindow();
		workshop = null;
		if (session.Turn == 0) DXGame.Current.InputEnabled = true;
		session = null;
		ZXColonyLedger.Reset();
		ZXColonySurvival.Reset();
		ZXColonies.Local = 0;
		leaving = shift = reported = rebuildPending = SharedRoutes = false;
		priorGroups = null;
		priorView = null;
		turnBase = 0;
		failure = null;
		waiting.Reset();
		ZXParty.Leave();
		DXGame.Current.Paused = true;
		DXGame.Current.NetworkStep = null;
		Diagnostics = null;
		DXLog.MatchFile = null;
		ZXGame.DoAction673(ZXGame.ZXPlayerModeType.Singleplayer);
	}

	private static bool Queue(Order order)
	{
		if (leaving || failure != null || ZXParty.Recovering || rebuildPending || !session.CanIssueOrders) return false;
		if (workshop?.Waiting == true && order.Action is not (Kind.WorkshopChoice or Kind.Mayor)) return false;
		if (session.Enqueue(order)) return true;
		ZXSystem_GameLevel.GetInstance().DoAction590("Too many orders in one turn", Color.Orange, 1500);
		return false;
	}

	internal static bool QueueTrade(byte to, ZXColonyLedger.Resource resource, int amount) =>
		Active && session.CanIssueOrders && ZXLevelState.GetInstance().EndStatus == 0 &&
		Queue(new Order { Action = Kind.Trade, Target = to, Slot = (byte)resource, Value = amount });

	internal static void TogglePause() => Queue(new Order { Action = Kind.Pause, Value = session.Paused ? 0 : 1 });
	internal static void Repair() => Queue(new Order { Action = Kind.RepairAll });
	internal static void Cancel(ZXEntity actor, int index)
	{
		if (actor != null && actor.Colony == ZXColonies.Local && actor.Team == ZXTeamType.Player)
			Queue(new Order { Action = Kind.Cancel, Actors = new[] { actor.ID }, Value = index });
	}

	internal static void Submit(ZXCommand command, ZXCommandTarget target)
	{
		if (ZXParty.Recovering || !session.CanIssueOrders) return;
		var ids = CSelectable.ConcurrentHashSet2.ToList().Select(x => x.Entity).OfType<ZXEntity>()
			.Where(e => e.Team == ZXTeamType.Player && e.Colony == ZXColonies.Local && e.ID != 0)
			.Select(e => e.ID).OrderBy(id => id).ToArray();
		if (ids.Length == 0) return;
		if (command?.TargetType == ZXTypeOfCommandTarget.None) target = default;
		if (!ValidPoint(target.Point11)) return;
		// Per-building bonus, passenger and mercenary slots share savegame IDs.
		Queue(new Order { Action = command == null ? Kind.Context : Kind.Command, Value = command?.ID ?? 0, Slot = Slot(command),
			Actors = ids, Target = target.EntityRef3.Entity?.ID ?? 0, Point = target.Point11, Origin = target.Point8,
			Size = target.Size3, Shift = DXInputState.Current.IsKeyPressed(DXKeys.Shift) });
	}

	private static bool ValidPoint(PointF point) => point.X >= 0 && point.Y >= 0 && point.X < DXLevel.Current.NCells && point.Y < DXLevel.Current.NCells;

	private static byte Slot(ZXCommand command) => command switch
	{
		ExtractFromUnitHolderSlot slot => (byte)slot.NSlot,
		EntityBonusCreation bonus => (byte)bonus.NSlot,
		ContractMercenary contract => (byte)contract.NSlot,
		DelayActivation fuse => (byte)fuse.Delay,
		_ => 0
	};

	private static void Apply(byte sender, Order order)
	{
		if (order.Action == Kind.WorkshopChoice)
		{
			workshop?.Choose(sender, order.Value, order.Slot);
			return;
		}
		// A peer may still have in-flight orders from before the prompt. Do not
		// change a choice's requirements while the displayed options are frozen.
		if (workshop?.Waiting == true && order.Action != Kind.Mayor)
		{
			if (order.Action == Kind.Trade)
				ZXColonyLedger.Settle(sender, (byte)order.Target, (ZXColonyLedger.Resource)order.Slot, 0, 0);
			return;
		}
		if (order.Action == Kind.Trade)
		{
			ZXColonyLedger.Apply(sender, (byte)order.Target, (ZXColonyLedger.Resource)order.Slot, order.Value);
			return;
		}
		using var scope = ZXColonies.Use(sender);
		if (order.Action == Kind.Mayor)
		{
			ApplyMayor(sender, order.Slot, order.Value != 0);
			return;
		}
		var level = ZXSystem_GameLevel.GetInstance();
		if (order.Action == Kind.RepairAll) { level.RepairAll(); return; }
		var actors = order.Actors.Select(DXGame.Current.GetEntityByID).OfType<ZXEntity>()
			.Where(e => e.Team == ZXTeamType.Player && e.Colony == sender && e.GetCommandable() != null && !e.Disposed && !e.Replaced).ToList();
		if (actors.Count == 0) return;
		if (order.Action == Kind.Cancel)
		{
			var commands = actors[0].GetCommandable();
			if (order.Value == 0) commands.DoAction418();
			else if (commands.OrdersQueued?.Count >= order.Value) commands.DoAction108(order.Value - 1);
			return;
		}
		if (!ValidPoint(order.Point)) return;
		var entity = DXGame.Current.GetEntityByID(order.Target) as ZXEntity;
		if (order.Target != 0 && (entity == null || entity.Disposed ||
			(entity.Team == ZXTeamType.Player && entity.Colony != sender))) return;
		var target = new ZXCommandTarget(order.Point) { EntityRef3 = entity, Size3 = order.Size, Point8 = order.Origin };
		shift = order.Shift;
		try
		{
			if (order.Action == Kind.Context)
			{
				level.ContextOrder(actors.Select(e => e.GetSelectable()).Where(s => s != null).ToList(), entity, order.Point);
				return;
			}
			ZXCommand command = actors.SelectMany(e => e.GetCommandable().AvailableCommands)
				.FirstOrDefault(c => c.ID == order.Value && Slot(c) == order.Slot);
			if (command == null || (command.TargetType == ZXTypeOfCommandTarget.Entity && entity == null)) return;
			actors.RemoveAll(e => !e.GetCommandable().AvailableCommands.Contains(command) ||
				(!command.AvailableOnSelfAsTarget && e == entity) || !command.GetFlag91(e));
			if (actors.Count == 0) return;
			if (command.TargetType == ZXTypeOfCommandTarget.DistributedPosition ||
				(command.TargetType == ZXTypeOfCommandTarget.EntityOrPosition && entity == null))
			{
				var moving = actors.Where(e => e.GetMovable() != null && command.CanExecute(e)).Cast<DXEntity>().ToList();
				if (moving.Count == 0) return;
				level.DoAction581(moving, command, order.Point);
				foreach (var actor in actors)
					if (actor.GetMovable() != null && actor.GetCommandable().GetCurrentCommand() == command)
						command.DoAction568(actor, actor.GetCommandable().Target);
				return;
			}
			foreach (var actor in actors)
			{
				if (!command.CanExecute(actor)) continue;
				if (command.TargetType == ZXTypeOfCommandTarget.CellArea && !ValidPlacement(command, target)) continue;
				command.DoAction568(actor, target);
				if (command.ResetMemModesAfterSelectingTarget) actor.GetBehaviour()?.DoAction436(valueArg: true);
			}
		}
		finally { shift = false; }
	}

	internal static bool ValidPlacement(ZXCommand command, ZXCommandTarget target)
	{
		var template = (command as EntityCommand)?.Entity;
		if (template == null || !ZXColonies.Alive(ZXColonies.Current)) return false;
		var area = target.GetRect();
		var size = template.CellSize;
		if ((area.Size != size && (area.Width != size.Height || area.Height != size.Width)) ||
			target.GetRect7() != (RectangleF)area || area.Left < 0 || area.Top < 0 ||
			area.Right > DXLevel.Current.NCells || area.Bottom > DXLevel.Current.NCells) return false;

		// The engine's adjacency, path, resource and enemy checks read the probe's
		// CellArea, not just their x/y arguments. Bind the sealed footprint including
		// rotation, never the position of the cursor on either player's screen.
		var previousPosition = template.Position;
		var previousSize = template.Size;
		try
		{
			template.CellArea = area;
			if (!template.GetFlag43((int)target.Point11.X, (int)target.Point11.Y)) return false;
			for (int x = area.Left; x < area.Right; x++)
				for (int y = area.Top; y < area.Bottom; y++)
					if (!template.GetFlag3(x, y)) return false;
			foreach (var existing in DXWorldGrid.EntitiesAtCellArea(area, 2048u))
				if (existing is ZXEntity other && (other.Replaced || !other.GetParams().CanBeDestroyed ||
					(other.Team == ZXTeamType.Player && !ZXColonies.Owns(other)))) return false;
			return true;
		}
		finally
		{
			template.Size = previousSize;
			template.Position = previousPosition;
		}
	}

	private static CoopCheckpoint CaptureCheckpoint() => CaptureState(session.Turn == 0, Diagnostics);

	private static CoopCheckpoint CaptureState(bool opening, ZXCoopDiagnostics trace = null)
	{
		trace?.Begin(WorldTurn, ZXLevelState.GetInstance());
		var proof = new CoopCheckpoint
		{
			[Part.Tick] = (uint)DXGame.Current.IAIterationInt,
			[Part.PhysicsStep] = DXPhysicWorld.Iteration,
			[Part.SpawnId] = DXSimulationRandom.LastId,
			[Part.WorldRandom] = DXRandom.Global.StateFingerprint(),
			[Part.BehaviourRandom] = DXBehaviour<BData>.GlobalRandom.StateFingerprint()
		};
		if (opening)
		{
			foreach (var command in ZXGame.GetInstance().List3)
			{
				proof.Mix(Part.Commands, (uint)command.ID);
				proof.Mix(Part.Commands, Slot(command));
			}
		}
		void Resource(int value) => proof.Mix(Part.Economy, (uint)value);
		workshop?.Checkpoint(Resource);
		for (byte seat = 0; seat < PlayerCount; seat++)
		{
			using var scope = ZXColonies.Use(seat);
			var colony = ZXLevelState.GetInstance();
			Resource(colony.Gold); Resource(colony.Wood); Resource(colony.Stone); Resource(colony.Iron); Resource(colony.Oil);
			Resource(colony.GetValue284()); Resource(colony.FoodReserved); Resource(colony.EnergyReserved);
			Resource(colony.GetValue1616());
			ref var account = ref colony.Ledger(seat);
			Resource(account.Army); Resource(account.ArmyValue); Resource(account.StructureValue);
			Resource(account.Kills); Resource(account.BuildingsLost); Resource(account.UnitsLost); Resource(account.Penalty);
			Resource(colony.WorkersReserved); Resource(ZXColonies.Alive(seat) ? 1 : 0);
			int rescue = ZXColonySurvival.RescueState(seat);
			if (rescue != 0) Resource(rescue);
			Resource(colony.GetValue45()); Resource(colony.GetValue1407()); Resource(colony.GetValue211());
			var offer = elections[seat];
			if (offer.First != null)
			{
				Resource(DXHelper_HashCode.From(offer.First.ID));
				Resource(DXHelper_HashCode.From(offer.Second.ID));
			}
			if (colony.MayorStates.Count != 0)
			{
				Resource(colony.MayorStates.Count);
				foreach (var mayor in colony.MayorStates)
				{
					Resource(DXHelper_HashCode.From(mayor.ID));
					Resource(mayor.Day);
				}
			}
			if (colony.MayorStates.Count != 0 || workshop != null)
			{
				Resource(colony.BonusEntityTemplates.Count);
				foreach (var reward in colony.BonusEntityTemplates)
				{
					proof.Mix(Part.Economy, reward.Key);
					Resource(reward.Value);
				}
			}
			Resource(colony.OnlyOneExecutedCommandsFinished.Count);
			foreach (var tech in colony.OnlyOneExecutedCommandsFinished)
			{
				Resource(tech.Key);
				Resource(tech.Value);
			}
		}
		Resource(ZXLevelState.GetInstance().NZombiesDead);
		foreach (var item in DXGame.Current.Entities)
		{
			if (!(item is CommandableEntity actor)) continue;
			proof[Part.Actors]++;
			proof.Mix(Part.Roster, actor.ID);
			proof.Mix(Part.Roster, actor.Template.ID);
			proof.Mix(Part.Roster, (uint)actor.Team);
			proof.Mix(Part.Roster, actor.Colony);
			if (actor is Structure)
			{
				proof.Mix(Part.Roster, (uint)actor.CellSize.Width);
				proof.Mix(Part.Roster, (uint)actor.CellSize.Height);
			}
			Part positions = actor.Team == ZXTeamType.Zombie ? Part.InfectedPositions : Part.OtherPositions;
			var position = actor.Position;
			proof.Mix(positions, (uint)position.X.GetHashCode());
			proof.Mix(positions, (uint)position.Y.GetHashCode());
			var life = actor.GetLife();
			proof.Mix(Part.Health, (uint)(life?.Life ?? 0));
			if (life?.LastAttackerColony is byte killer) proof.Mix(Part.Health, (uint)killer + 1);
			var command = actor.GetCommandable();
			int order = command?.IDCommand ?? 0;
			proof.Mix(Part.Commands, (uint)order);
			trace?.Add(actor, position, life, command, order, proof);
		}
		trace?.Seal(proof);
		return proof;
	}
}
