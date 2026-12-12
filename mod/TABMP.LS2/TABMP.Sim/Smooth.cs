using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using DXVision;
using HarmonyLib;
using TABMP.Game;
using TABMP.MP;

namespace TABMP.Sim;

/// <summary>
/// Smooth drawing between ticks. The simulation runs at 30 ticks per second, but frames come faster: without this,
/// units would move in 30-a-second steps. Just before the engine draws a frame (its visible-cells update), the game
/// time is moved forward by the wall time since the last tick (at most one tick) and every moving unit's drawn position
/// comes from its physics body's interpolation; after the frame, <see cref="End"/> puts every position, cell and time
/// back exactly. Only the drawing sees the in-between state - never the simulation. The same save and restore lends
/// <see cref="Predict"/> the angle it sets for a predicted unit; its position offset is added only to the renderer's
/// pixel corners, so it never goes through the entity's position or its scene object's state.
/// </summary>
public static class Smooth
{
	private static volatile bool _open;

	/// <summary>The game and physics times before the frame, restored after it.</summary>
	private static double _savedTime;

	private static double _savedLast;

	private static double _savedBody;

	private static double _savedFactor;

	/// <summary>The moving units and their real positions and cells, restored after the frame.</summary>
	private static DXEntity[] _ents = new DXEntity[0];

	/// <summary>The Dynamic entities, found again when the entity count changes or every 15 frames.</summary>
	private static DXEntity[] _dyn = new DXEntity[8192];

	private static int _dynCount;

	private static int _scannedCount = -1;

	private static int _scanAge;

	/// <summary>Entities scanned on the last frame (0 when the cached Dynamic list was used).</summary>
	public static int Scanned;

	/// <summary>The last frame's Smooth begin/end times.</summary>
	public static double BeginMs;

	public static double EndMs;

	private static PointF[] _pos = new PointF[0];

	private static Point[] _cell = new Point[0];

	/// <summary>The moving units' angles, restored after the frame (a predicted unit is turned toward its target for it).</summary>
	private static float[] _angle = new float[0];

	private static int _n;

	private static double _lastOffset;

	public static long Frames;

	/// <summary>0.17.8: frames measured / drawn ahead of the newest physics position / held on the older one.</summary>
	public static long FramesMeasured;

	public static long FramesAhead;

	public static long FramesHeld;

	/// <summary>The stats+ summary since the last call ("" when nothing was drawn).</summary>
	public static string StatsText()
	{
		long m = FramesMeasured - _mLast;
		long a = FramesAhead - _aLast;
		long h = FramesHeld - _hLast;
		_mLast = FramesMeasured;
		_aLast = FramesAhead;
		_hLast = FramesHeld;
		if (m <= 0)
		{
			return "";
		}
		return $"; drawing (delay {Delay:0} ms): {100.0 * (double)a / (double)m:F1}% of {m} frames ahead of the newest physics position, {100.0 * (double)h / (double)m:F1}% held";
	}

	private static long _mLast;

	private static long _aLast;

	private static long _hLast;

	/// <summary>
	/// 0.17.4: how far past the last tick a frame may be drawn: a tick and a half (was one tick). The frame drawn while an
	/// async physics step delays the next tick is up to 50 ms past the last tick; capping it at 33 ms stopped the units
	/// for a frame.
	/// </summary>
	private const double MaxOffset = 50.0;

	public static long GridMovesSkipped;

	private static readonly AccessTools.FieldRef<DXEntity, PointF> _position = AccessTools.FieldRefAccess<DXEntity, PointF>("_Position");

	private static readonly AccessTools.FieldRef<DXEntity, Point> _cellRef = AccessTools.FieldRefAccess<DXEntity, Point>("_Cell");

	/// <summary>Templates whose CacheWorldPosition was turned off for the frame (so an in-between position isn't written into the world grid).</summary>
	private static readonly List<DXEntityTemplate> _templates = new List<DXEntityTemplate>();

	public static long Skipped;

	public static bool On
	{
		get
		{
			if (Config.Current != null)
			{
				return Config.Current.Smooth;
			}
			return false;
		}
	}

	/// <summary>Interpolate as if physics steps were evenly spaced (in the lockstep they fall alternately 2 and 3 ticks apart).</summary>
	public static bool EvenPhysics
	{
		get
		{
			if (Config.Current != null)
			{
				return Config.Current.EvenPhysics;
			}
			return true;
		}
	}

	/// <summary>0.17.6: the drawing delay chosen with Ctrl+Shift+M (NaN: none chosen).</summary>
	private static double _delayOverride = double.NaN;

	private static bool _delayKey;

	private static readonly double[] DelaySteps = new double[5] { 0.0, 8.0, 16.0, 25.0, 33.0 };

