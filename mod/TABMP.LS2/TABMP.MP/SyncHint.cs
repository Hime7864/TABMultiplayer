using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using DXVision;
using TABMP.Sim;

namespace TABMP.MP;

/// <summary>What the in-game sync hint shows (see <see cref="SyncHint"/>).</summary>
internal enum SyncHintKind
{
	None,
	/// <summary>The game is held up waiting for another player's orders.</summary>
	Waiting,
	/// <summary>The players' games no longer match (a repair or resync follows).</summary>
	Desync,
	/// <summary>The game is being sent to every player again.</summary>
	Resync,
	/// <summary>The host left the game: this game is saved, then the launcher opens (see HostLeft.cs).</summary>
	HostLeft
}

public sealed partial class Session
{
	/// <summary>The game was ended for a resync (until the next start runs): what the hint shows while it isn't running.</summary>
	private bool _hintResync;

	/// <summary>When the current wait for another player began (Now, -1 while not waiting).</summary>
	private double _hintWaitSince = -1.0;

	/// <summary>
	/// What the in-game sync hint should show now: a wait for another player's orders (who), the games out of sync,
	/// a resync, or (a client) that the host left the game while it is saved. None outside a co-op game, before the first
	/// start and after the end (the loading screen covers those).
	/// </summary>
	internal SyncHintKind SyncHint(out string who)
	{
		who = null;
		if (!Coop || Replaying || EndGame.Active)
		{
			_hintWaitSince = -1.0;
			return SyncHintKind.None;
		}
		if (_hostLeftAt >= 0.0)
		{
			_hintWaitSince = -1.0;
			return SyncHintKind.HostLeft;
		}
		if (State == SessionState.Running)
		{
			_hintResync = false;
		}
		else
		{
			_hintWaitSince = -1.0;
			return _hintResync ? SyncHintKind.Resync : SyncHintKind.None;
		}
		if (CoopFirstDesync >= 0)
		{
			return SyncHintKind.Desync;
		}
		foreach (PartyPeer item in _pp)
		{
			if (item.FirstDesync >= 0)
			{
				return SyncHintKind.Desync;
			}
		}
		ILockstep lockstep = Lock;
		if (lockstep == null || !Driver.Stalled || !lockstep.WaitingForPartner(lockstep.NextTick))
		{
			_hintWaitSince = -1.0;
			return SyncHintKind.None;
		}
		if (_hintWaitSince < 0.0)
		{
			_hintWaitSince = Now;
		}
		// short waits are normal (the input delay absorbs them): only a wait that lasts is shown
		if (Now - _hintWaitSince < 600.0)
		{
			return SyncHintKind.None;
		}
		who = WaitedFor(lockstep);
		return SyncHintKind.Waiting;
	}

	/// <summary>The name of the player the game is waiting for ("2 players" if several), or null if unknown.</summary>
	private string WaitedFor(ILockstep lockstep)
	{
		try
		{
			if (lockstep is LockstepHub n)
			{
				int[] waiting = n.WaitingFor(lockstep.NextTick);
				if (waiting != null && waiting.Length == 1)
				{
					return PlayerNameOf(waiting[0]);
				}
				return (waiting != null && waiting.Length > 1) ? (waiting.Length + " players") : null;
			}
			return PlayerNameOf((Me == 0) ? 1 : 0);
		}
		catch
		{
			return null;
		}
	}
}

/// <summary>
/// The in-game sync hint: a small plate at the top of the screen, shown only while something is wrong - the game
/// waiting for another player ("Waiting for Bob"), the games out of sync, a resync, or the host having left (the game is
/// saved before the launcher opens) - and gone again as soon as it
/// is over. Just a hint: one short line and an icon, no numbers (the details go to the log). Main thread only.
/// </summary>
internal static class SyncHintView
{
	private const int Z = int.MaxValue - 300;

	private static DXObject _plate;

	private static DXObject _icon;

	private static HudKit.Cell _text;

	private static SyncHintKind _shown;

	private static string _who;

	/// <summary>When nothing was last wrong (a hint stays a moment longer, so a flicker doesn't blink it on and off).</summary>
	private static double _clearSince = -1.0;

	private static float _opacity;

	private static readonly System.Diagnostics.Stopwatch Clock = System.Diagnostics.Stopwatch.StartNew();

	private static double _last;

	public static void Frame(DXGame g)
	{
		Session s = Session.Instance;
		DXScene scene = g?.Scene;
		try
		{
			if (s == null || scene == null || LoadScreen.Active)
			{
				Hide();
				return;
			}
			double now = Clock.Elapsed.TotalMilliseconds;
			float dt = (float)Math.Min(0.1, Math.Max(0.0, (now - _last) / 1000.0));
			_last = now;
			string who;
			SyncHintKind kind = s.SyncHint(out who);
			if (kind != SyncHintKind.None)
			{
				_shown = kind;
				_who = who;
				_clearSince = -1.0;
			}
			else if (_shown != SyncHintKind.None)
			{
				if (_clearSince < 0.0)
				{
					_clearSince = now;
				}
				else if (now - _clearSince > 400.0)
				{
					_shown = SyncHintKind.None;
				}
			}
			// fade in and out
			float target = (_shown != SyncHintKind.None && _clearSince < 0.0) ? 1f : 0f;
			_opacity += Math.Sign(target - _opacity) * Math.Min(Math.Abs(target - _opacity), dt * 5f);
			if (_opacity <= 0.01f || _shown == SyncHintKind.None)
			{
				Hide();
				return;
			}
			Draw(scene, (float)now);
		}
		catch (Exception e)
		{
			Log.Warn("Sync hint: " + e.Message);
			Hide();
		}
	}

