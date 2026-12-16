using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using DXVision;
using ZX;
using ZX.Components;
using ZX.Editor;
using ZX.Entities;
using ZX.GameSystems;

internal static partial class ZXCoopWorkshop
{
	private const string TrainReason = "Campaign trains require single-player mode.";

	private static bool NeedsTrain(ZXScript script)
	{
		if (script == null || script.IsEmpty) return false;
		foreach (var action in script.AllActions)
			if (action is ZXAction_SendTrain or ZXAction_TrainUnloadColonists) return true;
		return false;
	}

	// Preview and play both reconstruct from the verified archive, never from
	// a cached mutable level or a peer-provided serialized game state.
	internal static DXLevel Load(CoopSetup setup, int players, out ZXRandomLevelParams parameters, out ZXFileInfo info, out string blocked)
	{
		ZXModFileCustomLevel mod;
		using (var file = OpenMap(setup.WorkshopId))
		{
			if (Hash(file) != setup.WorkshopDigest) throw new InvalidDataException(Mismatch);
			// Keep the deny-write handle until the game's archive reader finishes.
			mod = ZXFile<ZXModFile>.GetT(file.Name) as ZXModFileCustomLevel;
			if (mod?.Level?.Extension is not ZXLevelExtension)
				throw new InvalidDataException("Not a survival level. Choose another Workshop map.");
			info = mod.FileInfo;
			info.FileName = file.Name;
			info.SteamID = setup.WorkshopId;
			info.PreviewImage?.Dispose();
			info.PreviewImage = null;
		}

		var level = mod.Level;
		var extension = (ZXLevelExtension)level.Extension;
		// A verified terrain can be previewed even if this party cannot play it.
		// No editor condition, command or action is executed by the preview worker.
		blocked = extension.LevelType != ZXTypeOfLevel.Exterior || level.IsInProject
			? "Only exterior Workshop survival maps are supported." : null;
		var random = new DXRandom(setup.Seed);
		if (NeedsTrain(extension.ScriptOnGameStart) || NeedsTrain(extension.CustomCommandCenterCommand?.Script))
			blocked ??= TrainReason;
		foreach (var wave in extension.LevelEvents)
		{
			if (NeedsTrain(wave.Script) || NeedsTrain(wave.ScriptOnFinished)) blocked ??= TrainReason;
			wave.Random = new DXRandom(random.Next());
		}

		parameters = ZXCoop.MapParameters(setup, players);
		parameters.Name = setup.WorkshopTitle;
		parameters.FactorZombiePopulation = (float)mod.InfectedPopulation / 100f;
		parameters.ScoreFactorFixed = ZXRandomLevelParams.GetValue774((float)mod.Difficulty * parameters.GetMapTheme().ScoreFactor / 100f);
		if (extension.ForceRandomGeneration)
		{
			// Match the stock custom-level loader: keep the author's waves and
			// settings, replacing only the drawer with a generated co-op world.
			level = ZXRandomLevelGenerator.DoAction186(parameters);
			extension.MapDrawer = ((ZXLevelExtension)level.Extension).MapDrawer;
			level.Extension = extension;
		}
		else
		{
			if (level.NCells < 32 || level.NCells > 512 || (level.NCells & (level.NCells - 1)) != 0 ||
				extension.MapDrawer.NCells != level.NCells || !(level.FactorPlayableArea > 0 && level.FactorPlayableArea <= 1))
				throw new InvalidDataException("Unsupported Workshop map dimensions.");
			parameters.NCells = level.NCells;
			level.Random = random;
			extension.MapDrawer.ThemeType = setup.Theme;
			extension.MapDrawer.LayerZombies ??= new DXGridLayerEnum<ZXMapLayerZombies>(level.NCells, ZXMapLayerZombies.None);
			blocked ??= PlaceColonies(level, extension.MapDrawer, players);
		}
		extension.Level = level;
		level.Name = parameters.Name;
		return level;
	}

