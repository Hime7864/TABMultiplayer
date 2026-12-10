using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Reflection;
using DXVision;
using HarmonyLib;
using TABMP.Game;

namespace TABMP.MP;

/// <summary>
/// Co-op player cursors and colours, presentation only (never part of the simulation):
/// <list type="bullet">
/// <item>Each PC sends where its mouse points on the map (a scene point, or "hidden" when the mouse is off the map or
/// the game window is in the background) over the co-op channel, outside the lockstep: when it moves, at most ~13
/// times a second, and once a second while it stays put. The other players see the game's own arrow cursor in that
/// player's colour (<see cref="Pings.ColorOf"/>, <see cref="HudArt.PlayerCursor"/>) with their name, smoothed between
/// updates, and a dot on the minimap. A cursor not refreshed for 3 s is hidden. Shown with the ShowCursors option.</item>
/// <item>Multi-colony: each command center is labelled with its player's name in their colour (on the map, and on the
/// minimap as the game's colony medallion in their colour, <see cref="HudArt.ColonyMarker"/>), hovering another
/// player's unit or building shows whose it is, and every player's buildings are drawn on the minimap in their
/// owner's colour (<see cref="MiniMapEntities_Prefix"/>).</item>
/// </list>
/// Everything is drawn as the engine's own screen objects; no game entity, random stream or id is touched.
/// </summary>
public static class Cursors
{
	/// <summary>Another player's cursor: the last received point, the smoothed point drawn, and its screen objects.</summary>
	private sealed class Remote
	{
		public bool On;

		public PointF Target;

		public PointF Pos;

		public double At;

		/// <summary>The smoothed point is valid (false: the next shown frame snaps to <see cref="Target"/>).</summary>
		public bool Shown;

		public DXObject Arrow;

		public Label Name;

		public DXObject Dot;
	}

	/// <summary>A one-line text object, re-rendered only when its text, colour or flags change (see <see cref="SetLabel"/>).</summary>
	private sealed class Label
	{
		public DXTextObject T;

		public Color Color;

		public string Name;

		public int Flags;
	}

	/// <summary><see cref="SetLabel"/> flags: "Name's", "- fallen".</summary>
	private const int Possessive = 1;

	private const int Out = 4;

	/// <summary>Send at most this often while the cursor moves, and this often while it doesn't.</summary>
	private const double MoveInterval = 75.0;

	private const double KeepAlive = 1000.0;

	/// <summary>A remote cursor not refreshed for this long is hidden.</summary>
	private const double Timeout = 3000.0;

	/// <summary>Screen objects' depth: just below the game's own cursor (int.MaxValue).</summary>
	private const int TopZ = 2147483637;

	private static readonly Dictionary<int, Remote> _remote = new Dictionary<int, Remote>();

	private static readonly object _lock = new object();

	private static readonly Stopwatch _clock = Stopwatch.StartNew();

	private static bool _sentOn;

	private static PointF _sentPoint;

	private static double _sentAt = -1000000000.0;

	private static double _lastDraw;

	/// <summary>Cursor and minimap images by colour index (made once; the bitmaps are kept alive with them).</summary>
	private static readonly Bitmap[] _arrowBmp = new Bitmap[8];

	private static readonly DXImage[] _arrowImg = new DXImage[8];

	private static readonly Bitmap[] _dotBmp = new Bitmap[8];

	private static readonly DXImage[] _dotImg = new DXImage[8];

	private static readonly PointF[] _arrowTip = new PointF[8];

	/// <summary>Another player's cursor is this many pixels high at 1080p (the game's 64-pixel arrow image, scaled).</summary>
	private const float CursorPx = 40f;

	private static readonly Bitmap[] _markerBmp = new Bitmap[8];

	private static readonly DXImage[] _markerImg = new DXImage[8];

	private static float _scale;

	/// <summary>Multi-colony: each colony's command center label and minimap square, by colony.</summary>
	private static Label[] _ccLabel = new Label[0];

	private static DXObject[] _ccBox = new DXObject[0];

	private static Label _hover;

	private static FieldInfo _miniMapField;

	/// <summary>Owned structures' cell areas and minimap colours (refreshed at most twice a second), for <see cref="MiniMapEntities_Prefix"/>.</summary>
	private static readonly List<(Rectangle area, int argb)> _owned = new List<(Rectangle, int)>();

