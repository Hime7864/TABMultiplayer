using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using DXVision;
using TABMP.MP;

namespace TABMP;

/// <summary>The momentary player list. Only visible while the local player holds the roster key.</summary>
public static class Overlay
{
	private static DXObject _board;
	private static long _refresh;
	private static Size _screen;
	private static int _count;
	private static string _status;
	private static readonly Row[] Rows = new Row[Config.MaxPlayers];

	private readonly struct Row
	{
		internal readonly int Player;
		internal readonly Color Tint;
		internal readonly string Name, Role, Link;

		internal Row(Session session, int p)
		{
			Player = p;
			Tint = Pings.ColorOf(p);
			Name = Pings.NameOf(p);
			Role = p == 0 ? "HOST" : "ALLY";
			Link = p == session.Me ? "You" : session.Link(p);
		}
	}

	public static void Update(DXGame g)
	{
		var s = Session.Instance;
		if (g.Scene == null || s == null || !s.Coop || LoadScreen.Active || !Replay.IsRealKeyDown(DXKeys.Oemtilde))
		{
			if (_board?.Visible == true) HudKit.Hide(_board);
			_refresh = 0;
			return;
		}
		long now = Stopwatch.GetTimestamp();
		Size screen = DXScene.ScreenArea.Size;
		bool resized = screen != _screen;
		if (!resized && now < _refresh) return;
		_refresh = now + Stopwatch.Frequency / 4;
		int[] players = s.ListedPlayers;
		string state = s.RosterStatus;
		bool changed = resized || players.Length != _count || _status != state;
		for (int i = 0; i < players.Length; i++)
		{
			var row = new Row(s, players[i]);
			ref Row last = ref Rows[i];
			changed |= row.Player != last.Player || row.Name != last.Name || row.Link != last.Link || row.Tint != last.Tint;
			last = row;
		}
		if (changed || _board == null)
		{
			var image = DXImageBitmap.From(Paint(screen, players.Length, state), "TABMPRoster");
			if (_board == null)
			{
				_board = HudKit.NewImage("_TABMPRoster", image, additive: false);
				_board.ImageFilter = DXObject.TImageFilter.Point;
			}
			else
			{
				DXImage old = _board.Image;
				_board.Image = image;
				HudKit.Dispose(old);
			}
			_screen = screen;
			_count = players.Length;
			_status = state;
		}
		var size = _board.Image.Size;
		HudKit.Place(g.Scene, _board, (screen.Width - size.Width) * .5f,
			Math.Min(screen.Height * .16f, (screen.Height - size.Height) * .5f), size.Width, size.Height, int.MaxValue);
	}

	private static Bitmap Paint(Size screen, int count, string state)
	{
		const int width = 508, rowHeight = 32;
		int height = 66 + count * rowHeight;
		float k = Math.Min(Math.Min(screen.Width * .91f / width, screen.Height * .75f / height), Math.Max(.8f, screen.Height / 1080f));
		var board = HudBrass.Plate((int)Math.Ceiling(width * k), (int)Math.Ceiling(height * k), k);
		using var g = Graphics.FromImage(board);
		g.ScaleTransform(k, k);
		g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
		g.SmoothingMode = SmoothingMode.AntiAlias;
		using var header = new Font("Georgia", 16, FontStyle.Bold, GraphicsUnit.Pixel);
		using var text = new Font("Segoe UI", 14, FontStyle.Bold, GraphicsUnit.Pixel);
		using var small = new Font("Segoe UI", 12, FontStyle.Bold, GraphicsUnit.Pixel);
		using var gold = new SolidBrush(Color.FromArgb(218, 186, 115));
		using var ivory = new SolidBrush(Color.FromArgb(239, 230, 201));
		using var good = new SolidBrush(Color.FromArgb(201, 239, 138));
		using var bad = new SolidBrush(Color.FromArgb(250, 147, 109));
		using var rule = new Pen(Color.FromArgb(110, 151, 112, 64));
		using var fit = new StringFormat { FormatFlags = StringFormatFlags.NoWrap, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter };
		g.DrawString("Colony roster   /   " + count, header, gold, new RectangleF(22, 9, 280, 34), fit);
		fit.Alignment = StringAlignment.Far;
		g.DrawString(state, small, state == "IN SYNC" ? good : state == "OUT OF SYNC" ? bad : gold, new RectangleF(310, 9, 175, 34), fit);
		for (int i = 0; i < count; i++)
		{
			int y = 46 + i * rowHeight;
			var row = Rows[i];
			g.DrawLine(rule, 20, y, width - 20, y);
			using var flag = new SolidBrush(row.Tint);
			g.FillPolygon(flag, new[] { new Point(29, y + 9), new Point(36, y + 16), new Point(29, y + 23), new Point(22, y + 16) });
			fit.Alignment = StringAlignment.Near;
			g.DrawString(row.Name, text, ivory, new RectangleF(44, y, 229, rowHeight), fit);
			g.DrawString(row.Role, small, gold, new RectangleF(280, y, 50, rowHeight), fit);
			fit.Alignment = StringAlignment.Far;
			bool issue = row.Link == "NOT CONNECTED" || row.Link.EndsWith("DESYNC", StringComparison.Ordinal);
			g.DrawString(row.Link, text, issue ? bad : good, new RectangleF(329, y, 156, rowHeight), fit);
		}
		return board;
	}
}
