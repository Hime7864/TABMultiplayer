using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Reflection;
using DXVision;
using TABMP.Game;
using TABMP.Sim;

namespace TABMP.MP;

/// <summary>
/// 0.15.1: the test bot (--bot): plays a co-op game by itself, for the multi-player stability test
/// (tools\multi-test.ps1 starts a host and several joining games, all with --bot).
/// <para>Every few seconds (--bot-interval, randomised ±50 %) it does one thing, the way a player would:
/// moves a group of soldiers (a right click), places a building next to the command center, trains or researches
/// something in a building, or moves its own camera. Orders go through the normal lockstep command path
/// (<see cref="Session.QueueCommand"/>), so every PC runs them at the same tick exactly like a player's. It also votes
/// in the mayor window. The bot's own choices use a local random (seeded by --bot-seed or the instance name): they
/// are this player's input, not part of the simulation.</para>
/// <para>With --bot-minutes M the game closes itself M minutes after its first co-op game began (the host 15 s later,
/// so the joining games end first and the host's log has the whole session). Each order is logged as "Bot: ...";
/// the run's summary comes from the logs (see the script).</para>
/// </summary>
public static class Bot
{
	private static Random _r;

	private static readonly Stopwatch _clock = new Stopwatch();

	private static double _next;

	private static bool _exiting;

	private static int _orders;

	private static readonly Dictionary<string, int> _counts = new Dictionary<string, int>();

	private static Type _army, _building, _commandCenter, _zombie;

	private static MethodInfo _commandable, _canExecute;

	private static PropertyInfo _available;

	/// <summary>Called every frame of a co-op game (Session's frame); does nothing unless --bot is on.</summary>
	public static void Frame(Session s)
	{
		if (s == null || !s.Cfg.Bot || s.Replaying || !s.Coop)
		{
			return;
		}
		try
		{
			if (_r == null)
			{
				Init(s);
			}
			if (!Session.LockstepRunning)
			{
				return;
			}
			if (!_clock.IsRunning)
			{
				_clock.Start();
				_next = 3000.0;
				Log.Info($"Bot: started (one action every ~{s.Cfg.BotInterval:0.#} s" + ((s.Cfg.BotMinutes > 0.0) ? $", closing after {s.Cfg.BotMinutes:0.#} min" : "") + ")");
			}
			double now = _clock.Elapsed.TotalMilliseconds;
			if (s.Cfg.BotMinutes > 0.0 && !_exiting)
			{
				double end = s.Cfg.BotMinutes * 60000.0 + (s.HostMode ? 15000.0 : 0.0);
				if (now >= end)
				{
					Finish(s);
					return;
				}
			}
			Mayors.BotVote(_r);
			if (now < _next || DXGame.Current == null || DXGame.Current.Paused)
			{
				return;
			}
			_next = now + s.Cfg.BotInterval * 1000.0 * (0.5 + _r.NextDouble());
			Act(s);
		}
		catch (Exception e)
		{
			Log.Warn("Bot: " + e.Message);
			_next = _clock.Elapsed.TotalMilliseconds + 5000.0;
		}
	}

