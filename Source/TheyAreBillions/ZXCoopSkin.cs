using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Text;
using System.Globalization;
using DXVision;
using DXVision.GUI;

// The painted parts are immutable. Keep them separate from text, controls,
// Steam portraits and generated terrain, all of which have different lifetimes.
internal sealed class ZXCoopSkin
{
    internal static readonly Color Cream = Ink(0xf9f4ba), Ivory = Ink(0xffffce), Bright = Ink(0xdaff8c),
        Gold = Ink(0xffd779), Muted = Ink(0xb9cb8b), Mint = Ink(0xa6ffa6), Warning = Ink(0xffa679);
    internal static Color Ink(int rgb) => Color.FromArgb(rgb | unchecked((int)0xff000000));
    private static readonly Dictionary<string, DXImage> art = new Dictionary<string, DXImage>();
    private static readonly Dictionary<(int, bool), Font> fonts = new Dictionary<(int, bool), Font>();
    private static readonly PrivateFontCollection faces = new PrivateFontCollection();
    private static FontFamily normalFace, titleFace;

    internal static DXImage Art(string name)
    {
        if (!art.TryGetValue(name, out var image))
        {
            image = DXImage.FromFunction(() => {
                using var stream = typeof(ZXCoopSkin).Assembly.GetManifestResourceStream("CoopArt." + name + ".png");
                using var source = new Bitmap(stream);
                return new Bitmap(source);
            });
            art.Add(name, image);
        }
        return image;
    }

    private static Font Face(float pixels, bool title)
    {
        int size = Math.Max(9, (int)Math.Round(pixels));
        if (fonts.TryGetValue((size, title), out var font)) return font;
        if (normalFace == null)
        {
            DXHelper_Font.LoadFontFromMemory(faces, DXProject.Current.Fonts["TABNormal"]);
            DXHelper_Font.LoadFontFromMemory(faces, DXProject.Current.Fonts["TABTitle"]);
            foreach (var family in faces.Families)
            {
                if (family.Name == "TABNormal") normalFace = family;
                if (family.Name == "TABTitle") titleFace = family;
            }
        }
        return fonts[(size, title)] = new Font(title ? titleFace : normalFace, size, FontStyle.Regular, GraphicsUnit.Pixel);
    }

    internal static DXTextRenderer Renderer(float pixels, bool title, Color color,
        ContentAlignment align = ContentAlignment.MiddleCenter) => new DXTextRenderer {
        Font = Face(pixels, title), TextAlign = align, ColorText = color,
        SizeBottomShadow = new SizeF(1, pixels >= 21 ? 2 : 1), ColorBottomShadow = Ink(0x080600)
    };

    internal static string Fit(DXTextRenderer renderer, float width, string name)
    {
        name = name.Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ').Trim();
        if (name.Length == 0) return "Steam player";
        // DXTextRenderer includes an extra ascent in its measured width. Allow
        // for the actual side bearings instead, and keep distinguishing suffixes.
        width += renderer.Font.Size * .55f;
        if (renderer.ComputeSize(name).Width <= width) return name;
        var starts = StringInfo.ParseCombiningCharacters(name);
        string Shorten(int length)
        {
            int tail = Math.Max(1, length/3);
            return name.Substring(0, starts[length-tail]) + "…" + name.Substring(starts[starts.Length-tail]);
        }
        int low = 1, high = starts.Length;
        while (low + 1 < high)
        {
            int mid = (low + high) / 2;
            if (renderer.ComputeSize(Shorten(mid)).Width <= width) low = mid;
            else high = mid;
        }
        return Shorten(low);
    }

    internal static void FitName(DXTextObject label, string text) => label.Text = Fit(label.TextRenderer, label.Width, text);