	private static double _ownedAt = -1000000000.0;

	/// <summary>Class52 (the fog / minimap system): its instance and int_3, the minimap's entity layer (one ARGB per cell).</summary>
	private static FieldInfo _fFog;

	private static FieldInfo _fEntityLayer;

	private static Type _structure;

	/// <summary>The game paints an entity under attack red for a moment: that warning is kept.</summary>
	private static readonly int AttackedArgb = Color.Red.ToArgb();

	private static readonly HashSet<string> _logged = new HashSet<string>();

	private static double Now => _clock.Elapsed.TotalMilliseconds;

	private static int Slot(int player)
	{
		return (player % 8 + 8) % 8;
	}

	/// <summary>Called every frame of a running co-op game (not in replays): sends this PC's cursor and draws the others'.</summary>
	public static void Frame(Session s)
	{
		try
		{
			Capture(s);
		}
		catch (Exception e)
		{
			LogOnce("capture", e);
		}
		DXGame current = DXGame.Current;
		DXScene scene = current?.Scene;
		DXIsometricGridObject current2 = DXIsometricGridObject.Current;
		DXLevel current3 = DXLevel.Current;
		if (scene == null || current2 == null || current3 == null)
		{
			HideAll();
			return;
		}
		if (_scale <= 0f)
		{
			_scale = Math.Max(1f, (float)DXScene.ScreenArea.Height / 1080f);
		}
		DXObject miniMap = MiniMap();
		try
		{
			DrawCursors(s, scene, current2, current3, miniMap);
		}
		catch (Exception e2)
		{
			LogOnce("cursors", e2);
		}
		try
		{
			DrawColonies(s, scene, current2, current3, miniMap);
		}
		catch (Exception e3)
		{
			LogOnce("colonies", e3);
		}
		try
		{
			DrawHover(s, scene);
		}
		catch (Exception e4)
		{
			LogOnce("hover", e4);
		}
	}

	/// <summary>Reads this PC's mouse and sends it when it moved (rate-limited), was hidden, or as a keep-alive.</summary>
	private static void Capture(Session s)
	{
		double now = Now;
		PointF? pointF = MousePoint();
		bool flag = pointF.HasValue;
		PointF pointF2 = pointF ?? PointF.Empty;
		bool flag2;
		if (flag != _sentOn)
		{
			flag2 = now - _sentAt >= MoveInterval;
		}
		else if (!flag)
		{
			flag2 = false;
		}
		else if (Math.Abs(pointF2.X - _sentPoint.X) > 0.02f || Math.Abs(pointF2.Y - _sentPoint.Y) > 0.02f)
		{
			flag2 = now - _sentAt >= MoveInterval;
		}
		else
		{
			flag2 = now - _sentAt >= KeepAlive;
		}
		if (flag2)
		{
			_sentOn = flag;
			_sentPoint = pointF2;
			_sentAt = now;
			s.CoopSendCursor(s.Me, flag, pointF2);
		}
	}

	/// <summary>The scene point under this PC's mouse (on the minimap: the point it shows), or null off the map or with the window in the background.</summary>
	private static PointF? MousePoint()
	{
		DXGame current = DXGame.Current;
		DXIsometricGridObject current2 = DXIsometricGridObject.Current;
		DXLevel current3 = DXLevel.Current;
		DXMouseState current4 = DXMouseState.Current;
		if (current == null || !current.Focused || !current.Visible || current2 == null || current3 == null || current4 == null || Hud.Current() == null)
		{
			return null;
		}
		Point position = current4.Position;
		if (!DXScene.ScreenArea.Contains(position))
		{
			return null;
		}
		if (MiniMap() is DXObject { Visible: not false, Scene: not null } dXObject && dXObject.ContainsPixelInObjectArea(position))
		{
			return DXHelper_Point.ChangeCoordinates(dXObject.PixelPointToObjectPoint(position), dXObject.InnerArea, current3.PlayableArea);
		}
		// The same conversion as the HUD's own mouse point (Class54.pointF_0).
		PointF pointF = DXWorldGrid.ScenePointFromWorldPoint(current2.IsometricBottom.PixelPointToObjectPoint(position));
		if (!current3.PlayableArea.Contains(pointF))
		{
			return null;
		}
		return pointF;
	}