	private static void Init(Session s)
	{
		int seed = s.Cfg.BotSeed;
		if (seed == 0)
		{
			seed = (s.Cfg.Instance ?? "").Aggregate(17, (int h, char c) => h * 31 + c) ^ Environment.TickCount;
		}
		_r = new Random(seed);
		_army = G.T("ZX.Entities.HumanArmyUnit");
		_building = G.T("ZX.Entities.Building");
		_commandCenter = G.T("ZX.Entities.CommandCenter");
		_zombie = G.T("ZX.Entities.Zombie");
		_commandable = G.M("ZX.Entities.ZXEntity::method_2");
		_available = _commandable.ReturnType.GetProperty("AvailableCommands", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
		_canExecute = G.M("ZX.Commands.ZXCommand::vmethod_17");
		Log.Info("Bot: on (seed " + seed + ")");
	}

	/// <summary>One action: move soldiers 35 %, build 30 %, train / research 15 %, camera 20 %.</summary>
	private static void Act(Session s)
	{
		List<DXEntity> all = Engine.Entities(DXGame.Current).Where((DXEntity e) => e != null && !e.Disposed).ToList();
		int roll = _r.Next(100);
		bool done = (roll < 35) ? Move(s, all) : ((roll < 65) ? Build(s, all) : ((roll < 80) ? Train(s, all) : Camera(all)));
		if (!done)
		{
			// Nothing to do for that action (no soldiers yet, nothing affordable...): move the camera instead.
			Camera(all);
		}
	}

	private static void Count(string what)
	{
		_orders++;
		_counts[what] = _counts.TryGetValue(what, out var n) ? (n + 1) : 1;
	}

	/// <summary>Right-clicks a random spot within 12 cells of a group of up to 8 soldiers.</summary>
	private static bool Move(Session s, List<DXEntity> all)
	{
		List<DXEntity> army = all.Where((DXEntity e) => _army.IsInstanceOfType(e)).ToList();
		if (army.Count == 0)
		{
			return false;
		}
		DXEntity lead = army[_r.Next(army.Count)];
		List<DXEntity> group = army.OrderBy((DXEntity e) => Dist(e.Position, lead.Position)).Take(1 + _r.Next(8)).ToList();
		Point cell = RandomCellNear(lead.Position, 12);
		if (cell.X < 0)
		{
			return false;
		}
		HudSnapshot snap = new HudSnapshot
		{
			Selection = group.Select((DXEntity e) => e.ID).ToArray(),
			MousePoint = DXWorldGrid.PointFromCell_Center(cell),
			MouseCell = cell
		};
		s.QueueCommand(CmdKind.HudRightClick, snap.Serialize());
		Count("move");
		Log.Info($"Bot: move {group.Count} soldier(s) to {cell.X},{cell.Y}");
		return true;
	}

	/// <summary>Places an affordable building 4 to 14 cells from the command center.</summary>
	private static bool Build(Session s, List<DXEntity> all)
	{
		DXEntity cc = all.FirstOrDefault((DXEntity e) => _commandCenter.IsInstanceOfType(e));
		if (cc == null)
		{
			return false;
		}
		List<object> builds = Commands(cc).Where((object c) => Hud.IsPlacement(c) && CanExecute(c, cc)).ToList();
		if (builds.Count == 0)
		{
			return false;
		}
		object cmd = builds[_r.Next(builds.Count)];
		Point cell = RandomCellNear(cc.Position, 14, 4);
		if (cell.X < 0)
		{
			return false;
		}
		PointF pos = DXWorldGrid.PointFromCell_Center(cell);
		HudSnapshot snap = new HudSnapshot
		{
			Selection = new ulong[1] { cc.ID },
			MousePoint = pos,
			MouseCell = cell,
			CommandId = Hud.CommandId(cmd),
			Target = new Hud.Target
			{
				Pos = pos,
				Size = new SizeF(1f, 1f)
			}
		};
		s.QueueCommand(CmdKind.HudExecute, snap.Serialize());
		Count("build");
		Log.Info($"Bot: build {Name(cmd)} at {cell.X},{cell.Y}");
		return true;
	}

	/// <summary>Runs a random slotted command (train a unit, research) that a building can run now.</summary>
	private static bool Train(Session s, List<DXEntity> all)
	{
		List<DXEntity> buildings = all.Where((DXEntity e) => _building.IsInstanceOfType(e)).ToList();
		for (int tries = 0; tries < 6 && buildings.Count > 0; tries++)
		{
			DXEntity b = buildings[_r.Next(buildings.Count)];
			List<object> cmds = Commands(b).Where((object c) => Hud.SlotOf(c) >= 0 && !Hud.IsPlacement(c) && CanExecute(c, b)).ToList();
			if (cmds.Count == 0)
			{
				continue;
			}
			object cmd = cmds[_r.Next(cmds.Count)];
			HudSnapshot snap = new HudSnapshot
			{
				Selection = new ulong[1] { b.ID },
				MousePoint = b.Position,
				MouseCell = DXWorldGrid.CellFromPoint(b.Position),
				CommandId = Hud.CommandId(cmd),
				Target = new Hud.Target
				{
					Pos = b.Position
				}
			};
			s.QueueCommand(CmdKind.HudExecute, snap.Serialize());
			Count("train");
			Log.Info($"Bot: {Name(cmd)} in {G.ReadableTypeName(b.GetType()) ?? b.GetType().Name}");
			return true;
		}
		return false;
	}

	/// <summary>Moves this PC's camera to a random unit or building (zombies included): local only.</summary>
	private static bool Camera(List<DXEntity> all)
	{
		DXScene scene = DXScene.Current;
		List<DXEntity> list = all.Where((DXEntity e) => Hud.ZXEntityType.IsInstanceOfType(e)).ToList();
		if (scene == null || list.Count == 0)
		{
			return false;
		}
		DXEntity e2 = list[_r.Next(list.Count)];
		RectangleF area = scene.CameraArea;
		scene.CameraArea = new RectangleF(e2.Position.X - area.Width / 2f, e2.Position.Y - area.Height / 2f, area.Width, area.Height);
		Count("camera");
		return true;
	}

	/// <summary>An entity's available commands (the game's command panel for it).</summary>
	private static List<object> Commands(DXEntity e)
	{
		List<object> list = new List<object>();
		object obj = _commandable.Invoke(e, null);
		if (obj != null && _available.GetValue(obj) is IEnumerable enumerable)
		{
			foreach (object item in enumerable)
			{
				if (item != null)
				{
					list.Add(item);
				}
			}
		}
		return list;
	}

	/// <summary>The game's own "can this run now" (resources, requirements).</summary>
	private static bool CanExecute(object cmd, DXEntity owner)
	{
		try
		{
			return (bool)_canExecute.Invoke(cmd, new object[1] { owner });
		}
		catch
		{
			return false;
		}
	}

	private static string Name(object cmd)
	{
		int slot = Hud.SlotOf(cmd);
		return cmd.GetType().Name + ((slot >= 0) ? (" slot " + slot) : "");
	}

	private static double Dist(PointF a, PointF b)
	{
		double dx = a.X - b.X;
		double dy = a.Y - b.Y;
		return Math.Sqrt(dx * dx + dy * dy);
	}

	/// <summary>A random map cell between <paramref name="min"/> and <paramref name="radius"/> cells from a point, or (-1,-1).</summary>
	private static Point RandomCellNear(PointF p, int radius, int min = 0)
	{
		Point c = DXWorldGrid.CellFromPoint(p);
		for (int i = 0; i < 20; i++)
		{
			int dx = _r.Next(-radius, radius + 1);
			int dy = _r.Next(-radius, radius + 1);
			if (Math.Max(Math.Abs(dx), Math.Abs(dy)) < min)
			{
				continue;
			}
			Point q = new Point(c.X + dx, c.Y + dy);
			if (DXWorldGrid.ExistCell(q))
			{
				return q;
			}
		}
		return new Point(-1, -1);
	}

	/// <summary>Logs what the bot did and closes the game (--bot-minutes).</summary>
	private static void Finish(Session s)
	{
		_exiting = true;
		Log.Info($"Bot: done after {_clock.Elapsed.TotalMinutes:0.0} min: {_orders} actions (" + string.Join(", ", _counts.OrderBy((KeyValuePair<string, int> k) => k.Key).Select((KeyValuePair<string, int> k) => k.Key + " " + k.Value)) + ") - closing the game");
		Environment.Exit(0);
	}
}
