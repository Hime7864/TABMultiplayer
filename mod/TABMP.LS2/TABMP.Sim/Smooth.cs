using System;
using System.Collections.Generic;
using System.Drawing;
using DXVision;
using HarmonyLib;
using TABMP.Game;
using TABMP.MP;

namespace TABMP.Sim;

public static class Smooth
{
	private static volatile bool _open;

	private static double _savedTime;

	private static double _savedLast;

	private static double _savedBody;

	private static double _savedFactor;

	private static DXEntity[] _ents = new DXEntity[0];

	private static PointF[] _pos = new PointF[0];

	private static Point[] _cell = new Point[0];

	private static int _n;

	private static double _lastOffset;

	public static long Frames;

	public static long GridMovesSkipped;

	private static readonly AccessTools.FieldRef<DXEntity, PointF> _position = AccessTools.FieldRefAccess<DXEntity, PointF>("_Position");

	private static readonly AccessTools.FieldRef<DXEntity, Point> _cellRef = AccessTools.FieldRefAccess<DXEntity, Point>("_Cell");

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

	public static void Patch(Harmony h)
	{
		h.Patch(AccessTools.Method(typeof(DXWorldGrid), "UpdateVisibleCells"), new HarmonyMethod(typeof(Smooth), "Begin_Prefix"));
	}

	public static void Begin_Prefix()
	{
		try
		{
			if (_open || !On || !Session.LockstepRunning)
			{
				return;
			}
			Session instance = Session.Instance;
			if (instance == null || instance.Unpaced || Driver.InTick)
			{
				return;
			}
			DXGame current = DXGame.Current;
			if (current == null || !(DXScene.Current?.RootObject is DXIsometricGridObject))
			{
				return;
			}
			double num = (_lastOffset = ((!current.Paused) ? Math.Max(0.0, Math.Min(33.333333333333336, (Driver.WallMs - Driver.VisualWallMs) * Math.Max(0.0, current.GameSpeed))) : _lastOffset));
			if (num < 0.25)
			{
				return;
			}
			List<DXEntity> list = Engine.Entities(current);
			int count = list.Count;
			if (_ents.Length < count)
			{
				_ents = new DXEntity[count + 4096];
				_pos = new PointF[_ents.Length];
				_cell = new Point[_ents.Length];
			}
			int num2 = 0;
			for (int i = 0; i < count; i++)
			{
				DXEntity dXEntity = list[i];
				if (dXEntity != null && !dXEntity.Disposed && dXEntity.PhysicalType == DXBodyType.Dynamic)
				{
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
					num2++;
				}
			}
			_n = num2;
			GridMovesSkipped = _templates.Count;
			_savedTime = current.GameTime;
			_savedLast = DXPhysicWorld.TimeLastBodyPosition;
			_savedBody = DXPhysicWorld.TimeBodyPosition;
			_savedFactor = DXPhysicWorld.FactorTimeForInterpolation;
			_open = true;
			current.GameTime = _savedTime + num;
			if (EvenPhysics && _savedBody != _savedLast)
			{
				DXPhysicWorld.TimeLastBodyPosition = (DXPhysicWorld.TimeBodyPosition = DXPhysicWorld.LastGameTimeUpdatePhysics) - 83.33333333333333;
				DXPhysicWorld.FactorTimeForInterpolation = 0.012;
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

	public static void End()
	{
		if (!_open)
		{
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