	/// <summary>A cursor from another player (network thread). Implausible points are ignored.</summary>
	public static void OnMessage(int player, bool on, PointF p)
	{
		if (player < 0 || player > 7 || (on && (float.IsNaN(p.X) || float.IsNaN(p.Y) || float.IsInfinity(p.X) || float.IsInfinity(p.Y) || Math.Abs(p.X) > 1000000f || Math.Abs(p.Y) > 1000000f)))
		{
			return;
		}
		lock (_lock)
		{
			if (!_remote.TryGetValue(player, out var value))
			{
				value = (_remote[player] = new Remote());
			}
			if (on && !value.On)
			{
				value.Shown = false;
			}
			value.On = on;
			if (on)
			{
				value.Target = p;
			}
			value.At = Now;
		}
	}

	/// <summary>Draws each remote cursor (never this player's own): smoothed arrow and name on screen, dot on the minimap.</summary>
	private static void DrawCursors(Session s, DXScene scene, DXIsometricGridObject iso, DXLevel level, DXObject miniMap)
	{
		double now = Now;
		float num = (float)Math.Min(0.25, Math.Max(0.0, (now - _lastDraw) / 1000.0));
		_lastDraw = now;
		// Exponential smoothing towards the last received point: ~95% of the way in 170 ms.
		float num2 = 1f - (float)Math.Exp(-18f * num);
		bool flag = s.Cfg.ShowCursors;
		Rectangle screenArea = DXScene.ScreenArea;
		lock (_lock)
		{
			foreach (KeyValuePair<int, Remote> item in _remote)
			{
				Remote value = item.Value;
				if (!flag || item.Key == s.Me || !value.On || now - value.At >= Timeout)
				{
					Hide(value);
					continue;
				}
				if (!value.Shown)
				{
					value.Pos = value.Target;
					value.Shown = true;
				}
				else
				{
					value.Pos = new PointF(value.Pos.X + (value.Target.X - value.Pos.X) * num2, value.Pos.Y + (value.Target.Y - value.Pos.Y) * num2);
				}
				if (value.Arrow == null)
				{
					value.Arrow = MakeImageObject("_TABMPCursor" + item.Key, ArrowImage(item.Key));
					value.Name = MakeLabel(12f, ContentAlignment.TopLeft);
				}
				// the player's colour (the colours are decided at every start)
				SetImage(value.Arrow, ArrowImage(item.Key).Item1);
				PointF pointF = iso.IsometricBottom.ObjectPointToPixelPoint(DXWorldGrid.WorldPointFromScenePoint(value.Pos));
				if (pointF.X >= -40f && pointF.Y >= -40f && pointF.X <= (float)screenArea.Width && pointF.Y <= (float)screenArea.Height)
				{
					// the image's arrow tip on the point; the name under the arrow
					PointF tip = _arrowTip[ColonyMap.ColorOf(item.Key)];
					value.Arrow.X = pointF.X - tip.X;
					value.Arrow.Y = pointF.Y - tip.Y;
					Attach(scene, value.Arrow);
					value.Arrow.Visible = true;
					SetLabel(value.Name, PlayerName(item.Key), Pings.ColorOf(item.Key), 0);
					value.Name.T.X = pointF.X + 6f * _scale;
					value.Name.T.Y = value.Arrow.Y + value.Arrow.Height - 2f * _scale;
					Attach(scene, value.Name.T);
					value.Name.T.Visible = true;
				}
				else
				{
					value.Arrow.Visible = false;
					value.Name.T.Visible = false;
				}
				if (miniMap != null && miniMap.Visible && miniMap.Scene != null)
				{
					if (value.Dot == null)
					{
						value.Dot = new DXObject("_TABMPCursorDot" + item.Key)
						{
							InheritImageAttributes = false,
							PixelVisibilityMode = DXObject.TPixelVisibilityMode.Invisible,
							MouseClickInteractionEnabled = false,
							Z = 17
						};
					}
					SetImage(value.Dot, DotImage(item.Key));
					if (value.Dot.Parent != miniMap)
					{
						value.Dot.RemoveFromParent();
						miniMap.AddObject(value.Dot);
					}
					float num3 = Math.Max(2f, miniMap.InnerArea.Width * 0.028f);
					value.Dot.Size = new SizeF(num3, num3);
					value.Dot.Center = DXHelper_Point.ChangeCoordinates(value.Pos, level.PlayableArea, miniMap.InnerArea);
					value.Dot.Visible = true;
				}
				else if (value.Dot != null)
				{
					value.Dot.Visible = false;
				}
			}
		}
	}

