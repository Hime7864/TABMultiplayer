using System;
using System.Collections.Generic;
using System.Drawing;
using DXVision;

namespace TABMP.MP;

/// <summary>
/// What the co-op HUD (<see cref="CoopHud"/>, <see cref="TeamHud"/>, <see cref="TradeHud"/>) is drawn with: text cells
/// in the HUD's own fonts at the HUD's scale, the game's images, and screen objects placed in pixels. Main thread only.
/// </summary>
internal static class HudKit
{
	/// <summary>A text cell: re-rendered only when its text, colour, kind or the HUD's scale changed.</summary>
	internal sealed class Cell
	{
		public DXTextObject T;

		public string Text;

		public Color Color;

		public int Kind = -1;

		public int Gen = -1;

		public bool On;

		public float W;

		public float H;
	}

	/// <summary>A game image as the game draws it: the texture, the image's rectangle in it (null: all of it) and where
	/// that rectangle sits in the image's original frame (null: all of it). Shipped images are packed in atlases.</summary>
	internal sealed class Art
	{
		public DXImage Image;

		public RectangleF? Area;

		public RectangleF? Factor;
	}

	/// <summary>Cell kinds: the HUD's resource numbers, a player name, the HUD's small labels, a coloured note.</summary>
	public const int KNum = 0;

	public const int KName = 1;

	public const int KLabel = 2;

	public const int KNote = 3;

	/// <summary>Larger kinds for screens of their own (the join screen): a title, the HUD's numbers font large, body text.</summary>
	public const int KTitle = 4;

	public const int KBig = 5;

	public const int KText = 6;

	/// <summary>Text sizes in art pixels of the bottom bar (times the HUD's scale on screen).</summary>
	private const float NumPx = 30f;

	private const float NamePx = 28f;

	private const float LabelPx = 22f;

	private const float TitlePx = 52f;

	private const float BigPx = 46f;

	private const float TextPx = 30f;

	/// <summary>"FixedBig": the resource panel's numbers (yellow-green, bold).</summary>
	private const ulong TplNumbers = 117301871088107162uL;

	/// <summary>"Button": the HUD's Day / Hour labels.</summary>
	private const ulong TplLabels = 15835174368056943375uL;

	private static readonly DXTextRenderer[] _renderers = new DXTextRenderer[7];

	/// <summary>The HUD's scale (screen pixels per art pixel) the renderers were made for, and that generation.</summary>
	public static float K { get; private set; }

	public static int Gen { get; private set; }

	/// <summary>The HUD (MapGUI clip) the HUD's fonts and images may be taken from.</summary>
	public static DXObject_ProjectClip Root;

	private static readonly Dictionary<string, DXImage> _images = new Dictionary<string, DXImage>();

	/// <summary>Makes the renderers for a new scale; true if the scale changed (everything sized by it is made again).</summary>
	public static bool SetScale(float k)
	{
		if (K > 0f && Math.Abs(k - K) <= K * 0.01f)
		{
			return false;
		}
		K = k;
		Gen++;
		DXTextRenderer num = Template(TplNumbers, "@Colonists");
		DXTextRenderer label = Template(TplLabels, "@DayLabel") ?? num;
		_renderers[KNum] = Sized(num, NumPx * k, solid: false);
		_renderers[KName] = Sized(label, NamePx * k, solid: true);
		_renderers[KLabel] = Sized(label, LabelPx * k, solid: false);
		_renderers[KNote] = Sized(label, LabelPx * k, solid: true);
		_renderers[KTitle] = Sized(label, TitlePx * k, solid: true);
		_renderers[KBig] = Sized(num, BigPx * k, solid: false);
		_renderers[KText] = Sized(label, TextPx * k, solid: true);
		return true;
	}

	/// <summary>A HUD text template's renderer (by its id in the game's project; else the HUD object's), or null.</summary>
	private static DXTextRenderer Template(ulong id, string hudObject)
	{
		try
		{
			SortedList<ulong, DXProjectTextTemplate> templates = DXProject.Current?.TextTemplates;
			if (templates != null && templates.TryGetValue(id, out var t) && t?.TextRenderer?.Font != null)
			{
				return t.TextRenderer;
			}
		}
		catch
		{
		}
		try
		{
			if (Root?.GetObjectFromID(hudObject, throwException: false) is DXTextObject text && text.TextRenderer?.Font != null)
			{
				return text.TextRenderer;
			}
		}
		catch
		{
		}
		return null;
	}

	/// <summary>A copy of a renderer at a pixel size (top-left aligned; one solid colour for names and notes).</summary>
	private static DXTextRenderer Sized(DXTextRenderer src, float px, bool solid)
	{
		DXTextRenderer r;
		if (src == null)
		{
			r = new DXTextRenderer();
			try
			{
				r.Font = new Font("Arial", px, FontStyle.Bold, GraphicsUnit.Pixel);
			}
			catch
			{
				r.Font = DXTextRenderer.DefaultFont;
			}
			r.ColorText = Color.FromArgb(205, 230, 120);
			r.ColorBorder = Color.Black;
		}
		else
		{
			r = (DXTextRenderer)src.Clone();
			Font font = r.Font;
			float size = (font.Unit == GraphicsUnit.Pixel) ? font.Size : (font.SizeInPoints * 96f / 72f);
			if (size > 0f)
			{
				r.Scale(px / size);
			}
		}
		r.BorderWidth = Math.Max(r.BorderWidth, Math.Max(1f, px / 14f));
		r.TextAlign = ContentAlignment.TopLeft;
		if (solid)
		{
			r.TextDrawing = DXTextRenderer.TTypeOfTextDrawing.Solid;
			r.ColorText2 = null;
		}
		return r;
	}

