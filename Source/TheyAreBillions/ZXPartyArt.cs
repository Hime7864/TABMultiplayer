using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using Steamworks;

internal static class ZXPartyArt
{
    // Draw once at minimap resolution. The white keep takes the colony tint;
    // its black contour and single gate stay distinct over buildings and fog.
    internal static Bitmap BaseIcon()
    {
        var icon = new Bitmap(12, 12);
        using var g = Graphics.FromImage(icon);
        g.FillRectangle(Brushes.Black, 0, 0, 12, 6);
        g.FillRectangle(Brushes.Black, 1, 6, 10, 4);
        g.FillRectangle(Brushes.Black, 0, 10, 12, 2);
        for (int x = 1; x < 12; x += 4)
            g.FillRectangle(Brushes.White, x, 1, 2, 2);
        g.FillRectangle(Brushes.White, 1, 3, 10, 2);
        g.FillRectangle(Brushes.White, 2, 5, 8, 5);
        g.FillRectangle(Brushes.White, 1, 10, 10, 1);
        g.FillRectangle(Brushes.Black, 5, 7, 2, 1);
        g.FillRectangle(Brushes.Black, 4, 8, 4, 3);
        return icon;
    }

    internal static Bitmap Portrait(CSteamID id)
    {
        if (id == CSteamID.Nil) return null;
        int handle = SteamFriends.GetMediumFriendAvatar(id);
        if (handle <= 0 || !SteamUtils.GetImageSize(handle, out uint w, out uint h)) return null;
        var bytes = new byte[w*h*4];
        if (!SteamUtils.GetImageRGBA(handle, bytes, bytes.Length)) return null;
        for (int i = 0; i < bytes.Length; i += 4) (bytes[i], bytes[i+2]) = (bytes[i+2], bytes[i]);
        using var source = new Bitmap((int)w, (int)h, PixelFormat.Format32bppArgb);
        var data = source.LockBits(new Rectangle(0, 0, (int)w, (int)h), ImageLockMode.WriteOnly, source.PixelFormat);
        try { System.Runtime.InteropServices.Marshal.Copy(bytes, 0, data.Scan0, bytes.Length); }
        finally { source.UnlockBits(data); }
        var result = new Bitmap(84, 84);
        using var g = Graphics.FromImage(result);
        using var path = new GraphicsPath();
        path.AddEllipse(0, 0, 84, 84);
        g.SetClip(path);
        g.DrawImage(source, 0, 0, 84, 84);
        return result;
    }
}