    internal void Number(DXTextObject label, int value, int pixels, bool title = false)
    {
        var renderer = label.TextRenderer;
        string text = value.ToString("N0", CultureInfo.InvariantCulture);
        float size = pixels * Scale;
        renderer.Font = Face(size, title);
        float width = renderer.ComputeSize(text).Width;
        if (width > label.Width) renderer.Font = Face((float)Math.Floor(size * label.Width / width), title);
        label.Text = text;
    }

    // Reference dimensions of the painted console. The HUD anchors to the lower
    // right; the front end uses the same scale but centers the whole cabinet.
    internal readonly float Scale = Math.Min(DXScene.ScreenArea.Width / 1920f, DXScene.ScreenArea.Height / 1080f);
    private int layer;
    internal RectangleF Rect(float x, float y, float w, float h) => new RectangleF(x*Scale, y*Scale, w*Scale, h*Scale);

    internal T Add<T>(DXObject parent, T child, float x, float y, float w, float h) where T : DXObject
    {
        child.Area = Rect(x, y, w, h);
        child.Z = ++layer;
        parent.AddObject(child);
        return child;
    }

    internal DXObject Box(DXObject parent, float x, float y, float w, float h, DXImage image = null) =>
        Add(parent, new DXObject { Image = image, PixelVisibilityMode = DXObject.TPixelVisibilityMode.Invisible }, x, y, w, h);

    internal DXObject Picture(DXObject parent, string name, float x, float y, float w, float h) =>
        Box(parent, x, y, w, h, Art(name));

    internal DXTextObject Label(DXObject parent, string text, float x, float y, float w, float h, float pixels,
        Color color, bool title = false, ContentAlignment align = ContentAlignment.MiddleCenter) =>
        Add(parent, new DXTextObject { Text = text, TextRenderer = Renderer(pixels * Scale, title, color, align),
            PixelVisibilityMode = DXObject.TPixelVisibilityMode.Invisible }, x, y, w, h);

    internal sealed class Control : DXButton
    {
        internal DXKeys Shortcut, Alternate;
        internal DXTextObject Caption;
        internal DXObject Symbol;
        internal string Text { set => Caption.Text = value; }

        protected override bool OnKeyUp(DXKeys key)
        {
            if (!Enabled || !PreComputedVisible || key == DXKeys.None || key != Shortcut && key != Alternate) return false;
            Activate();
            return true;
        }

        protected override void OnSetStyle()
        {
            Brightness = !Enabled ? .91f : Pressed ? .87f : Iluminated ? 1.18f : 1f;
            if (!Enabled) Pressed = Iluminated = false;
        }
    }

    internal Control Button(DXObject parent, float x, float y, float w, float h, Action activate,
        DXKeys key = DXKeys.None, string texture = null)
    {
        var button = Add(parent, new Control { Image = texture == null ? null : Art(texture), Border = null,
            Shortcut = key, KeyboardInteractionEnabled = key != DXKeys.None }, x, y, w, h);
        button.Activated += b => { if (b.Enabled) activate(); };
        return button;
    }

    internal Control Switch(DXObject parent, string text, float x, float y, float w, float h,
        Action activate, DXKeys key = DXKeys.None, string symbol = null)
    {
        var button = Button(parent, x, y, w, h, activate, key, "Switch");
        float inset = symbol == null ? 5 : h * .69f;
        if (symbol != null) button.Symbol = Picture(button, symbol, 9, h*.18f, h*.64f, h*.64f);
        button.Caption = Label(button, text, inset, 0, w-inset-5, h, 22, Ivory);
        return button;
    }

    internal Control Glass(DXObject parent, float cx, float cy, float w, float h, Action activate,
        DXKeys key, string artName, int textSize)
    {
        var button = Button(parent, cx-w/2, cy-h/2, w, h, activate, key);
        // Pipes and pressure fittings extend beyond the clickable green face.
        float margin = w * .04f;
        Picture(button, artName, -margin, -h*.65f, w+2*margin, h*2.3f);
        button.Caption = Label(button, " ", w*.105f, 0, w*.79f, h, textSize, Ivory, true);
        return button;
    }
}