	/// <summary>A player's name ("Player n" if unknown).</summary>
	private static string PlayerName(int player)
	{
		string text = Session.Instance?.PlayerNameOf(player);
		if (!string.IsNullOrEmpty(text))
		{
			return text;
		}
		int num = Slot(player);
		return _fallbackNames[num] ?? (_fallbackNames[num] = "Player " + (num + 1));
	}

	private static readonly string[] _fallbackNames = new string[8];

	/// <summary>Multi-colony: each standing command center gets its team's names in the colony's colour, and the colony
	/// medallion in that colour on the minimap.</summary>
	private static void DrawColonies(Session s, DXScene scene, DXIsometricGridObject iso, DXLevel level, DXObject miniMap)
	{
		int num = ((Ownership.On && Colonies.On) ? Math.Min(8, Colonies.Players) : 0);
		if (_ccLabel.Length < num)
		{
			Array.Resize(ref _ccLabel, num);
			Array.Resize(ref _ccBox, num);
		}
		// the standing command centers from the owner table (the colony state's own field can point at a teammate's)
		Rectangle screenArea = DXScene.ScreenArea;
		for (int i = 0; i < _ccLabel.Length; i++)
		{
			DXEntity dXEntity = ((i < num) ? Colonies.StandingCC(i) : null);
			if (dXEntity == null || dXEntity.Disposed)
			{
				if (_ccLabel[i] != null)
				{
					_ccLabel[i].T.Visible = false;
				}
				if (_ccBox[i] != null)
				{
					_ccBox[i].Visible = false;
				}
				continue;
			}
			int flags = Colonies.IsOut(i) ? Out : 0;
			PointF position = dXEntity.Position;
			if (_ccLabel[i] == null)
			{
				_ccLabel[i] = MakeLabel(13f, ContentAlignment.TopCenter);
			}
			Label label = _ccLabel[i];
			SetLabel(label, ColonyName(i), ColonyColor(i), flags);
			PointF pointF = iso.IsometricBottom.ObjectPointToPixelPoint(position);
			float num2 = pointF.X - label.T.Width / 2f;
			float num3 = pointF.Y + 6f * _scale;
			if (num2 + label.T.Width >= 0f && num3 + label.T.Height >= 0f && num2 <= (float)screenArea.Width && num3 <= (float)screenArea.Height && (miniMap == null || !miniMap.Visible || miniMap.Scene == null || !miniMap.ContainsPixelInObjectArea(pointF)))
			{
				label.T.X = num2;
				label.T.Y = num3;
				Attach(scene, label.T);
				label.T.Visible = true;
			}
			else
			{
				label.T.Visible = false;
			}
			if (miniMap != null && miniMap.Visible && miniMap.Scene != null)
			{
				if (_ccBox[i] == null)
				{
					_ccBox[i] = new DXObject("_TABMPColony" + i)
					{
						InheritImageAttributes = false,
						PixelVisibilityMode = DXObject.TPixelVisibilityMode.Invisible,
						MouseClickInteractionEnabled = false,
						Z = 15
					};
				}
				DXObject dXObject = _ccBox[i];
				// the colony's colour (the teams are decided at every start)
				SetImage(dXObject, MarkerImage(i));
				if (dXObject.Parent != miniMap)
				{
					dXObject.RemoveFromParent();
					miniMap.AddObject(dXObject);
				}
				float num4 = Math.Max(5f, miniMap.InnerArea.Width * 0.045f);
				dXObject.Size = new SizeF(num4, num4);
				dXObject.Center = DXHelper_Point.ChangeCoordinates(DXWorldGrid.ScenePointFromWorldPoint(position), level.PlayableArea, miniMap.InnerArea);
				dXObject.Visible = true;
			}
			else if (_ccBox[i] != null)
			{
				_ccBox[i].Visible = false;
			}
		}
	}