	/// <summary>
	/// 0.17.5/0.17.6: how far (ms) behind the newest physics position units are drawn. More delay: no overshoot when a fast
	/// unit turns (the drawing never runs past the newest known position), but the drawn position lags the unit's facing,
	/// which turns at once (a glide). Automatic (0.17.8): 33 ms with async physics (the user found it the smoothest), 0 without. Ctrl+Shift+M cycles 0/8/16/25/33.
	/// </summary>
	public static double Delay
	{
		get
		{
			if (!double.IsNaN(_delayOverride))
			{
				return _delayOverride;
			}
			Config current = Config.Current;
			if (current != null && current.SmoothDelay >= 0.0)
			{
				return current.SmoothDelay;
			}
			if (current == null || !current.AsyncPhysics || current.SerializeTicks)
			{
				return 0.0;
			}
			return 33.0;
		}
	}

	private static void DelayKey()
	{
		bool down = Replay.IsRealKeyDown(DXKeys.ControlKey) && Replay.IsRealKeyDown(DXKeys.ShiftKey) && Replay.IsRealKeyDown(DXKeys.M);
		if (down && !_delayKey && Session.LockstepRunning)
		{
			double cur = Delay;
			int next = 0;
			for (int i = 0; i < DelaySteps.Length; i++)
			{
				if (DelaySteps[i] > cur + 0.5)
				{
					next = i;
					break;
				}
			}
			_delayOverride = DelaySteps[next];
			string text = $"Unit drawing delay: {_delayOverride:0} ms (Ctrl+Shift+M: 0 / 8 / 16 / 25 / 33)";
			Log.Info(text);
			Session.Instance?.ShowNotice(text, 3000);
		}
		_delayKey = down;
	}

	public static void Patch(Harmony h)
	{
		h.Patch(AccessTools.Method(typeof(DXWorldGrid), "UpdateVisibleCells"), new HarmonyMethod(typeof(Smooth), "Begin_Prefix"));
		Predict.Patch(h);
	}

