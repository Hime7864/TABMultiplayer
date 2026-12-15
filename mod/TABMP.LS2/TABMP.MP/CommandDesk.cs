using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq.Expressions;
using System.Reflection;
using System.Reflection.Emit;
using DXVision;
using HarmonyLib;
using TABMP.Game;

namespace TABMP.MP;

/// <summary>Arrange the level's private MapGUI. Keep native commands and localized help, but bind
/// their hit regions and help cards to the controls as drawn, not the original designer layout.</summary>
internal static class CommandDesk
{
	private static DXImage _desk, _hand, _rotor;
	private static Func<int> _minutes;
	private static WeakReference<DXObject> _bar, _army, _nextSwarm, _countdown;
	private static readonly AccessTools.FieldRef<DXObject, List<DXObject>> DrawnChildren =
		AccessTools.FieldRefAccess<DXObject, List<DXObject>>("_VisibleChildren");
	private static readonly AccessTools.FieldRef<DXObject, int> DrawOrder =
		AccessTools.FieldRefAccess<DXObject, int>("_DrawPosition");
	private static readonly Comparison<DXObject> FrontFirst = (a, b) => DrawOrder(b).CompareTo(DrawOrder(a));
	private static Func<DXObject> _tooltip;

	internal static void InstallSolo(Assembly game)
	{
		G.Init(game);
		Install(new Harmony("tabmp.desk"));
	}

	internal static void Install(Harmony harmony)
	{
		_tooltip = Expression.Lambda<Func<DXObject>>(Expression.Field(null, G.F("ZX.GUI.OToolTip::otoolTip_0"))).Compile();
		harmony.Patch(G.M("Class54::method_5"), postfix: new HarmonyMethod(typeof(CommandDesk), nameof(BindMeters)),
			transpiler: new HarmonyMethod(typeof(CommandDesk), nameof(BeforeBinding)));
		harmony.Patch(G.M("ZX.GUI.OToolTip::smethod_2", "ZX.ZXHelp", typeof(DXObject), "ZX.ZXAlignment", typeof(float)),
			postfix: new HarmonyMethod(typeof(CommandDesk), nameof(PlaceHelp)));
		harmony.Patch(G.M("Class54::method_23"), postfix: new HarmonyMethod(typeof(CommandDesk), nameof(PlaceSwarmDate)));
		harmony.Patch(AccessTools.Method(typeof(DXGame), "ProcessMouseDown"),
			prefix: new HarmonyMethod(typeof(CommandDesk), nameof(RefreshPress)));
	}

	// The level replaces the map and buttons and calculates several pixel rectangles while it
	// binds the clip. Moving the finished objects later would leave those hit targets behind.
	private static IEnumerable<CodeInstruction> BeforeBinding(IEnumerable<CodeInstruction> instructions)
	{
		var field = G.F("Class54::dxobject_ProjectClip_0");
		bool found = false;
		foreach (var op in instructions)
		{
			if (op.opcode == OpCodes.Stfld && Equals(op.operand, field))
			{
				found = true;
				yield return new CodeInstruction(OpCodes.Dup).MoveLabelsFrom(op);
				yield return CodeInstruction.Call(typeof(CommandDesk), nameof(Arrange));
			}
			yield return op;
		}
		if (!found) Log.Warn("Command desk: this build does not assign MapGUI during level setup");
	}

	// The engine replaces the text and bar inside each meter during binding. The numeric glyphs
	// extend beyond the 18-unit meter; hovering their overhang should show the same dynamic help.
	private static void BindMeters()
	{
		if (_bar == null || !_bar.TryGetTarget(out var bar) || !(bar.Parent is DXObject_ProjectClip clip)) return;
		foreach (string id in new[] { "@GoldValue", "@WoodValue", "@StoneValue", "@IronValue", "@OilValue" })
		{
			if (clip.GetObjectFromID(id, false) is DXObject_ProjectClip meter && meter.GetObjectFromID("@Text", false) is DXObject text)
				text.Tag = meter.Tag;
		}
		var map = clip.GetObjectFromID("@MiniMap", false);
		if (map != null) map.PixelVisibilityMode = DXObject.TPixelVisibilityMode.ObjectArea;
	}

