using System;
using System.Drawing;
using System.Drawing.Text;
using DXVision;
using TABMP.MP;

namespace TABMP;

/// <summary>
/// The mod's only free text on the game screen: the player list (colours, connection, sync), shown while the ~ key
/// is held in a co-op game. Status, notices and diagnostics go to the log only. Drawn as one of the engine's own text
/// objects in the scene.
/// </summary>
public static class Overlay
{
	private static DXTextObject _list;

	private static string _lastList;

	private static float _scale = 1f;

	private static bool _listShown;

	private static int _frame;

	/// <summary>Makes the list's text object: pixel-sized, black border, always on top, not clickable.</summary>
	private static void Create()
	{
		// sizes are for 1080p and scaled up for larger screens
		_scale = Math.Max(1f, (float)DXScene.ScreenArea.Height / 1080f);
		DXTextObject t = new DXTextObject();
		try
		{
			t.TextRenderer.Font = new Font("Arial", 13f * _scale, FontStyle.Bold, GraphicsUnit.Pixel);
		}
		catch
		{
			t.TextRenderer.Font = DXTextRenderer.DefaultFont;
		}
		t.TextRenderer.BorderWidth = 2f * _scale;
		t.TextRenderer.ColorBorder = Color.Black;
		t.TextRenderer.ColorText = Color.FromArgb(235, 238, 245);
		t.TextRenderer.TextAlign = ContentAlignment.TopLeft;
		t.TextRenderer.Renderer = TextRenderingHint.AntiAliasGridFit;
		t.ImageFilter = DXObject.TImageFilter.Point;
		t.State.AreaStyle = DXObjectState.TAreaStyle.AreaInPixels;
		t.PixelVisibilityMode = DXObject.TPixelVisibilityMode.Invisible;
		t.Width = 520f * _scale;
		t.Opacity = 0.95f;
		t.Z = int.MaxValue;
		_list = t;
	}

	/// <summary>Called every frame (see the frame patch): the player list while ~ is held (the real keyboard).</summary>
	public static void Update(DXGame g)
	{
		if (g?.Scene == null)
		{
			return;
		}
		bool held = false;
		try
		{
			held = Replay.IsRealKeyDown(DXKeys.Oemtilde);
		}
		catch
		{
		}
		if (held == _listShown && ++_frame % 9 != 0)
		{
			return;
		}
		_listShown = held;
		try
		{
			if (_list == null)
			{
				Create();
			}
			Session s = Session.Instance;
			string text = (held && s != null && s.Coop) ? s.PlayerListText() : "";
			if (text != _lastList)
			{
				_lastList = text;
				_list.Text = (text.Length == 0) ? " " : text;
				_list.Image = null;
				_list.Create(520f * _scale);
			}
			_list.X = ((float)DXScene.ScreenArea.Width - 520f * _scale) / 2f;
			_list.Y = 150f * _scale;
			_list.Visible = text.Length != 0;
			if (_list.Scene != g.Scene)
			{
				_list.RemoveFromParent();
				g.Scene.AddObjectSafe(_list);
			}
		}
		catch (Exception ex)
		{
			if (_frame % 600 == 0)
			{
				Log.Warn("Overlay: " + ex.Message);
			}
		}
	}
}