	/// <summary>Multi-colony: the mouse over another colony's unit or building shows its team's names in its colour next to it.</summary>
	private static void DrawHover(Session s, DXScene scene)
	{
		int num = -1;
		if (Ownership.On && Hud.F_MouseEntity != null)
		{
			object obj = Hud.Current();
			DXEntity dXEntity = ((obj != null) ? (Hud.F_MouseEntity.GetValue(obj) as DXEntity) : null);
			if (dXEntity != null && !dXEntity.Disposed)
			{
				num = Ownership.Of(dXEntity);
			}
		}
		if (num < 0 || num == s.MyColony)
		{
			if (_hover != null)
			{
				_hover.T.Visible = false;
			}
			return;
		}
		if (_hover == null)
		{
			_hover = MakeLabel(12f, ContentAlignment.TopLeft);
		}
		SetLabel(_hover, ColonyName(num), ColonyColor(num), Possessive);
		Point position = DXMouseState.Current.Position;
		_hover.T.X = (float)position.X + 16f * _scale;
		_hover.T.Y = (float)position.Y - 4f * _scale - _hover.T.Height;
		Attach(scene, _hover.T);
		_hover.T.Visible = true;
	}

	/// <summary>The HUD's minimap object (Class54.ominiMap_0), or null.</summary>
	private static DXObject MiniMap()
	{
		object obj = Hud.Current();
		if (obj == null)
		{
			return null;
		}
		_miniMapField = _miniMapField ?? G.F("Class54::ominiMap_0");
		return _miniMapField.GetValue(obj) as DXObject;
	}

	/// <summary>Puts a screen object into the current scene (once; again after the scene changed).</summary>
	private static void Attach(DXScene scene, DXObject o)
	{
		if (o.Scene != scene)
		{
			o.RemoveFromParent();
			scene.AddObjectSafe(o);
		}
	}

	/// <summary>Sets an object's image only when it changed (a colour decided at a start).</summary>
	private static void SetImage(DXObject o, DXImage image)
	{
		if (o.Image != image)
		{
			o.Image = image;
		}
	}

	/// <summary>A screen object (pixel area, not clickable) showing an image at its own pixel size.</summary>
	private static DXObject MakeImageObject(string id, (DXImage img, Size size) image)
	{
		DXObject dXObject = new DXObject(id)
		{
			Image = image.img,
			InheritImageAttributes = false,
			PixelVisibilityMode = DXObject.TPixelVisibilityMode.Invisible,
			MouseClickInteractionEnabled = false,
			Z = TopZ
		};
		dXObject.State.AreaStyle = DXObjectState.TAreaStyle.AreaInPixels;
		dXObject.Size = new SizeF(image.size.Width, image.size.Height);
		return dXObject;
	}

	/// <summary>A one-line bold text object in pixels with a black border (like the mod's overlay text).</summary>
	private static Label MakeLabel(float px, ContentAlignment align)
	{
		DXTextObject dXTextObject = new DXTextObject();
		try
		{
			dXTextObject.TextRenderer.Font = new Font("Arial", px * _scale, FontStyle.Bold, GraphicsUnit.Pixel);
		}
		catch
		{
			dXTextObject.TextRenderer.Font = DXTextRenderer.DefaultFont;
		}
		dXTextObject.TextRenderer.BorderWidth = 2f * _scale;
		dXTextObject.TextRenderer.ColorBorder = Color.Black;
		dXTextObject.TextRenderer.TextAlign = align;
		dXTextObject.TextRenderer.Renderer = TextRenderingHint.AntiAliasGridFit;
		dXTextObject.ImageFilter = DXObject.TImageFilter.Point;
		dXTextObject.State.AreaStyle = DXObjectState.TAreaStyle.AreaInPixels;
		dXTextObject.PixelVisibilityMode = DXObject.TPixelVisibilityMode.Invisible;
		dXTextObject.MouseClickInteractionEnabled = false;
		dXTextObject.Z = TopZ;
		return new Label
		{
			T = dXTextObject
		};
	}

	/// <summary>Shows a name (with the flags' additions) in a colour; re-renders only when something changed.</summary>
	private static void SetLabel(Label l, string text, Color color, int flags)
	{
		if (color == l.Color && flags == l.Flags && text == l.Name)
		{
			return;
		}
		l.Color = color;
		l.Name = text;
		l.Flags = flags;
		if ((flags & Possessive) != 0)
		{
			text += "'s";
		}
		if ((flags & Out) != 0)
		{
			text += " - fallen";
		}
		l.T.TextRenderer.ColorText = color;
		l.T.Text = text;
		l.T.Image = null;
		l.T.Create((float)Math.Ceiling(l.T.ComputeWidth()) + 6f * _scale);
	}