	private static DXObject ActiveBar(DXScene scene)
	{
		return scene != null && _bar != null && _bar.TryGetTarget(out var bar) && bar.Scene == scene &&
			bar.Visible && bar.Parent?.Visible == true ? bar : null;
	}

	// ProcessMouseDown dispatches from the previous draw's hit list even if the cursor crossed
	// controls since then. Refresh on a moving press into/out of the HUD, not on every mouse move.
	// Leave dispatch to DXVision: z-order, capture, drag, double clicks and modal rules still apply.
	private static void RefreshPress(DXGame __instance, Point __1)
	{
		var scene = __instance.Scene;
		var bar = ActiveBar(scene);
		if (bar == null || DXVision.GUI.DXModalScreen.IsInModal || LoadScreen.Active) return;
		Point last = DXMouseState.Last.Position;
		if (last == __1) return;
		bool previous = DXScene.UsePreviousFrameForComputing;
		DXScene.UsePreviousFrameForComputing = true;
		try
		{
			RectangleF bounds = bar.PixelArea;
			if (!bounds.Contains(last) && !bounds.Contains(__1) && !CoopHud.Contains(last) && !CoopHud.Contains(__1) &&
				!Crosses(_army, last, __1) && !Crosses(_nextSwarm, last, __1) && !Crosses(_countdown, last, __1)) return;
			var hits = scene.LastObjectsAtMousePixel;
			hits.Clear();
			CollectHits(scene.RootObject, __1, hits);
			hits.Sort(FrontFirst);
			scene.CurrentObjectAtMouse = scene.VisibleObjectFromMouse(__1, false);
		}
		finally
		{
			DXScene.UsePreviousFrameForComputing = previous;
		}
	}

	private static bool Crosses(WeakReference<DXObject> control, Point from, Point to)
	{
		if (control == null || !control.TryGetTarget(out var o) || !o.Visible) return false;
		var area = o.PixelArea;
		if (area.Contains(from) || area.Contains(to)) return true;
		// A full army register can grow above the reserved strip.
		if (control != _army || (from.Y >= area.Top && to.Y >= area.Top)) return false;
		var badges = DrawnChildren(o);
		if (badges != null)
			foreach (var badge in badges)
			{
				var cell = badge.PixelArea;
				if (cell.Contains(from) || cell.Contains(to)) return true;
			}
		return false;
	}

	// VisibleObjectsFromPixel scans the full object pool, including stale descendants of hidden
	// controls. Follow just the last draw tree with the same mask and clipping rules as RenderObject.
	private static void CollectHits(DXObject o, PointF pixel, List<DXObject> hits)
	{
		if (o.IsPixelAreaVisible && o.PreComputedVisible && o.BlendMode != DXObject.TBlendMode.GlobalIlumination &&
			o.PixelVisibilityMode != DXObject.TPixelVisibilityMode.Invisible && o.ContainsPixel(pixel, false, false))
			hits.Add(o);
		var visible = DrawnChildren(o);
		if (visible != null)
			foreach (var child in visible) CollectHits(child, pixel, hits);
	}

	private static DXObject Visible(WeakReference<DXObject> reference) =>
		reference != null && reference.TryGetTarget(out var o) && o.Visible ? o : null;

	// On wide screens the game pins the warning to the left of the minimap. That is now
	// the entity sheet. Use the free margin beside the stock meters or hang it above them.
	private static void PlaceSwarmDate()
	{
		var warning = Visible(_nextSwarm);
		if (warning == null) return;
		var bar = ActiveBar(warning.Scene);
		if (bar == null) return;
		float gap = bar.Width / 192f;
		warning.BottomLeft = bar.PixelArea.Left >= warning.PixelArea.Width + 2 * gap
			? new PointF(bar.Left - warning.Width - gap, bar.Bottom - gap)
			: new PointF(bar.Left + gap, bar.Top - gap);
	}

