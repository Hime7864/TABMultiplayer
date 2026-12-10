using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Text;
using System.Text;
using DXVision;
using TABMP.MP;
using TABMP.Sim;

namespace TABMP;

/// <summary>
/// The mod's text on the game screen. For the players, at the top centre: a one-line status while something holds the
/// game up (<see cref="Session.PlayerStatus"/>: waiting for a player, reconnecting, resyncing) and under it up to
/// <see cref="MaxNotes"/> short notices, newest first, fading out (a repeat replaces the older copy). For bug hunting,
/// only with the launcher's "Show diagnostic info" option or Ctrl+Shift+I: the info lines (top left: role, tick, tick
/// time, link, sync, input delay) and the diagnostic notices (<see cref="Session.DiagNotice"/>). The player list shows
/// while the ~ key is held. Drawn as the engine's own text objects in the scene.
/// </summary>
public static class Overlay
{
	private sealed class Note
	{
		public string Key;

		public string Text;

		public DateTime Until;
	}

	private const int MaxNotes = 3;

	private const int MinNoteMs = 1500;

	private const int MaxNoteMs = 12000;

	private const double FadeMs = 1200.0;

	/// <summary>A status shows once it has held this long, so a short network hiccup doesn't flash "Waiting for ...".</summary>
	private const double StatusDelayMs = 1000.0;

	/// <summary>The notices, oldest first (at most <see cref="MaxNotes"/>); locked, as a notice may come from another thread.</summary>
	private static readonly List<Note> _notes = new List<Note>();

	private static readonly Note[] _shownNotes = new Note[MaxNotes];

	private static DXTextObject _info;

	private static DXTextObject _status;

	private static readonly DXTextObject[] _note = new DXTextObject[MaxNotes];

	private static DXTextObject _list;

	private static string _lastInfo;

	private static string _lastStatus;

	private static readonly string[] _lastNote = new string[MaxNotes];

	private static string _lastList;

	/// <summary>Since when the player status has been non-empty; null while it is empty.</summary>
	private static DateTime? _statusSince;

	private static int _frame;

	private static float _infoW;

	private static float _noticeW;

	private static float _scale = 1f;

	/// <summary>The player's Ctrl+Shift+I choice; null = the launcher's "Show diagnostic info" setting.</summary>
	private static bool? _shown;

	private static bool _keyDown;

	private static bool _listShown;

	/// <summary>True while the diagnostic info (info lines, diagnostic notices) is on the screen.</summary>
	public static bool Shown => _shown ?? Session.Instance?.Cfg?.ShowDiag ?? false;

	/// <summary>
	/// Adds a notice for about <paramref name="ms"/> ms (1.5 to 12 s). A notice with the same <paramref name="key"/>
	/// (default: the text) is replaced, so the steps of one event (e.g. a resync) show as one line.
	/// </summary>
	public static void Notify(string text, int ms, string key)
	{
		if (string.IsNullOrEmpty(text))
		{
			return;
		}
		key = key ?? text;
		DateTime until = DateTime.UtcNow.AddMilliseconds(Math.Max(MinNoteMs, Math.Min(ms, MaxNoteMs)));
		lock (_notes)
		{
			_notes.RemoveAll((Note n) => n.Key == key || n.Text == text);
			_notes.Add(new Note
			{
				Key = key,
				Text = text,
				Until = until
			});
			if (_notes.Count > MaxNotes)
			{
				_notes.RemoveRange(0, _notes.Count - MaxNotes);
			}
		}
	}