	/// <summary>A colony's label: its team's names ("Colony n" when nobody plays it).</summary>
	private static string ColonyName(int colony)
	{
		return ColonyMap.NamesOf(colony) ?? ("Colony " + (colony + 1));
	}

	private static Color ColonyColor(int colony)
	{
		return Pings.Colors[ColonyMap.ColonyColor(colony)];
	}

	/// <summary>The game's own arrow cursor in the player's colour, sized for the screen, and where its tip is in it.</summary>
	private static (DXImage, Size) ArrowImage(int player)
	{
		int num = ColonyMap.ColorOf(player);
		if (_arrowImg[num] == null)
		{
			Bitmap bitmap = HudArt.PlayerCursor(Pings.Colors[num], (int)Math.Round(CursorPx * _scale), out var tip);
			_arrowBmp[num] = bitmap;
			_arrowTip[num] = tip;
			_arrowImg[num] = DXImageBitmap.From(bitmap, "TABMPCursor" + num);
		}
		return (_arrowImg[num], _arrowBmp[num].Size);
	}

	/// <summary>A filled circle in the player's colour with a black outline (the cursor's minimap dot).</summary>
	private static DXImage DotImage(int player)
	{
		int num = ColonyMap.ColorOf(player);
		if (_dotImg[num] == null)
		{
			Bitmap bitmap = new Bitmap(32, 32, PixelFormat.Format32bppArgb);
			using (Graphics graphics = Graphics.FromImage(bitmap))
			{
				graphics.SmoothingMode = SmoothingMode.AntiAlias;
				graphics.Clear(Color.Transparent);
				using (SolidBrush brush = new SolidBrush(MiniMapColor(num)))
				{
					graphics.FillEllipse(brush, 3f, 3f, 26f, 26f);
				}
				using Pen pen = new Pen(Color.Black, 4f);
				graphics.DrawEllipse(pen, 3f, 3f, 26f, 26f);
			}
			_dotBmp[num] = bitmap;
			_dotImg[num] = DXImageBitmap.From(bitmap, "TABMPCursorDot" + num);
		}
		return _dotImg[num];
	}

	/// <summary>The game's minimap colony medallion in the colony's colour (a command center on the minimap).</summary>
	private static DXImage MarkerImage(int colony)
	{
		int num = ColonyMap.ColonyColor(colony);
		if (_markerImg[num] == null)
		{
			_markerBmp[num] = HudArt.ColonyMarker(Pings.Colors[num], 48);
			_markerImg[num] = DXImageBitmap.From(_markerBmp[num], "TABMPColony" + num);
		}
		return _markerImg[num];
	}

	/// <summary>A colour on the minimap: the light blue is too close to the minimap's own colours, so it is darker there (as for pings).</summary>
	private static Color MiniMapColor(int color)
	{
		if (color != 0)
		{
			return Pings.Colors[color];
		}
		return Color.FromArgb(20, 120, 255);
	}

	/// <summary>
	/// Minimap building colours: OMiniMap.method_3 copies Class52's entity layer (int_3, written by every entity's
	/// update and swapped in by the fog system) into the minimap bitmap. Just before that copy, the cells of each
	/// owned structure that the game painted (visible, not flashing red) get the owner's minimap colour. The layer is
	/// only read by the minimap, never by the simulation.
	/// </summary>
	public static void Patch(Harmony h)
	{
		_fFog = G.F("Class52::class52_0");
		_fEntityLayer = G.F("Class52::int_3");
		_structure = G.T("ZX.Entities.Structure");
		h.Patch(G.M("ZX.GUI.OMiniMap::method_3"), new HarmonyMethod(typeof(Cursors), "MiniMapEntities_Prefix"));
		Log.Info("Cursors: multi-colony buildings are drawn in their owner's colour on the minimap");
	}

	private static void MiniMapEntities_Prefix()
	{
		if (!Ownership.On)
		{
			return;
		}
		try
		{
			RecolourOwned();
		}
		catch (Exception e)
		{
			LogOnce("minimap colours", e);
		}
	}

