using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Reflection;
using DXVision;
using TABMP.Game;

namespace TABMP.MP;

public static class OrderMarkers
{
	private struct Mark
	{
		public int Player;

		public PointF Scene;

		public PointF World;

		public SizeF Size;

		public bool Building;
	}

	private static readonly List<Mark> _queue = new List<Mark>();

	private static readonly object _lock = new object();

	public static int Shown;

	private static MethodInfo _marker;

	private static readonly List<(DXObject o, double until)> _live = new List<(DXObject, double)>();

	private static readonly Stopwatch _clock = Stopwatch.StartNew();

	private static bool On
	{
		get
		{
			if (Session.Instance != null && Session.Instance.Coop)
			{
				return Session.Instance.Cfg.OrderMarkers;
			}
			return false;
		}
	}

	private static bool Moves
	{
		get
		{
			if (On)
			{
				return Session.Instance.Cfg.ShowMoveMarkers;
			}
			return false;
		}
	}

	private static bool Builds
	{
		get
		{
			if (On)
			{
				return Session.Instance.Cfg.ShowBuildMarkers;
			}
			return false;
		}
	}

	public static void OnRightClick(int player, HudSnapshot s, DXGame game)
	{
		if (Moves)
		{
			DXEntity dXEntity = ((s.MouseEntity != 0L) ? game.GetEntityByID(s.MouseEntity) : null);
			PointF world = ((dXEntity != null && !dXEntity.Disposed) ? dXEntity.Position : s.MousePoint);
			Add(player, world, SizeF.Empty, building: false);
		}
	}

	public static void OnCommand(int player, object cmd, HudSnapshot s, DXGame game)
	{
		if (!On)
		{
			return;
		}
		try
		{
			if (Hud.IsPlacement(cmd))
			{
				if (Builds)
				{
					Add(player, s.Target.Pos, s.Target.Size, building: true);
				}
			}
			else if (Moves && !((cmd.GetType().GetProperty("TargetType")?.GetValue(cmd)?.ToString() ?? "None") == "None"))
			{
				DXEntity dXEntity = ((s.Target.Entity != 0L) ? game.GetEntityByID(s.Target.Entity) : null);
				Add(player, (dXEntity != null && !dXEntity.Disposed) ? dXEntity.Position : s.Target.Pos, SizeF.Empty, building: false);
			}
		}
		catch (Exception ex)
		{
			Log.Debug("Order marker: " + ex.Message);
		}
	}

	private static void Add(int player, PointF world, SizeF size, bool building)
	{
		if (world.IsEmpty)
		{
			return;
		}
		lock (_lock)
		{
			_queue.Add(new Mark
			{
				Player = player,
				Scene = DXWorldGrid.ScenePointFromWorldPoint(world),
				World = world,
				Size = size,
				Building = building
			});
		}
	}

	public static void Frame()
	{
		Expire();
		Mark[] array;
		lock (_lock)
		{
			if (_queue.Count == 0)
			{
				return;
			}
			array = _queue.ToArray();
			_queue.Clear();
		}
		DXScene current = DXScene.Current;
		if (current == null)
		{
			return;
		}
		Mark[] array2 = array;
		for (int i = 0; i < array2.Length; i++)
		{
			Mark m = array2[i];
			try
			{
				if (m.Building)
				{
					DrawBuilding(current, m);
				}
				else
				{
					DrawOrder(current, m);
				}
				Shown++;
			}
			catch (Exception ex)
			{
				Log.Debug("Order marker draw: " + ex.Message);
			}
		}
	}

	private static DXObject Ring(Color c)
	{
		DXObject dXObject = new DXObject();
		DXProject.Current.ImageGalleryFromID(9638607684254058046uL).SetImageFor(dXObject);
		dXObject.BlendMode = DXObject.TBlendMode.Add;
		dXObject.ColorHue = c;
		dXObject.Saturation = 1f;
		dXObject.InheritImageAttributes = false;
		dXObject.Z = 2147483546;
		dXObject.Animation.FollowGameSpeed = false;
		return dXObject;
	}

	private static void DrawOrder(DXScene scene, Mark m)
	{
		DXIsometricGridObject current = DXIsometricGridObject.Current;
		if (current != null)
		{
			_marker = _marker ?? G.M("Class42::smethod_5");
			if (_marker.Invoke(null, null) is DXObject_ProjectClip dXObject_ProjectClip)
			{
				dXObject_ProjectClip.Center = m.World;
				dXObject_ProjectClip.ColorHue = Pings.ColorOf(m.Player);
				current.IsometricMiddle.AddObject(dXObject_ProjectClip);
				dXObject_ProjectClip.StartScript(0, loop: false, 2f, removeWhenFinish: true);
			}
		}
	}

	private static void DrawBuilding(DXScene scene, Mark m)
	{
		DXIsometricGridObject current = DXIsometricGridObject.Current;
		if (current == null)
		{
			return;
		}
		_marker = _marker ?? G.M("Class42::smethod_5");
		if (_marker.Invoke(null, null) is DXObject_ProjectClip dXObject_ProjectClip)
		{
			float num = Math.Max(1f, Math.Max(m.Size.Width, m.Size.Height));
			dXObject_ProjectClip.Center = m.World;
			dXObject_ProjectClip.ColorHue = Pings.ColorOf(m.Player);
			dXObject_ProjectClip.ScalingXY = num / 1.2f * 1.2f;
			current.IsometricMiddle.AddObject(dXObject_ProjectClip);
			dXObject_ProjectClip.StartScript(0, loop: true, 1.5f);
			lock (_live)
			{
				_live.Add((dXObject_ProjectClip, _clock.Elapsed.TotalMilliseconds + 2200.0));
			}
			Log.Debug("Order marker: building placed by " + Pings.NameOf(m.Player));
		}
	}

	public static DXObject_ProjectClip NewMarker()
	{
		_marker = _marker ?? G.M("Class42::smethod_5");
		return _marker.Invoke(null, null) as DXObject_ProjectClip;
	}

	public static void RemoveAfter(DXObject o, double ms)
	{
		lock (_live)
		{
			_live.Add((o, _clock.Elapsed.TotalMilliseconds + ms));
		}
	}

	private static void Expire()
	{
		double totalMilliseconds = _clock.Elapsed.TotalMilliseconds;
		lock (_live)
		{
			for (int num = _live.Count - 1; num >= 0; num--)
			{
				if (totalMilliseconds >= _live[num].until)
				{
					try
					{
						_live[num].o.RemoveFromParent();
					}
					catch
					{
					}
					_live.RemoveAt(num);
				}
			}
		}
	}
}