	/// <summary>Makes one text object: pixel-sized, black border, always on top, not clickable.</summary>
	private static DXTextObject Make(float px, FontStyle style, Color color, float border, ContentAlignment align, float width, float opacity)
	{
		DXTextObject dXTextObject = new DXTextObject();
		try
		{
			dXTextObject.TextRenderer.Font = new Font("Arial", px, style, GraphicsUnit.Pixel);
		}
		catch
		{
			dXTextObject.TextRenderer.Font = DXTextRenderer.DefaultFont;
		}
		dXTextObject.TextRenderer.BorderWidth = border;
		dXTextObject.TextRenderer.ColorBorder = Color.Black;
		dXTextObject.TextRenderer.ColorText = color;
		dXTextObject.TextRenderer.TextAlign = align;
		dXTextObject.TextRenderer.Renderer = TextRenderingHint.AntiAliasGridFit;
		dXTextObject.ImageFilter = DXObject.TImageFilter.Point;
		dXTextObject.State.AreaStyle = DXObjectState.TAreaStyle.AreaInPixels;
		dXTextObject.PixelVisibilityMode = DXObject.TPixelVisibilityMode.Invisible;
		dXTextObject.Width = width;
		dXTextObject.Opacity = opacity;
		dXTextObject.Z = int.MaxValue;
		return dXTextObject;
	}

	private static void Create()
	{
		// Sizes are for 1080p and scaled up for larger screens.
		_scale = Math.Max(1f, (float)DXScene.ScreenArea.Height / 1080f);
		_infoW = 560f * _scale;
		_noticeW = 640f * _scale;
		_info = Make(11f * _scale, FontStyle.Regular, Color.FromArgb(196, 202, 212), 1.5f * _scale, ContentAlignment.TopLeft, _infoW, 0.75f);
		_status = Make(14f * _scale, FontStyle.Bold, Color.FromArgb(240, 242, 248), 2f * _scale, ContentAlignment.TopCenter, _noticeW, 1f);
		for (int i = 0; i < MaxNotes; i++)
		{
			_note[i] = Make(13f * _scale, FontStyle.Bold, Color.Gold, 2f * _scale, ContentAlignment.TopCenter, _noticeW, 1f);
		}
		_list = Make(13f * _scale, FontStyle.Bold, Color.FromArgb(235, 238, 245), 2f * _scale, ContentAlignment.TopLeft, 520f * _scale, 0.95f);
	}

	/// <summary>The diagnostic info lines: role, tick and tick time, then the co-op status (delay, ping) or the replay status.</summary>
	public static string BuildText()
	{
		Session instance = Session.Instance;
		if (instance == null)
		{
			return "";
		}
		StringBuilder stringBuilder = new StringBuilder();
		string value = (instance.Coop ? ("TABMP co-op " + instance.CoopRole.ToLowerInvariant()) : (instance.Recording ? "TABMP recording" : "TABMP replay"));
		if (instance.State == SessionState.Running)
		{
			stringBuilder.Append(value).Append("  ·  tick ").Append(instance.Lock.NextTick);
			if (Driver.AvgTickMs > 0.0)
			{
				stringBuilder.Append("  ·  ").Append(Driver.AvgTickMs.ToString("0.0")).Append(" ms");
			}
			if (instance.Coop)
			{
				stringBuilder.Append('\n').Append(instance.CoopStatus().Replace(" | ", "  ·  "));
			}
			if (instance.Replaying)
			{
				stringBuilder.Append('\n').Append(instance.ReplayStatus);
			}
		}
		else
		{
			stringBuilder.Append(value).Append('\n').Append(instance.Status);
		}
		return stringBuilder.ToString();
	}

	/// <summary>The player status, once it has held <see cref="StatusDelayMs"/>; "" otherwise.</summary>
	private static string StatusText(DateTime now)
	{
		string text = Session.Instance?.PlayerStatus() ?? "";
		if (text.Length == 0)
		{
			_statusSince = null;
			return "";
		}
		if (!_statusSince.HasValue)
		{
			_statusSince = now;
		}
		if (!((now - _statusSince.Value).TotalMilliseconds >= StatusDelayMs))
		{
			return "";
		}
		return text;
	}

	/// <summary>Updates a text object: re-renders its text only when it changed, and adds it to the current scene if needed.</summary>
	private static void Put(DXGame g, DXTextObject o, ref string last, string text, float width, float x, float y, bool visible)
	{
		if (!visible)
		{
			text = "";
		}
		if (text != last)
		{
			last = text;
			o.Text = (string.IsNullOrEmpty(text) ? " " : text);
			o.Image = null;
			o.Create(width);
		}
		o.X = x;
		o.Y = y;
		if (o.Scene != g.Scene)
		{
			o.RemoveFromParent();
			g.Scene.AddObjectSafe(o);
		}
	}