	private static DXTextObject NewText()
	{
		DXTextObject t = new DXTextObject();
		t.ImageFilter = DXObject.TImageFilter.Point;
		t.State.AreaStyle = DXObjectState.TAreaStyle.AreaInPixels;
		t.PixelVisibilityMode = DXObject.TPixelVisibilityMode.Invisible;
		t.MouseClickInteractionEnabled = false;
		return t;
	}

	/// <summary>Sets a cell's text (and turns it on); it is rendered again only when something changed.</summary>
	public static Cell Put(ref Cell c, int kind, string text, Color color)
	{
		if (c == null)
		{
			c = new Cell { T = NewText() };
		}
		c.On = true;
		if (c.Gen == Gen && c.Kind == kind && c.Text == text && c.Color == color)
		{
			return c;
		}
		DXTextObject t = c.T;
		if (c.Gen != Gen || c.Kind != kind)
		{
			t.TextRenderer = (DXTextRenderer)_renderers[kind].Clone();
			c.Gen = Gen;
			c.Kind = kind;
		}
		if (kind == KName || kind == KNote || kind == KTitle || kind == KText)
		{
			t.TextRenderer.ColorText = color;
		}
		c.Text = text;
		c.Color = color;
		t.Text = text;
		t.Image = null;
		t.Create((float)Math.Ceiling(t.ComputeWidth()) + 4f);
		c.W = t.Width;
		c.H = t.Height;
		return c;
	}

	public static float W(Cell c)
	{
		return (c == null || !c.On) ? 0f : c.W;
	}

	private static Graphics _measureG;

	/// <summary>A text's width in pixels in a kind's font, without making its texture (main thread).</summary>
	public static float Measure(int kind, string text)
	{
		DXTextRenderer r = _renderers[kind];
		if (r == null || string.IsNullOrEmpty(text))
		{
			return 0f;
		}
		if (_measureG == null)
		{
			_measureG = Graphics.FromImage(new Bitmap(1, 1));
		}
		return r.ComputeSize(_measureG, text, new Size(10000, 0)).Width + 4f;
	}

	public static void Off(Cell c)
	{
		if (c != null)
		{
			c.On = false;
		}
	}

	/// <summary>A cell that is off is hidden.</summary>
	public static void HideOff(Cell c)
	{
		if (c != null && !c.On)
		{
			c.T.Visible = false;
		}
	}

	public static void Hide(Cell c)
	{
		if (c != null)
		{
			c.T.Visible = false;
		}
	}

	public static void Remove(ref Cell c)
	{
		Remove(c?.T);
		c = null;
	}

	/// <summary>A cell at x, centred in the row starting at <paramref name="rowTop"/>.</summary>
	public static void PlaceText(DXScene scene, Cell c, float x, float rowTop, float rowH, int z)
	{
		if (c == null || !c.On)
		{
			return;
		}
		DXTextObject t = c.T;
		t.X = (float)Math.Round(x);
		t.Y = (float)Math.Round(rowTop + (rowH - c.H) / 2f);
		if (t.Z != z)
		{
			t.Z = z;
		}
		Attach(scene, t);
		t.Visible = true;
	}

	/// <summary>A game image by its id in the game's project, or by name, or the HUD object's; null if none.</summary>
	public static Art GameImage(ulong id, string name, string hudObject)
	{
		try
		{
			DXProject project = DXProject.Current;
			DXProjectImage image = ((id != 0) ? project?.ImageGalleryFromID(id) : null) ?? project?.ProjectImageFromName(name);
			if (image?.Image != null)
			{
				return new Art { Image = image.Image, Area = image.ImageArea, Factor = image.ImageAreaFactor };
			}
		}
		catch
		{
		}
		if (hudObject != null)
		{
			try
			{
				DXObject o = Root?.GetObjectFromID(hudObject, throwException: false);
				if (o?.Image != null)
				{
					return new Art { Image = o.Image, Area = o.ImageArea, Factor = o.ImageAreaFactor };
				}
			}
			catch
			{
			}
		}
		return null;
	}