	private static void RecolourOwned()
	{
		object obj = _fFog.GetValue(null);
		int nCells = DXWorldGrid.NCells;
		if (obj == null || !(_fEntityLayer.GetValue(obj) is int[] array) || array.Length < nCells * nCells)
		{
			return;
		}
		double now = Now;
		if (now - _ownedAt >= 500.0)
		{
			_ownedAt = now;
			RefreshOwned();
		}
		// The game paints an area at least this many cells wide (Class52.int_0, by map size).
		int num = ((nCells <= 128) ? 1 : ((nCells <= 256) ? 2 : ((nCells <= 512) ? 3 : 4)));
		for (int i = 0; i < _owned.Count; i++)
		{
			Rectangle area = _owned[i].area;
			int argb = _owned[i].argb;
			int num2 = Math.Min(nCells, area.Left + Math.Max(area.Width, num));
			int num3 = Math.Min(nCells, area.Top + Math.Max(area.Height, num));
			for (int j = Math.Max(0, area.Top); j < num3; j++)
			{
				int num4 = j * nCells;
				for (int k = Math.Max(0, area.Left); k < num2; k++)
				{
					int num5 = array[num4 + k];
					if (num5 != 0 && num5 != AttackedArgb)
					{
						array[num4 + k] = argb;
					}
				}
			}
		}
	}

	/// <summary>Every owned structure's cell area with its colony's minimap colour.</summary>
	private static void RefreshOwned()
	{
		_owned.Clear();
		DXGame current = DXGame.Current;
		if (current == null)
		{
			return;
		}
		foreach (KeyValuePair<ulong, byte> entry in Ownership.Entries)
		{
			DXEntity entityByID = current.GetEntityByID(entry.Key);
			if (entityByID != null && !entityByID.Disposed && _structure.IsInstanceOfType(entityByID))
			{
				_owned.Add((entityByID.CellArea, MiniMapColor(ColonyMap.ColonyColor(entry.Value)).ToArgb()));
			}
		}
	}

	private static void Hide(Remote r)
	{
		if (r.Arrow != null)
		{
			r.Arrow.Visible = false;
		}
		if (r.Name != null)
		{
			r.Name.T.Visible = false;
		}
		if (r.Dot != null)
		{
			r.Dot.Visible = false;
		}
		r.Shown = false;
	}

	private static void HideAll()
	{
		lock (_lock)
		{
			foreach (Remote value in _remote.Values)
			{
				Hide(value);
			}
		}
		for (int i = 0; i < _ccLabel.Length; i++)
		{
			if (_ccLabel[i] != null)
			{
				_ccLabel[i].T.Visible = false;
			}
			if (_ccBox[i] != null)
			{
				_ccBox[i].Visible = false;
			}
		}
		if (_hover != null)
		{
			_hover.T.Visible = false;
		}
	}

	private static void Remove(DXObject o)
	{
		try
		{
			o?.RemoveFromParent();
		}
		catch
		{
		}
	}

	/// <summary>Removes every cursor and label (at a session end or resync); the next session makes new ones.</summary>
	public static void Reset()
	{
		lock (_lock)
		{
			foreach (Remote value in _remote.Values)
			{
				Remove(value.Arrow);
				Remove(value.Name?.T);
				Remove(value.Dot);
			}
			_remote.Clear();
		}
		for (int i = 0; i < _ccLabel.Length; i++)
		{
			Remove(_ccLabel[i]?.T);
			Remove(_ccBox[i]);
		}
		_ccLabel = new Label[0];
		_ccBox = new DXObject[0];
		Remove(_hover?.T);
		_hover = null;
		_sentOn = false;
		_sentPoint = PointF.Empty;
		_sentAt = -1000000000.0;
		_owned.Clear();
		_ownedAt = -1000000000.0;
	}

	private static void LogOnce(string what, Exception e)
	{
		if (_logged.Add(what))
		{
			Log.Warn("Cursors (" + what + "): " + (e.InnerException ?? e).Message);
		}
	}

	/// <summary>Writes a cursor message body (the counterpart of <see cref="Read"/>).</summary>
	public static void Write(BinaryWriter w, int player, bool on, PointF p)
	{
		w.Write((byte)player);
		w.Write(on);
		w.Write(p.X);
		w.Write(p.Y);
	}

	public static void Read(BinaryReader r, out int player, out bool on, out PointF p)
	{
		player = r.ReadByte();
		on = r.ReadBoolean();
		p = new PointF(r.ReadSingle(), r.ReadSingle());
	}
}