	// MapGUI recomputes eight legacy ZXHelpPlaces every frame. In particular the entity sheet's
	// help is anchored to the *other* side of the command grid, and the stores' help covers its
	// own buttons. Keep the game's measured size and content, not these fixed screen coordinates.
	private static void PlaceHelp(DXObject __1)
	{
		if (__1 == null) return;
		var bar = ActiveBar(__1.Scene);
		if (bar == null) return;
		DXObject owner = __1;
		while (owner != null && owner.Parent != bar.Parent) owner = owner.Parent;
		if (owner == null) return;
		var tip = _tooltip();
		if (tip == null || tip.Scene != bar.Scene) return;
		var desk = bar.PixelArea;
		var source = __1.PixelArea;
		if (source.Bottom < desk.Top && owner.ID != "@AreaArmy" && owner.ID != "@CountDown" && owner.ID != "@NextSwarm") return;
		var screen = DXScene.ScreenArea;
		float gap = Math.Max(3, desk.Width / 240);
		float x = source.X + (source.Width - tip.Width) * .5f;
		float bottom = Math.Min(desk.Top, source.Top) - gap;
		x = Math.Max(gap, Math.Min(x, screen.Width - tip.Width - gap));
		// Keep the wave warning readable when inspecting the service keys and stock meters.
		var warning = Visible(_countdown) ?? Visible(_nextSwarm);
		if (warning != null && warning != owner)
		{
			var alert = warning.PixelArea;
			if (x < alert.Right && x + tip.Width > alert.Left && bottom > alert.Top && bottom - tip.Height < alert.Bottom)
				x = Math.Min(alert.Right + gap, screen.Width - tip.Width - gap);
		}
		tip.Location = new PointF((float)Math.Round(Math.Max(0, x)), (float)Math.Round(Math.Max(0, bottom - tip.Height)));
		// Native help can replace text children with rich text after its constructor has made
		// the original children passive. A card must never become the next mouse target.
		PassThrough(tip);
	}

	private static void PassThrough(DXObject o)
	{
		if (o.PixelVisibilityMode != DXObject.TPixelVisibilityMode.Invisible)
			o.PixelVisibilityMode = DXObject.TPixelVisibilityMode.Invisible;
		if (o.HasChildren)
			foreach (var child in o.Children) PassThrough(child);
	}

	private static Func<int> ReadClock()
	{
		// The level's own minutes include pauses and replay speed. No per-frame reflection.
		var current = G.M("ZX.ZXLevelState::smethod_0");
		var state = Expression.Variable(current.ReturnType);
		var minutes = Expression.Call(state, G.M("ZX.ZXLevelState::get_ColonyMinutes"));
		return Expression.Lambda<Func<int>>(Expression.Block(new[] { state },
			Expression.Assign(state, Expression.Call(current)),
			Expression.Condition(Expression.ReferenceEqual(state, Expression.Constant(null, state.Type)),
				Expression.Constant(0), minutes))).Compile();
	}