	/// <summary>The height a shown text takes, for stacking the next one under it.</summary>
	private static float HeightOf(DXTextObject o, string text, float px)
	{
		float height = o.Height;
		if (height > 1f && height < 400f * _scale)
		{
			return height;
		}
		int lines = 1;
		foreach (char c in text)
		{
			if (c == '\n')
			{
				lines++;
			}
		}
		return (float)lines * px * 1.35f;
	}

	/// <summary>The status line and the notices (newest first), stacked down from the top centre; each notice fades out at its end.</summary>
	private static void PutNotices(DXGame g)
	{
		DateTime utcNow = DateTime.UtcNow;
		float x = ((float)DXScene.ScreenArea.Width - _noticeW) / 2f;
		float y = 6f * _scale;
		float gap = 3f * _scale;
		string text = StatusText(utcNow);
		Put(g, _status, ref _lastStatus, text, _noticeW, x, y, text.Length != 0);
		if (text.Length != 0)
		{
			y += HeightOf(_status, text, 14f * _scale) + gap;
		}
		int num = 0;
		lock (_notes)
		{
			for (int num2 = _notes.Count - 1; num2 >= 0; num2--)
			{
				Note note2 = _notes[num2];
				if (note2.Until <= utcNow)
				{
					_notes.RemoveAt(num2);
				}
				else if (note2.Text != text)
				{
					// newest first; a notice that says what the status line already says isn't repeated under it
					_shownNotes[num++] = note2;
				}
			}
		}
		for (int i = 0; i < MaxNotes; i++)
		{
			Note note = ((i < num) ? _shownNotes[i] : null);
			_shownNotes[i] = null;
			string text2 = note?.Text ?? "";
			Put(g, _note[i], ref _lastNote[i], text2, _noticeW, x, y, note != null);
			if (note != null)
			{
				_note[i].Opacity = (float)Math.Min(1.0, (note.Until - utcNow).TotalMilliseconds / FadeMs);
				y += HeightOf(_note[i], text2, 13f * _scale) + gap;
			}
		}
	}

	/// <summary>Called every frame (see the frame patch): the notices every 3rd frame, the info and player list every 9th.</summary>
	public static void Update(DXGame g)
	{
		if (g?.Scene == null)
		{
			return;
		}
		try
		{
			int num;
			if (Replay.IsRealKeyDown(DXKeys.ControlKey) && Replay.IsRealKeyDown(DXKeys.ShiftKey))
			{
				// The real keyboard, not the replayed one: overlay keys are local and never part of the game state.
				num = (Replay.IsRealKeyDown(DXKeys.I) ? 1 : 0);
				if (num != 0 && !_keyDown)
				{
					_shown = !Shown;
					_frame = 8;
					Log.Info("Diagnostic info " + ((_shown == true) ? "shown" : "hidden") + " (Ctrl+Shift+I)");
				}
			}
			else
			{
				num = 0;
			}
			_keyDown = (byte)num != 0;
		}
		catch
		{
		}
		bool flag = false;
		try
		{
			flag = Replay.IsRealKeyDown(DXKeys.Oemtilde);
		}
		catch
		{
		}
		if (flag != _listShown)
		{
			_listShown = flag;
			_frame = 8;
		}
		++_frame;
		if (_frame % 3 != 0)
		{
			return;
		}
		try
		{
			if (_info == null)
			{
				Create();
			}
			PutNotices(g);
			if (_frame % 9 != 0)
			{
				return;
			}
			bool shown = Shown;
			Put(g, _info, ref _lastInfo, shown ? BuildText() : "", _infoW, 8f * _scale, 6f * _scale, shown);
			Session instance = Session.Instance;
			string text = ((_listShown && instance != null && instance.Coop) ? instance.PlayerListText() : "");
			Put(g, _list, ref _lastList, text, 520f * _scale, ((float)DXScene.ScreenArea.Width - 520f * _scale) / 2f, 150f * _scale, text != "");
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