	/// <summary>
	/// A rectangle of an image's original frame (in art pixels of an <paramref name="artW"/> x <paramref name="artH"/>
	/// image) as a rectangle of its texture; empty if the atlas trimmed any of it away.
	/// </summary>
	public static RectangleF Source(Art art, float artW, float artH, RectangleF r)
	{
		Size size = art.Image.Size;
		RectangleF area = art.Area ?? new RectangleF(0f, 0f, size.Width, size.Height);
		RectangleF factor = art.Factor ?? new RectangleF(0f, 0f, 1f, 1f);
		if (area.Width <= 0f || area.Height <= 0f || factor.Width <= 0f || factor.Height <= 0f)
		{
			return RectangleF.Empty;
		}
		float x = (r.X / artW - factor.X) / factor.Width;
		float y = (r.Y / artH - factor.Y) / factor.Height;
		float w = r.Width / artW / factor.Width;
		float h = r.Height / artH / factor.Height;
		// 1/1000 of slack for the float round trip
		if (x < -0.001f || y < -0.001f || x + w > 1.001f || y + h > 1.001f)
		{
			return RectangleF.Empty;
		}
		return new RectangleF(area.X + x * area.Width, area.Y + y * area.Height, w * area.Width, h * area.Height);
	}

	/// <summary>A screen object in pixels showing an image; never takes the mouse.</summary>
	public static DXObject NewImage(string id, DXImage img, bool additive)
	{
		DXObject o = new DXObject(id)
		{
			Image = img,
			InheritImageAttributes = false,
			PixelVisibilityMode = DXObject.TPixelVisibilityMode.Invisible,
			MouseClickInteractionEnabled = false
		};
		if (additive)
		{
			// as the HUD draws its icons
			o.BlendMode = DXObject.TBlendMode.Add;
		}
		o.State.AreaStyle = DXObjectState.TAreaStyle.AreaInPixels;
		return o;
	}

	/// <summary>A screen object showing a whole game image (its atlas sprite where it sits in its frame), or null.</summary>
	public static DXObject NewImage(string id, Art art, bool additive)
	{
		if (art == null)
		{
			return null;
		}
		DXObject o = NewImage(id, art.Image, additive);
		o.ImageArea = art.Area;
		o.ImageAreaFactor = art.Factor;
		return o;
	}

	/// <summary>
	/// A button: an image that takes the mouse (the map under it doesn't get the click). <paramref name="click"/> runs
	/// on a left click; the button lights up while the mouse is over it.
	/// </summary>
	public static DXObject NewButton(string id, Art art, DXImage fallback, Action click)
	{
		DXObject o = (art != null) ? NewImage(id, art, additive: false) : NewImage(id, fallback, additive: false);
		o.PixelVisibilityMode = DXObject.TPixelVisibilityMode.ObjectArea;
		o.MouseClickInteractionEnabled = true;
		o.MouseLeftDown += delegate
		{
			try
			{
				click();
			}
			catch (Exception e)
			{
				Log.Warn("Co-op HUD: a button failed: " + e.Message);
			}
		};
		o.MouseEnter += delegate(DXObject b)
		{
			b.Brightness = 1.3f;
		};
		o.MouseLeave += delegate(DXObject b)
		{
			b.Brightness = 1f;
		};
		return o;
	}

	/// <summary>An image made from a bitmap, kept by key (a bitmap made for one scale is made again for another).</summary>
	public static DXImage Image(string key, Func<Bitmap> make)
	{
		string full = key + "@" + Gen;
		if (_images.TryGetValue(full, out var img))
		{
			return img;
		}
		Bitmap bitmap = make();
		img = DXImageBitmap.From(bitmap, "TABMP" + full);
		_images[full] = img;
		return img;
	}

	/// <summary>Forgets the images made for older scales (they are no longer shown).</summary>
	public static void DropOldImages()
	{
		string suffix = "@" + Gen;
		List<string> old = new List<string>();
		foreach (string key in _images.Keys)
		{
			if (!key.EndsWith(suffix, StringComparison.Ordinal))
			{
				old.Add(key);
			}
		}
		foreach (string key in old)
		{
			Dispose(_images[key]);
			_images.Remove(key);
		}
	}

	public static void Place(DXScene scene, DXObject o, float x, float y, float w, float h, int z)
	{
		if (o == null)
		{
			return;
		}
		o.X = (float)Math.Round(x);
		o.Y = (float)Math.Round(y);
		o.Size = new SizeF(Math.Max(1f, (float)Math.Round(w)), Math.Max(1f, (float)Math.Round(h)));
		if (o.Z != z)
		{
			o.Z = z;
		}
		Attach(scene, o);
		o.Visible = true;
	}

	public static void Attach(DXScene scene, DXObject o)
	{
		if (o.Scene != scene)
		{
			o.RemoveFromParent();
			scene.AddObjectSafe(o);
		}
	}

	public static void Hide(DXObject o)
	{
		if (o != null)
		{
			o.Visible = false;
		}
	}

	public static void Remove(DXObject o)
	{
		try
		{
			o?.RemoveFromParent();
		}
		catch
		{
		}
	}

	/// <summary>The session ended: the scale is made again for the next HUD.</summary>
	public static void Reset()
	{
		K = 0f;
		Root = null;
		foreach (DXImage img in _images.Values)
		{
			Dispose(img);
		}
		_images.Clear();
	}

	/// <summary>Frees an image the mod made (its texture and the bitmap the engine keeps for it).</summary>
	public static void Dispose(DXImage img)
	{
		try
		{
			img?.Dispose();
		}
		catch
		{
		}
	}
}
