using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace TABMP.Launcher;

/// <summary>
/// A check box drawn in the launcher's dark colours (the WinForms CheckBox can't be recoloured with visual styles on).
/// Its text wraps at a maximum width and the control sizes itself to fit; Space or Enter toggles it.
/// </summary>
internal sealed class DarkCheck : Control
{
	private bool _checked;

	private bool _hover;

	/// <summary>The width the text wraps at (scaled with the form's DPI).</summary>
	private int _maxW;

	/// <summary>The check state; setting it raises <see cref="CheckedChanged"/> when it changes.</summary>
	public bool Checked
	{
		get
		{
			return _checked;
		}
		set
		{
			if (_checked != value)
			{
				_checked = value;
				Invalidate();
				this.CheckedChanged?.Invoke(this, EventArgs.Empty);
			}
		}
	}

	/// <summary>The box's size, from the font.</summary>
	private int Box => Math.Max(14, Font.Height - 2);

	public event EventHandler CheckedChanged;

	public DarkCheck(string text, bool on, int maxWidth)
	{
		SetStyle(ControlStyles.UserPaint | ControlStyles.ResizeRedraw | ControlStyles.StandardClick | ControlStyles.Selectable | ControlStyles.SupportsTransparentBackColor | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, value: true);
		BackColor = Color.Transparent;
		Cursor = Cursors.Hand;
		base.TabStop = true;
		_maxW = maxWidth;
		_checked = on;
		Text = text;
		Fit();
	}

	/// <summary>Sizes the control to the box plus the wrapped text.</summary>
	private void Fit()
	{
		int box = Box;
		int num = box / 2 + 4;
		Size size = TextRenderer.MeasureText(Text ?? "", Font, new Size(Math.Max(40, _maxW - box - num), int.MaxValue), TextFormatFlags.WordBreak);
		base.Size = new Size(box + num + size.Width + 2, Math.Max(box + 4, size.Height + 2));
	}

	protected override void OnTextChanged(EventArgs e)
	{
		base.OnTextChanged(e);
		Fit();
		Invalidate();
	}

	protected override void OnFontChanged(EventArgs e)
	{
		base.OnFontChanged(e);
		Fit();
		Invalidate();
	}

	protected override void OnEnabledChanged(EventArgs e)
	{
		base.OnEnabledChanged(e);
		Invalidate();
	}

	/// <summary>Scales the wrap width with the form (DPI), then refits.</summary>
	protected override void ScaleControl(SizeF factor, BoundsSpecified specified)
	{
		base.ScaleControl(factor, specified);
		_maxW = (int)Math.Round((float)_maxW * factor.Width);
		Fit();
	}

	protected override void OnMouseEnter(EventArgs e)
	{
		base.OnMouseEnter(e);
		_hover = true;
		Invalidate();
	}

	protected override void OnMouseLeave(EventArgs e)
	{
		base.OnMouseLeave(e);
		_hover = false;
		Invalidate();
	}

	protected override void OnGotFocus(EventArgs e)
	{
		base.OnGotFocus(e);
		Invalidate();
	}

	protected override void OnLostFocus(EventArgs e)
	{
		base.OnLostFocus(e);
		Invalidate();
	}

	protected override void OnClick(EventArgs e)
	{
		if (base.Enabled)
		{
			Focus();
			Checked = !Checked;
		}
		base.OnClick(e);
	}

	protected override void OnKeyDown(KeyEventArgs e)
	{
		if (base.Enabled && (e.KeyCode == Keys.Space || e.KeyCode == Keys.Return))
		{
			Checked = !Checked;
			e.Handled = true;
		}
		base.OnKeyDown(e);
	}

	/// <summary>Space and Enter reach <see cref="OnKeyDown"/> instead of the form (Enter would press the accept button).</summary>
	protected override bool IsInputKey(Keys k)
	{
		if (k != Keys.Space && k != Keys.Return)
		{
			return base.IsInputKey(k);
		}
		return true;
	}

	/// <summary>Draws the box (accent when checked, accent border on hover or focus), the tick, and the text.</summary>
	protected override void OnPaint(PaintEventArgs e)
	{
		Graphics graphics = e.Graphics;
		graphics.SmoothingMode = SmoothingMode.AntiAlias;
		int box = Box;
		int num = box / 2 + 4;
		int num2 = 1;
		int height = TextRenderer.MeasureText("Ag", Font).Height;
		Rectangle rect = new Rectangle(1, num2 + Math.Max(0, (height - box) / 2), box - 1, box - 1);
		Color color = ((!base.Enabled) ? Theme.Card : (_checked ? Theme.Accent : Theme.Field));
		Color color2 = ((!base.Enabled) ? Theme.Border : ((_checked || _hover || Focused) ? Theme.Accent : Theme.Border));
		using (SolidBrush brush = new SolidBrush(color))
		{
			graphics.FillRectangle(brush, rect);
		}
		using (Pen pen = new Pen(color2))
		{
			graphics.DrawRectangle(pen, rect);
		}
		if (_checked)
		{
			using Pen pen2 = new Pen(base.Enabled ? Color.FromArgb(20, 20, 20) : Theme.Sub, Math.Max(2f, (float)box / 7f));
			graphics.DrawLines(pen2, new PointF[3]
			{
				new PointF((float)rect.X + (float)box * 0.22f, (float)rect.Y + (float)box * 0.52f),
				new PointF((float)rect.X + (float)box * 0.42f, (float)rect.Y + (float)box * 0.72f),
				new PointF((float)rect.X + (float)box * 0.78f, (float)rect.Y + (float)box * 0.28f)
			});
		}
		TextRenderer.DrawText(bounds: new Rectangle(box + num, num2, base.Width - box - num, base.Height - num2), dc: graphics, text: Text, font: Font, foreColor: base.Enabled ? ForeColor : Theme.Sub, flags: TextFormatFlags.WordBreak);
	}
}
