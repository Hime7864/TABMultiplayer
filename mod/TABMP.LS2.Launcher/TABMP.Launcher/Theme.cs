using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace TABMP.Launcher;

/// <summary>
/// The launcher's dark look: its colours and fonts, and factory methods for controls already styled with them
/// (positioned in the launcher's 96-dpi layout units; the form scales them).
/// </summary>
internal static class Theme
{
	/// <summary>A panel with a 1-pixel border, for the "cards" that group settings.</summary>
	private sealed class CardBox : Panel
	{
		public CardBox()
		{
			DoubleBuffered = true;
		}

		protected override void OnPaint(PaintEventArgs e)
		{
			base.OnPaint(e);
			using Pen pen = new Pen(Border);
			e.Graphics.DrawRectangle(pen, 0, 0, base.Width - 1, base.Height - 1);
		}
	}

	/// <summary>Window background (the game HUD's dark olive).</summary>
	public static readonly Color Bg = Color.FromArgb(20, 23, 14);

	/// <summary>Navigation bar background (dark copper).</summary>
	public static readonly Color Nav = Color.FromArgb(30, 22, 15);

	/// <summary>Card background.</summary>
	public static readonly Color Card = Color.FromArgb(31, 36, 22);

	/// <summary>Input field and normal button background.</summary>
	public static readonly Color Field = Color.FromArgb(40, 45, 29);

	/// <summary>Borders and separators (dark brass).</summary>
	public static readonly Color Border = Color.FromArgb(94, 74, 42);

	/// <summary>Main text (cream).</summary>
	public static readonly Color Text = Color.FromArgb(242, 235, 211);

	/// <summary>Secondary text (hints, disabled).</summary>
	public static readonly Color Sub = Color.FromArgb(189, 180, 145);

	/// <summary>The accent (brass gold): primary buttons, checked boxes, focus.</summary>
	public static readonly Color Accent = Color.FromArgb(232, 192, 96);

	public static readonly Color AccentDark = Color.FromArgb(184, 134, 46);

	/// <summary>Status colours: OK, error, warning.</summary>
	public static readonly Color Good = Color.FromArgb(166, 211, 94);

	public static readonly Color Bad = Color.FromArgb(236, 100, 80);

	public static readonly Color Warn = Color.FromArgb(240, 160, 64);

	/// <summary>The launcher's fonts (Segoe UI).</summary>
	public static readonly Font Body = new Font("Segoe UI", 9.75f);

	public static readonly Font Small = new Font("Segoe UI", 8.75f);

	public static readonly Font Bold = new Font("Segoe UI Semibold", 10f);

	public static readonly Font H1 = new Font("Segoe UI Semibold", 17f);

	public static readonly Font H2 = new Font("Segoe UI Semibold", 11.5f);

	public static readonly Font Big = new Font("Segoe UI Semibold", 12.5f);

	/// <summary>The shared tooltip for every control (long display time for the longer hints).</summary>
	public static readonly ToolTip Tip = new ToolTip
	{
		AutoPopDelay = 15000,
		InitialDelay = 400,
		ReshowDelay = 100,
		ShowAlways = true
	};

	/// <summary>A transparent auto-sized label; <paramref name="w"/> &gt; 0 wraps it at that width.</summary>
	public static Label L(string t, int x, int y, Font f = null, Color? c = null, int w = 0)
	{
		Label label = new Label
		{
			Text = t,
			Location = new Point(x, y),
			Font = (f ?? Body),
			ForeColor = (c ?? Text),
			BackColor = Color.Transparent
		};
		label.AutoSize = true;
		if (w > 0)
		{
			label.MaximumSize = new Size(w, 0);
		}
		return label;
	}

	/// <summary>A flat button; <paramref name="primary"/> makes it the accent-coloured main action.</summary>
	public static Button Btn(string t, int x, int y, int w, int h = 32, bool primary = false)
	{
		Button button = new Button();
		button.Text = t;
		button.Location = new Point(x, y);
		button.Size = new Size(w, h);
		button.FlatStyle = FlatStyle.Flat;
		button.Cursor = Cursors.Hand;
		button.BackColor = (primary ? Accent : Field);
		button.ForeColor = (primary ? Color.FromArgb(20, 20, 20) : Text);
		button.Font = (primary ? Big : Body);
		button.UseVisualStyleBackColor = false;
		button.TabStop = true;
		button.FlatAppearance.BorderColor = (primary ? Accent : Border);
		button.FlatAppearance.MouseOverBackColor = (primary ? Color.FromArgb(246, 220, 140) : Color.FromArgb(52, 58, 38));
		button.FlatAppearance.MouseDownBackColor = (primary ? AccentDark : Color.FromArgb(62, 68, 44));
		return button;
	}

	/// <summary>A dark text box.</summary>
	public static TextBox Box(string t, int x, int y, int w)
	{
		return new TextBox
		{
			Text = t,
			Location = new Point(x, y),
			Width = w,
			BackColor = Field,
			ForeColor = Text,
			BorderStyle = BorderStyle.FixedSingle,
			Font = Body
		};
	}

	/// <summary>A dark number box; the value is clamped to the range.</summary>
	public static NumericUpDown Num(int v, int min, int max, int x, int y, int w = 90)
	{
		return new NumericUpDown
		{
			Minimum = min,
			Maximum = max,
			Value = Math.Max(min, Math.Min(max, v)),
			Location = new Point(x, y),
			Width = w,
			BackColor = Field,
			ForeColor = Text,
			BorderStyle = BorderStyle.FixedSingle,
			Font = Body
		};
	}

	/// <summary>A dark drop-down list (or an editable combo box).</summary>
	public static ComboBox Combo(int x, int y, int w, bool editable = false)
	{
		return new ComboBox
		{
			Location = new Point(x, y),
			Width = w,
			DropDownStyle = (editable ? ComboBoxStyle.DropDown : ComboBoxStyle.DropDownList),
			FlatStyle = FlatStyle.Flat,
			BackColor = Field,
			ForeColor = Text,
			Font = Body
		};
	}

	/// <summary>A dark check box whose text wraps at <paramref name="maxWidth"/>.</summary>
	public static DarkCheck Check(string t, bool v, int x, int y, int maxWidth = 660)
	{
		return new DarkCheck(t, v, maxWidth)
		{
			Location = new Point(x, y),
			Font = Body,
			ForeColor = Text
		};
	}

	/// <summary>A bordered card with an optional title.</summary>
	public static Panel CardPanel(string title, int x, int y, int w, int h)
	{
		CardBox cardBox = new CardBox
		{
			Location = new Point(x, y),
			Size = new Size(w, h),
			BackColor = Card
		};
		if (title != null)
		{
			cardBox.Controls.Add(L(title, 16, 12, H2));
		}
		return cardBox;
	}

	[DllImport("dwmapi.dll")]
	private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int val, int size);

	/// <summary>
	/// Asks Windows for a dark title bar (DWMWA_USE_IMMERSIVE_DARK_MODE: attribute 20, or 19 on Windows 10 builds
	/// before 20H1). Ignored where it isn't supported.
	/// </summary>
	public static void DarkTitleBar(IntPtr h)
	{
		try
		{
			int val = 1;
			if (DwmSetWindowAttribute(h, 20, ref val, 4) != 0)
			{
				DwmSetWindowAttribute(h, 19, ref val, 4);
			}
		}
		catch
		{
		}
	}
}