	private static void Arrange(DXObject_ProjectClip clip)
	{
		try
		{
			DXObject Find(string name) => clip.GetObjectFromID(name, throwException: false);
			var bar = Find("@GUIBackgroundControls");
			if (bar?.Image == null || bar.Image == _desk || Find("@MiniMap") == null || Find("@CommandsArea") == null) return;
			_minutes ??= ReadClock();
			_desk ??= DXImageBitmap.From(HudBrass.Desk(), "TABMPCommandDesk");
			_hand ??= DXImageBitmap.From(HudAstrarium.Hand(), "TABMPColonyClock");
			_rotor ??= DXImageBitmap.From(HudBrass.Rotor(), "TABMPValveDrive");

			// Art units are relative to the bottom 300 units of a 1920-wide MapGUI, not to
			// the monitor. Move groups as units so their native internal spacing is retained.
			float k = bar.Width / 1920f;
			float baseY = bar.Y - 3.5f * k;
			void At(string id, float x, float y)
			{
				DXObject item = Find(id);
				if (item != null) item.Location = new PointF(bar.X + x * k, baseY + y * k);
			}
			void Shift(float dx, float dy, params string[] ids)
			{
				foreach (var id in ids)
				{
					DXObject item = Find(id);
					if (item != null) item.Location = new PointF(item.X + dx * k, item.Y + dy * k);
				}
			}

			// Left: freight scales and four horizontal service keys. Campaign score plates can
			// replace the stock columns, so they must travel with the rest of the switchboard.
			Shift(-1592, 0, "@ResourcesArea", "@ControlTacticScores", "@ControlSwarmScores",
				"@ColonistsLabel", "@Colonists", "@WorkersLabel", "@Workers", "@EnergyLabel", "@Energy",
				"@FoodLabel", "@Food", "@GoldLabel", "@GoldValue", "@WoodLabel", "@WoodValue",
				"@StoneLabel", "@StoneValue", "@IronLabel", "@IronValue", "@OilLabel", "@OilValue");
			// Only the old resource rectangle hugged the right edge; all nine readouts and
			// the desk itself stay centered on ultrawide monitors.
			if (Find("@ResourcesArea") is DXObject stores) stores.State.Anchors = bar.State.Anchors;
			At("@ButtonCommandCenter", 18, 90);
			At("@ButtonRepairAll", 64, 90);
			At("@ButtonMayors", 110, 90);
			At("@ButtonOptions", 156, 90);

			At("@DayLabel", 336, 154);
			At("@GameTimeDay", 334, 174);
			At("@HourLabel", 333, 219);
			At("@GameTimeHour", 347, 239);
			Shift(97, -6, "@ButtonPlay", "@GearPlay", "@ClipGears", "Square_Black1");
			if (Find("Square_Black1") is DXObject backing) PassThrough(backing);
			if (Find("@ClipGears") is DXObject gears) PassThrough(gears);

			// Left of the selection, not its right. The same command origin drives build,
			// rally and target modes. Leave a vertical register between the two instruments.
			Shift(-690, -5, "@CommandsArea", "@TargetControl");
			Shift(375, 0, "@SelectionGroups");
			Shift(372.5f, 0, "@SelectionArea", "@EntitySheet");
			At("@MiniMap", HudBrass.MapX, HudBrass.MapY);
			Shift(0, -76, "@AreaArmy", "@Message");

			bar.DisposeImageWhenDestroyed = false;
			bar.ImageArea = bar.ImageAreaFactor = null;
			bar.Image = _desk;
			_bar = new WeakReference<DXObject>(bar);
			_army = Find("@AreaArmy") is DXObject army ? new WeakReference<DXObject>(army) : null;
			_nextSwarm = Find("@NextSwarm") is DXObject swarm ? new WeakReference<DXObject>(swarm) : null;
			_countdown = Find("@CountDown") is DXObject warning ? new WeakReference<DXObject>(warning) : null;
			DXObject Mount(string id, DXImage image, float x, float y, float diameter)
			{
				var o = HudKit.NewImage(id, image, additive: false);
				o.State.AreaStyle = DXObjectState.TAreaStyle.AreaInParentCoordinates;
				o.DisposeImageWhenDestroyed = false;
				o.Area = new RectangleF((x - diameter / 2) * k, (y - 3.5f - diameter / 2) * k, diameter * k, diameter * k);
				bar.AddObject(o);
				return o;
			}
			var hand = Mount("_TABMPColonyClock", _hand, 438, 86, 92);
			var pinion = Mount("_TABMPValveDrive", _rotor, 579, 76, 54);
			var idler = Mount("_TABMPValveIdler", _rotor, 618, 61, 35);
			int last = -1;
			bar.Rendered += delegate
			{
				int minute = _minutes() % 1440;
				if (minute == last) return;
				last = minute;
				hand.Angle = minute * .25f;
				pinion.Angle = minute * 3f % 360f;
				idler.Angle = 11f - minute * 4.5f % 360f;
			};
			Log.Info($"Command desk: MapGUI {bar.Width:0.#} x {bar.Height:0.#}, orders {Find("@CommandsArea").Area}, map {Find("@MiniMap").Area}");
		}
		catch (Exception ex)
		{
			Log.Warn("Command desk: could not bind this level's HUD: " + ex);
		}
	}
}