	/// <summary>Before the frame is drawn: saves the state and moves the drawing time forward (see the class summary).</summary>
	public static void Begin_Prefix()
	{
		long start = Stopwatch.GetTimestamp();
		try
		{
			BeginBody();
		}
		finally
		{
			BeginMs = (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency;
		}
	}

	private static void BeginBody()
	{
		Scanned = 0;
		try
		{
			DelayKey();
			if (_open)
			{
				return;
			}
			// a new frame starts with no draw offsets; OpenFrame takes this frame's
			Predict.ClearRender();
			if (!On || !Session.LockstepRunning)
			{
				// no frame is drawn with the positions saved: a prediction must not be applied
				Predict.Stop();
				return;
			}
			Session instance = Session.Instance;
			if (instance == null || instance.Unpaced || Driver.InTick)
			{
				Predict.Suspend();
				return;
			}
			DXGame current = DXGame.Current;
			if (current == null || !(DXScene.Current?.RootObject is DXIsometricGridObject))
			{
				Predict.Suspend();
				return;
			}
			// a click's move is drawn at once; it needs the positions saved even when the drawing is not moving forward
			bool predicting = Predict.OnFrameStart(current.Paused);
			double num = (_lastOffset = ((!current.Paused) ? Math.Max(0.0, Math.Min(MaxOffset, (Driver.WallMs - Driver.VisualWallMs) * Math.Max(0.0, current.GameSpeed))) : _lastOffset));
			if (num < 0.25 && !predicting)
			{
				return;
			}
			List<DXEntity> list = Engine.Entities(current);
			int count = list.Count;
			if (_scanAge++ >= 15 || count != _scannedCount)
			{
				// the dynamic entities, found again: entities are added and removed as units are built, die and are pooled
				_scanAge = 0;
				_scannedCount = count;
				Scanned = count;
				_dynCount = 0;
				for (int i = 0; i < count; i++)
				{
					DXEntity e = list[i];
					if (e != null && !e.Disposed && e.PhysicalType == DXBodyType.Dynamic)
					{
						if (_dynCount == _dyn.Length)
						{
							Array.Resize(ref _dyn, _dyn.Length * 2);
						}
						_dyn[_dynCount++] = e;
					}
				}
				if (_dyn.Length < _dynCount + 512)
				{
					Array.Resize(ref _dyn, _dynCount + 4096);
				}
				if (_ents.Length < _dynCount)
				{
					_ents = new DXEntity[_dynCount + 4096];
					_pos = new PointF[_ents.Length];
					_cell = new Point[_ents.Length];
					_angle = new float[_ents.Length];
				}
			}
			int num2 = 0;
			for (int i = 0; i < _dynCount; i++)
			{
				DXEntity dXEntity = _dyn[i];
				if (dXEntity == null || dXEntity.Disposed || dXEntity.PhysicalType != DXBodyType.Dynamic)
				{
					continue;
				}
				DXEntityTemplate template = dXEntity.Template;
				if (template == null)
				{
					Skipped++;
					_n = num2;
					RestoreTemplates();
					Clear();
					return;
				}
				if (template.CacheWorldPosition)
				{
					template.CacheWorldPosition = false;
					_templates.Add(template);
				}
				_ents[num2] = dXEntity;
				_pos[num2] = _position(dXEntity);
				_cell[num2] = _cellRef(dXEntity);
				_angle[num2] = dXEntity.Angle;
				num2++;
			}
			_n = num2;
			GridMovesSkipped = _templates.Count;
			_savedTime = current.GameTime;
			_savedLast = DXPhysicWorld.TimeLastBodyPosition;
			_savedBody = DXPhysicWorld.TimeBodyPosition;
			_savedFactor = DXPhysicWorld.FactorTimeForInterpolation;
			_open = true;
			if (predicting)
			{
				Predict.OpenFrame();
			}
			current.GameTime = _savedTime + num;
			if (EvenPhysics && _savedBody != _savedLast)
			{
				// 0.17.3: with async physics the step's time (LastGameTimeUpdatePhysics) moves on a frame before its
				// positions are in (PhysicsStep.Pending until the tick's task runs Post): interpolate from the last step
				// whose positions are in, or units are drawn a step back for that frame (the 0.17.0-0.17.2 jitter).
				double posted = DXPhysicWorld.LastGameTimeUpdatePhysics - (PhysicsStep.Pending ? 83.33333333333333 : 0.0);
				// 0.17.5: drawn a little behind (one tick with async physics, half a tick without) so the drawing only
				// interpolates between the last two physics positions and never extrapolates past the newest one. A step's
				// positions arrive up to 33 ms after its time; before, t reached ~1.4 and a unit turning sharply was drawn
				// overshooting along its old direction, then pulled back.
				double delay = Delay;
				DXPhysicWorld.TimeLastBodyPosition = (DXPhysicWorld.TimeBodyPosition = posted + delay) - 83.33333333333333;
				// 0.17.8: how the drawn time sits between the last two physics positions (t > 1: extrapolating ahead of the
				// newest; t < 0: held on the older one), for the stats+ line.
				double t = (current.GameTime - DXPhysicWorld.TimeBodyPosition) / 83.33333333333333 + 1.0;
				FramesMeasured++;
				if (t > 1.02)
				{
					FramesAhead++;
				}
				else if (t < -0.02)
				{
					FramesHeld++;
				}
				DXPhysicWorld.FactorTimeForInterpolation = 0.012;
			}
			if (predicting)
			{
				// after the save above, so End puts the simulation's angle back before any tick
				Predict.ApplyFacing();
			}
			Frames++;
		}
		catch (Exception e)
		{
			Log.Error("Smooth: begin", e);
			if (_open)
			{
				End();
				return;
			}
			RestoreTemplates();
			Clear();
		}
	}

	/// <summary>After the frame (and before any tick runs): restores positions, cells, angles, templates and times.</summary>
	public static void End()
	{
		long start = Stopwatch.GetTimestamp();
		try
		{
			EndBody();
		}
		finally
		{
			EndMs = (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency;
		}
	}

	private static void EndBody()
	{
		if (!_open)
		{
			Predict.CloseFrame();
			return;
		}
		try
		{
			DXGame current = DXGame.Current;
			for (int i = 0; i < _n; i++)
			{
				DXEntity instance = _ents[i];
				_position(instance) = _pos[i];
				_cellRef(instance) = _cell[i];
				instance.Angle = _angle[i];
				_ents[i] = null;
			}
			_n = 0;
			if (current != null)
			{
				current.GameTime = _savedTime;
			}
			DXPhysicWorld.TimeLastBodyPosition = _savedLast;
			DXPhysicWorld.TimeBodyPosition = _savedBody;
			DXPhysicWorld.FactorTimeForInterpolation = _savedFactor;
		}
		catch (Exception e)
		{
			Log.Error("Smooth: end", e);
		}
		finally
		{
			RestoreTemplates();
			Predict.CloseFrame();
			_open = false;
		}
	}

	private static void RestoreTemplates()
	{
		for (int i = 0; i < _templates.Count; i++)
		{
			_templates[i].CacheWorldPosition = true;
		}
		_templates.Clear();
	}

	private static void Clear()
	{
		for (int i = 0; i < _n; i++)
		{
			_ents[i] = null;
		}
		_n = 0;
	}
}