	internal static void Start(CoopSetup setup, int playerCount)
	{
		var level = Load(setup, playerCount, out var parameters, out var info, out var blocked);
		if (blocked != null) throw new InvalidDataException(blocked);
		ZXGameState.SetInstance(new ZXGameState(parameters.Name) { GameMode = ZXGameModeType.CustomLevel, SurvivalModeParams = parameters });
		ZXLevelState.SetInstance(new ZXLevelState { CustomLevelFileInfo = info });
		ZXLevelState.GetInstance().DoAction187();
		var system = DXSystem.Load<ZXSystem_GameLevel>(enabled: false);
		ZXGame.GetInstance().CurrentGameSystem = system;
		system.DoAction665(level);
	}

	private static string PlaceColonies(DXLevel level, ZXMapDrawer map, int players)
	{
		var centers = new List<CommandCenter>(players);
		level.Entities.RemoveAll(e => e.ID == 0);
		string Inspect(List<DXEntity> entities)
		{
			foreach (var entity in entities)
			{
				if (entity is Locomotive || NeedsTrain(entity.GetComponent<CScriptOnEnter>()?.Configuration.Script) ||
					NeedsTrain(entity.GetComponent<CScriptOnInteract>()?.Configuration.Script) ||
					NeedsTrain(entity.GetComponent<CNeutralJoinable>()?.ScriptOnJoin)) return TrainReason;
				if (entity is not CommandCenter center) continue;
				if (center.Team != ZXTeamType.Player || center.Infected || center.IsBeingBuilt || !level.IsCellInPlayableArea(center.Cell))
					return "This map needs a playable Command Center.";
				if (centers.Count == players) return "This map needs more players for its Command Centers.";
				center.Colony = (byte)centers.Count;
				centers.Add(center);
			}
			return null;
		}
		string blockedReason = Inspect(level.Entities) ?? Inspect(map.ExtraEntities);
		if (blockedReason != null) return blockedReason;
		if (centers.Count == 0) return "This map has no survival Command Center.";

		// Existing player assets stay with the authored settlement they belong
		// to. Do not steal the original army when adding starts for new seats.
		void Assign(List<DXEntity> entities)
		{
			foreach (var entity in entities)
			{
				if (entity is not ZXEntity unit || unit.Team != ZXTeamType.Player || unit is CommandCenter) continue;
				int nearest = int.MaxValue;
				foreach (var center in centers)
				{
					int distance = center.Cell.Distance2To(unit.Cell);
					if (distance >= nearest) continue;
					nearest = distance;
					unit.Colony = center.Colony;
				}
			}
		}
		if (centers.Count > 1) { Assign(level.Entities); Assign(map.ExtraEntities); }
		if (centers.Count == players) return null;

		// The editor normally exports exactly one command center. Flood from
		// its approaches, then choose adjacent, well-separated natural plots.
		// Never flatten terrain, delete authored objects or cross a lake.
		int n = level.NCells;
		const byte blocked = 1, reserved = 2, reachable = 4;
		var cells = new byte[n, n];
		for (int x = 0; x < n; x++)
		for (int y = 0; y < n; y++)
		{
			var ground = map.LayerTerrain[x, y];
			var feature = map.LayerObjects[x, y];
			if (!level.IsCellInPlayableArea(x, y) || ground != ZXMapLayerTerrainType.Earth && ground != ZXMapLayerTerrainType.Grass ||
				feature == ZXMapLayerObjectType.Mountain || feature == ZXMapLayerObjectType.Tree || map.LayerFortress?[x, y] > 0)
				cells[x, y] = blocked;
			else if (feature != ZXMapLayerObjectType.None || map.LayerRoads?[x, y] > 0) cells[x, y] = reserved;
		}
		void Mark(Rectangle area, byte value)
		{
			area.Intersect(new Rectangle(0, 0, n, n));
			for (int x = area.Left; x < area.Right; x++)
			for (int y = area.Top; y < area.Bottom; y++) cells[x, y] |= value;
		}
		void Reserve(List<DXEntity> entities)
		{
			foreach (var entity in entities)
			{
				if (entity is ZXEntity enemy && enemy.Team == ZXTeamType.Zombie) Mark(entity.CellArea.Enlarge(8), reserved);
				// Enter zones and spawn volumes aren't walls. Don't start a colony
				// on one and inadvertently fire a trap before the first order.
				Mark(entity.CellArea, entity is Unit || entity.HasComponent<CUnitGenerator>() || entity.HasComponent<CScriptOnEnter>() ? reserved : blocked);
			}
		}
		Reserve(level.Entities);
		Reserve(map.ExtraEntities);
		var queue = new Queue<Point>();
		void Visit(int x, int y)
		{
			if ((uint)x >= n || (uint)y >= n || (cells[x, y] & (blocked | reachable)) != 0) return;
			cells[x, y] |= reachable;
			queue.Enqueue(new Point(x, y));
		}
		var approach = centers[0].CellArea.Enlarge(1);
		for (int x = approach.Left; x < approach.Right; x++)
		for (int y = approach.Top; y < approach.Bottom; y++) Visit(x, y);
		while (queue.Count != 0)
		{
			var cell = queue.Dequeue();
			Visit(cell.X - 1, cell.Y); Visit(cell.X + 1, cell.Y);
			Visit(cell.X, cell.Y - 1); Visit(cell.X, cell.Y + 1);
		}

		while (centers.Count < players)
		{
			var center = (CommandCenter)ZXProjectEntityTemplates.AssetGroup31.GetClip220().CreateInstance();
			int radius = Math.Max(center.CellSize.Width, center.CellSize.Height) / 2 + 2;
			bool Clear(int x, int y)
			{
				for (int i = x - radius; i <= x + radius; i++)
				for (int j = y - radius; j <= y + radius; j++)
					if (cells[i, j] != reachable) return false;
				return true;
			}
			int best = int.MaxValue;
			Point chosen = default;
			for (int x = radius; x < n - radius; x++)
			for (int y = radius; y < n - radius; y++)
			{
				if (cells[x, y] != reachable) continue;
				var point = new Point(x, y);
				int closest = int.MaxValue;
				foreach (var ally in centers) closest = Math.Min(closest, point.Distance2To(ally.Cell));
				if (closest < 14 * 14) continue;
				int score = point.Distance2To(centers[0].Cell) + Math.Max(0, 24 * 24 - closest) * 3;
				if (score >= best || !Clear(x, y)) continue;
				best = score;
				chosen = point;
			}
			if (best == int.MaxValue) return $"No connected clearing for colony {centers.Count + 1}. Try fewer players or another map.";
			center.Colony = (byte)centers.Count;
			center.Cell = chosen;
			centers.Add(center);
			map.ExtraEntities.Add(center);
			Mark(center.CellArea, blocked);
			// Suppress only painted ambient spawns around the added settlement.
			for (int x = Math.Max(0, chosen.X - 12); x <= Math.Min(n - 1, chosen.X + 12); x++)
			for (int y = Math.Max(0, chosen.Y - 12); y <= Math.Min(n - 1, chosen.Y + 12); y++)
				if (chosen.Distance2To(new Point(x, y)) <= 144) map.LayerZombies[x, y] = ZXMapLayerZombies.None;
			for (int i = 0; i < 5; i++)
			{
				var template = i < 4 ? ZXProjectEntityTemplates.AssetGroup13.GetEntityTemplate565()
					: ZXProjectEntityTemplates.AssetGroup13.GetEntityTemplate407();
				var unit = (ZXEntity)template.CreateInstance();
				unit.Colony = center.Colony;
				unit.Cell = new Point(chosen.X + i - 2, center.CellArea.Bottom);
				map.ExtraEntities.Add(unit);
			}
		}
		return null;
	}
}