	private static void Draw(DXScene scene, float now)
	{
		Rectangle screen = DXScene.ScreenArea;
		if (HudKit.K <= 0f)
		{
			HudKit.SetScale(Math.Max(0.25f, screen.Width / 3840f));
		}
		float k = HudKit.K;
		string text = _shown switch
		{
			SyncHintKind.Waiting => string.IsNullOrEmpty(_who) ? "Waiting for the others" : ("Waiting for " + _who),
			SyncHintKind.Desync => "Out of sync",
			SyncHintKind.HostLeft => "The host left - saving...",
			_ => "Resyncing"
		};
		Color color = _shown switch
		{
			SyncHintKind.Waiting => Color.FromArgb(240, 215, 140),
			SyncHintKind.Desync => Color.FromArgb(240, 140, 105),
			SyncHintKind.HostLeft => Color.FromArgb(150, 200, 240),
			_ => Color.FromArgb(205, 230, 120)
		};
		HudKit.Put(ref _text, HudKit.KName, text, color);
		float h = (float)Math.Round(70f * k);
		float iconSize = (float)Math.Round(h * 0.62f);
		float pad = (float)Math.Round(h * 0.3f);
		float w = (float)Math.Round(pad + iconSize + pad * 0.7f + _text.W + pad);
		float x = (float)Math.Round((screen.Width - w) / 2f);
		float y = (float)Math.Round(Math.Max(8f, screen.Height * 0.06f));
		int pw = Math.Max(8, (int)w);
		int ph = Math.Max(8, (int)h);
		DXImage plate = HudKit.Image($"synchint-plate-{pw}x{ph}", () => Plate(pw, ph));
		int isz = Math.Max(8, (int)iconSize);
		SyncHintKind kind = _shown;
		DXImage icon = HudKit.Image($"synchint-icon-{(int)kind}-{isz}", () => Icon(kind, isz));
		if (_plate == null)
		{
			_plate = HudKit.NewImage("_TABMPSyncHintPlate", plate, additive: false);
			_icon = HudKit.NewImage("_TABMPSyncHintIcon", icon, additive: false);
		}
		_plate.Image = plate;
		_icon.Image = icon;
		HudKit.Place(scene, _plate, x, y, pw, ph, Z);
		_plate.Opacity = _opacity;
		HudKit.Place(scene, _icon, x + pad, y + (h - iconSize) / 2f, isz, isz, Z + 1);
		// the waiting hourglass and the resync arrows turn; the out-of-sync mark and the host-left disk pulse
		if (kind == SyncHintKind.Desync || kind == SyncHintKind.HostLeft)
		{
			_icon.Angle = 0f;
			_icon.Opacity = _opacity * (0.65f + 0.35f * (float)Math.Sin(now / 220.0));
		}
		else
		{
			_icon.Angle = (kind == SyncHintKind.Resync) ? (now * 0.18f % 360f) : ((float)(Math.Floor(now / 900.0) * 180.0) % 360f);
			_icon.Opacity = _opacity;
		}
		HudKit.PlaceText(scene, _text, x + pad + iconSize + pad * 0.7f, y, h, Z + 1);
		_text.T.Opacity = _opacity;
	}

	/// <summary>A dark plate with a thin brass rim and rounded ends.</summary>
	private static Bitmap Plate(int w, int h)
	{
		Bitmap bitmap = new Bitmap(w, h, PixelFormat.Format32bppArgb);
		using Graphics g = Graphics.FromImage(bitmap);
		g.SmoothingMode = SmoothingMode.AntiAlias;
		float r = h / 2f - 1f;
		using GraphicsPath path = new GraphicsPath();
		path.AddArc(1f, 1f, 2f * r, 2f * r, 90f, 180f);
		path.AddArc(w - 1f - 2f * r, 1f, 2f * r, 2f * r, 270f, 180f);
		path.CloseFigure();
		using (LinearGradientBrush fill = new LinearGradientBrush(new PointF(0f, 0f), new PointF(0f, h), Color.FromArgb(225, 34, 38, 24), Color.FromArgb(225, 16, 18, 11)))
		{
			g.FillPath(fill, path);
		}
		using (Pen rim = new Pen(Color.FromArgb(230, 150, 115, 60), Math.Max(1.5f, h / 30f)))
		{
			g.DrawPath(rim, path);
		}
		return bitmap;
	}

