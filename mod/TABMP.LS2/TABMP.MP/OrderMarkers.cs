using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Reflection;
using DXVision;
using TABMP.Game;

namespace TABMP.MP;

/// <summary>
/// Co-op order markers: when another player's order runs (a move, an attack or a building placement), a marker in
/// that player's colour is shown where it was aimed, so players can see what their partner is doing.
/// <para>Markers are queued by <see cref="Replay"/> while a tick runs and drawn at the next frame, outside the
/// simulation. The marker is the game's own order marker (Class42::smethod_5), recoloured.</para>
/// </summary>
public static class OrderMarkers
{
	/// <summary>A queued marker: who, where (world and scene point), the building size, and whether it's a building.</summary>
	private struct Mark
	{
		public int Player;

		public PointF Scene;

		public PointF World;

		public SizeF Size;

		public bool Building;
	}

	/// <summary>Markers waiting for the next frame; filled during a tick, so guarded by <see cref="_lock"/>.</summary>
	private static readonly List<Mark> _queue = new List<Mark>();

	private static readonly object _lock = new object();

	/// <summary>Markers drawn this session (for the session report).</summary>
	public static int Shown;

	/// <summary>Class42::smethod_5: makes the game's order marker (a DXObject_ProjectClip).</summary>
	private static MethodInfo _marker;

	/// <summary>Looping markers and when to remove them (see <see cref="RemoveAfter"/>).</summary>
	private static readonly List<(DXObject o, double until)> _live = new List<(DXObject, double)>();

	private static readonly Stopwatch _clock = Stopwatch.StartNew();

	/// <summary>Markers are on in a co-op session with the OrderMarkers option.</summary>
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

	/// <summary>Move/attack markers (ShowMoveMarkers).</summary>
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

	/// <summary>Building markers (ShowBuildMarkers).</summary>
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

	/// <summary>A replayed right-click order: marks the clicked entity or ground point.</summary>
	public static void OnRightClick(int player, HudSnapshot s, DXGame game)
	{
		if (Moves)
		{
			DXEntity dXEntity = ((s.MouseEntity != 0L) ? game.GetEntityByID(s.MouseEntity) : null);
			PointF world = ((dXEntity != null && !dXEntity.Disposed) ? dXEntity.Position : s.MousePoint);
			Add(player, world, SizeF.Empty, building: false);
		}
	}

	/// <summary>A replayed command: marks a placement with its size, or a targeted command at its target (commands with no target get none).</summary>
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

	/// <summary>Queues a marker for the next frame.</summary>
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

	/// <summary>Called every frame: removes expired markers and draws the queued ones.</summary>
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

	/// <summary>A coloured ring from the game's image gallery (not used at present).</summary>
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

	/// <summary>A one-shot marker for a move or attack; it removes itself when its animation ends.</summary>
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

	/// <summary>A looping marker scaled to the building's size, removed after 2.2 s.</summary>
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

	/// <summary>A new game order marker (used by <see cref="Pings"/>).</summary>
	public static DXObject_ProjectClip NewMarker()
	{
		_marker = _marker ?? G.M("Class42::smethod_5");
		return _marker.Invoke(null, null) as DXObject_ProjectClip;
	}

	/// <summary>Removes an object from the scene after <paramref name="ms"/> milliseconds (checked each frame).</summary>
	public static void RemoveAfter(DXObject o, double ms)
	{
		lock (_live)
		{
			_live.Add((o, _clock.Elapsed.TotalMilliseconds + ms));
		}
	}

	/// <summary>Removes the markers whose time is up.</summary>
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