	/// <summary>The hint's icon: an hourglass (waiting), a warning mark (out of sync), a disk (the host left: saving),
	/// circling arrows (resync).</summary>
	private static Bitmap Icon(SyncHintKind kind, int s)
	{
		Bitmap bitmap = new Bitmap(s, s, PixelFormat.Format32bppArgb);
		using Graphics g = Graphics.FromImage(bitmap);
		g.SmoothingMode = SmoothingMode.AntiAlias;
		float m = s * 0.1f;
		switch (kind)
		{
		case SyncHintKind.Waiting:
		{
			using Pen pen = new Pen(Color.FromArgb(240, 215, 140), Math.Max(1.5f, s * 0.09f)) { LineJoin = LineJoin.Round };
			using SolidBrush sand = new SolidBrush(Color.FromArgb(225, 190, 110));
			PointF[] glass = new PointF[6]
			{
				new PointF(s * 0.25f, m), new PointF(s * 0.75f, m), new PointF(s * 0.53f, s * 0.5f),
				new PointF(s * 0.75f, s - m), new PointF(s * 0.25f, s - m), new PointF(s * 0.47f, s * 0.5f)
			};
			g.FillPolygon(sand, new PointF[3] { new PointF(s * 0.35f, s - m * 1.6f), new PointF(s * 0.65f, s - m * 1.6f), new PointF(s * 0.5f, s * 0.68f) });
			g.DrawPolygon(pen, glass);
			g.DrawLine(pen, s * 0.18f, m, s * 0.82f, m);
			g.DrawLine(pen, s * 0.18f, s - m, s * 0.82f, s - m);
			break;
		}
		case SyncHintKind.Desync:
		{
			using SolidBrush body = new SolidBrush(Color.FromArgb(240, 140, 105));
			using SolidBrush mark = new SolidBrush(Color.FromArgb(30, 20, 12));
			g.FillPolygon(body, new PointF[3] { new PointF(s * 0.5f, m), new PointF(s - m, s - m * 1.3f), new PointF(m, s - m * 1.3f) });
			g.FillRectangle(mark, s * 0.45f, s * 0.36f, s * 0.1f, s * 0.3f);
			g.FillEllipse(mark, s * 0.44f, s * 0.71f, s * 0.12f, s * 0.12f);
			break;
		}
		case SyncHintKind.HostLeft:
		{
			// a floppy disk: the body, its label and the shutter
			using SolidBrush body = new SolidBrush(Color.FromArgb(150, 200, 240));
			using SolidBrush cut = new SolidBrush(Color.FromArgb(30, 34, 24));
			float w = s - 2f * m;
			using (GraphicsPath disk = new GraphicsPath())
			{
				disk.AddPolygon(new PointF[5]
				{
					new PointF(m, m), new PointF(m + w * 0.8f, m), new PointF(s - m, m + w * 0.2f), new PointF(s - m, s - m), new PointF(m, s - m)
				});
				g.FillPath(body, disk);
			}
			g.FillRectangle(cut, m + w * 0.22f, m, w * 0.5f, w * 0.3f);
			g.FillRectangle(body, m + w * 0.52f, m + w * 0.04f, w * 0.12f, w * 0.2f);
			g.FillRectangle(cut, m + w * 0.16f, m + w * 0.52f, w * 0.68f, w * 0.4f);
			break;
		}
		default:
		{
			using Pen pen = new Pen(Color.FromArgb(205, 230, 120), Math.Max(1.5f, s * 0.11f)) { StartCap = LineCap.Round, EndCap = LineCap.Round };
			using SolidBrush head = new SolidBrush(Color.FromArgb(205, 230, 120));
			RectangleF ring = new RectangleF(m * 1.8f, m * 1.8f, s - m * 3.6f, s - m * 3.6f);
			g.DrawArc(pen, ring, 200f, 130f);
			g.DrawArc(pen, ring, 20f, 130f);
			float cx = s / 2f;
			float rr = ring.Width / 2f;
			foreach (double a in new double[2] { 330.0, 150.0 })
			{
				double rad = a * Math.PI / 180.0;
				PointF tip = new PointF(cx + (float)(Math.Cos(rad) * rr), cx + (float)(Math.Sin(rad) * rr));
				double t = rad + Math.PI / 2.0;
				float l = s * 0.16f;
				g.FillPolygon(head, new PointF[3]
				{
					new PointF(tip.X + (float)Math.Cos(t) * l, tip.Y + (float)Math.Sin(t) * l),
					new PointF(tip.X + (float)Math.Cos(rad) * l * 0.7f, tip.Y + (float)Math.Sin(rad) * l * 0.7f),
					new PointF(tip.X - (float)Math.Cos(rad) * l * 0.7f, tip.Y - (float)Math.Sin(rad) * l * 0.7f)
				});
			}
			break;
		}
		}
		return bitmap;
	}

	private static void Hide()
	{
		HudKit.Hide(_plate);
		HudKit.Hide(_icon);
		HudKit.Hide(_text);
	}

	/// <summary>Removes the hint's screen objects (session end).</summary>
	public static void Reset()
	{
		HudKit.Remove(_plate);
		HudKit.Remove(_icon);
		HudKit.Remove(ref _text);
		_plate = (_icon = null);
		_shown = SyncHintKind.None;
		_clearSince = -1.0;
		_opacity = 0f;
	}
}
