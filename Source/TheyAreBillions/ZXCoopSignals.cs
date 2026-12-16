using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using DXVision;
using DXVision.GUI;
using ZX.GUI;

// Presentation only. One current view and one short-lived callout per original
// colony, independent of transport link order, simulation time and replay.
internal static class ZXCoopSignals
{
    private const byte Ping = 1, View = 2;
    private static readonly RectangleF Bounds = new RectangleF(0, 0, ushort.MaxValue, ushort.MaxValue);
    private static readonly long PingLife = Stopwatch.Frequency * 4, ViewLife = Stopwatch.Frequency * 3;
    private struct Peer
    {
        internal PointF Point;
        internal RectangleF Camera;
        internal long PingAt, ViewAt;
        internal ushort PingId, ViewId;
    }

    private static readonly Peer[] peers = new Peer[CoopSetup.MaxPlayers];
    private static readonly byte[] payload = new byte[11];
    private static long nextView;
    internal static bool Captured { get; private set; }

    internal static void Reset()
    {
        Array.Clear(peers, 0, peers.Length);
        nextView = 0;
        Captured = false;
    }

    // Kind, little-endian sequence per stream, then (x,y) or (l,t,r,b).
    // Unsigned map fractions cannot carry NaNs or positions outside the map.
    private static ushort Read(byte[] data, int index) => (ushort)(data[index] | data[index+1] << 8);
    private static void Write(int index, int value)
    {
        payload[index] = (byte)(value & 255);
        payload[index+1] = (byte)(value >> 8);
    }

    private static bool Fresh(ushort id, ushort previous, long age, long life) =>
        age >= life || unchecked((short)(id - previous)) > 0;

    internal static bool Receive(byte colony, byte[] data, int offset, int count)
    {
        if (!ZXCoop.Started || ZXCoop.Restoring || colony >= ZXCoop.PlayerCount || colony == ZXColonies.Local ||
            data == null || (count != 7 && count != 11) || offset < 0 || offset > data.Length - count) return false;
        ref var peer = ref peers[colony];
        long now = Stopwatch.GetTimestamp();
        ushort id = Read(data, offset+1);
        int x = Read(data, offset+3), y = Read(data, offset+5);
        if (data[offset] == Ping && count == 7)
        {
            long age = now - peer.PingAt;
            if (peer.PingAt != 0 && (age < Stopwatch.Frequency / 6 || !Fresh(id, peer.PingId, age, PingLife))) return false;
            peer.PingAt = now;
            peer.PingId = id;
            peer.Point = new PointF(x, y);
        }
        else if (data[offset] == View && count == 11)
        {
            long age = now - peer.ViewAt;
            if (peer.ViewAt != 0 && (age < Stopwatch.Frequency / 20 || !Fresh(id, peer.ViewId, age, ViewLife))) return false;
            int right = Read(data, offset+7), bottom = Read(data, offset+9);
            if (right <= x || bottom <= y) return false;
            peer.ViewAt = now;
            peer.ViewId = id;
            peer.Camera = RectangleF.FromLTRB(x, y, right, bottom);
        }
        else return false;
        return true;
    }

    // Called before the engine sets its drag owner. Keep the entire gesture
    // captured even if Alt is released before the mouse button.
    internal static bool OnLeftDown(DXObject grid, OMiniMap map)
    {
        Captured = false;
        if (!DXInputState.Current.IsKeyPressed(DXKeys.Menu) || DXModalScreen.IsInModal ||
            !DXGame.Current.EnableMouseEvents || !ZXCoop.Started || ZXCoop.Restoring) return false;
        var pixel = DXMouseState.Current.Position;
        bool onMap = map.Visible && map.ContainsPixelInObjectArea(pixel);
        if (!onMap && DXScene.Current.CurrentObjectAtMouse != grid) return false;
        Captured = true;
        long now = Stopwatch.GetTimestamp();
        ref var local = ref peers[ZXColonies.Local];
        if (local.PingAt != 0 && now - local.PingAt < Stopwatch.Frequency / 4) return true;
        var point = onMap ? DXHelper_Point.ChangeCoordinates(map.PixelPointToObjectPoint(pixel), map.InnerArea, Bounds) :
            DXHelper_Point.ChangeCoordinates(DXScene.Current.RootObject.PixelPointToObjectPoint(pixel), DXLevel.Current.PlayableArea, Bounds);
        if (point.X < 0 || point.Y < 0 || point.X > Bounds.Right || point.Y > Bounds.Bottom) return true;
        local.PingAt = now;
        local.Point = point;
        if (ZXCoop.PlayerCount > 1)
        {
            payload[0] = Ping;
            Write(1, unchecked(++local.PingId));
            Write(3, (int)point.X);
            Write(5, (int)point.Y);
            ZXParty.SendSignal(payload, 7);
        }
        return true;
    }

    internal static void Jump()
    {
        long latest = Stopwatch.GetTimestamp() - PingLife;
        int index = -1;
        for (int i = 0; i < ZXCoop.PlayerCount; i++)
            if (peers[i].PingAt != 0 && peers[i].PingAt > latest)
            {
                latest = peers[i].PingAt;
                index = i;
            }
        if (index >= 0)
            ZXSystem_GameLevel.GetInstance().NewCameraCenter = DXHelper_Point.ChangeCoordinates(
                peers[index].Point, Bounds, DXLevel.Current.PlayableArea);
    }

    private static void PublishView(long now)
    {
        ref var local = ref peers[ZXColonies.Local];
        var area = DXLevel.Current.PlayableArea;
        var visible = RectangleF.Intersect(DXScene.Current.CameraArea, area);
        if (visible.Width <= 0 || visible.Height <= 0 ||
            visible == local.Camera && now - local.ViewAt < Stopwatch.Frequency) return;
        local.Camera = visible;
        local.ViewAt = now;
        var rect = DXHelper_Rectangle.ChangeCoordinates(visible, area, Bounds);
        payload[0] = View;
        Write(1, unchecked(++local.ViewId));
        Write(3, (int)rect.Left);
        Write(5, (int)rect.Top);
        Write(7, (int)rect.Right);
        Write(9, (int)rect.Bottom);
        ZXParty.SendSignal(payload, 11);
    }

    // The same outlined reticle takes a colony tint in both views. Animate
    // geometry and opacity, never a bitmap or a game-speed-dependent clip.
    private static DXImage reticle;
    private static Bitmap DrawReticle()
    {
        var image = new Bitmap(96, 96);
        using var g = Graphics.FromImage(image);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using var shadow = new Pen(Color.Black, 11);
        using var light = new Pen(Color.White, 6);
        void Draw(Pen pen)
        {
            g.DrawEllipse(pen, 14, 14, 68, 68);
            g.DrawLine(pen, 1, 48, 24, 48);
            g.DrawLine(pen, 72, 48, 95, 48);
            g.DrawLine(pen, 48, 1, 48, 24);
            g.DrawLine(pen, 48, 72, 48, 95);
        }
        Draw(shadow);
        Draw(light);
        g.FillEllipse(Brushes.Black, 37, 37, 22, 22);
        g.FillEllipse(Brushes.White, 41, 41, 14, 14);
        return image;
    }

    internal sealed class Overlay : IDisposable
    {
        private struct Markers { internal DXObject World, Mini, View; }
        private readonly Markers[] markers = new Markers[ZXCoop.PlayerCount];
        private readonly OMiniMap map;
        private readonly float scale;

        internal Overlay(OMiniMap map, float scale)
        {
            this.map = map;
            this.scale = scale;
        }

        private static DXObject Marker(DXObject parent, int z, float size, byte colony)
        {
            var marker = new DXObject(reticle ??= DXImage.FromFunction(DrawReticle)) {
                PixelVisibilityMode = DXObject.TPixelVisibilityMode.Invisible,
                InheritImageAttributes = false, ColorHue = ZXParty.ColorFor(colony),
                Z = z, Size = new SizeF(size, size)
            };
            marker.State.AreaStyle = DXObjectState.TAreaStyle.CenterInParentCoordinates_SizeInPixels;
            parent.AddObject(marker);
            return marker;
        }

        private DXObject Frame(byte colony)
        {
            var frame = new DXObject(DXImage.FromColor(Color.Transparent)) {
                PixelVisibilityMode = DXObject.TPixelVisibilityMode.Invisible,
                InheritImageAttributes = false, Z = 18, PixelAligned = true,
                Border = DXShaderEffect_Border.NewFrame(ZXParty.ColorFor(colony), Math.Max(1, (int)Math.Round(scale)))
            };
            map.AddObject(frame);
            return frame;
        }

        internal void Update(long now)
        {
            bool refreshViews = markers.Length > 1 && now >= nextView;
            if (refreshViews)
            {
                nextView = now + Stopwatch.Frequency / 6;
                if (!ZXCoop.Restoring && DXGame.Current.InputEnabled) PublishView(now);
            }
            for (byte i = 0; i < markers.Length; i++)
            {
                ref var peer = ref peers[i];
                ref var m = ref markers[i];
                if (refreshViews && i != ZXColonies.Local)
                {
                    if (peer.ViewAt != 0 && now - peer.ViewAt < ViewLife && map.Visible)
                    {
                        m.View ??= Frame(i);
                        m.View.Visible = true;
                        m.View.Area = DXHelper_Rectangle.ChangeCoordinates(peer.Camera, Bounds, map.InnerArea);
                    }
                    else if (m.View != null) m.View.Visible = false;
                }

                long age = now - peer.PingAt;
                if (peer.PingAt == 0 || age >= PingLife)
                {
                    if (m.World != null && m.World.State.Visible) m.World.Visible = m.Mini.Visible = false;
                    continue;
                }
                m.World ??= Marker(DXScene.Current.RootObject, 399999980, 68 * scale, i);
                m.Mini ??= Marker(map, 2147483550, Math.Max(18, 24 * scale), i);
                m.World.Visible = m.Mini.Visible = true;
                m.World.Center = DXHelper_Point.ChangeCoordinates(peer.Point, Bounds, DXLevel.Current.PlayableArea);
                m.Mini.Center = DXHelper_Point.ChangeCoordinates(peer.Point, Bounds, map.InnerArea);
                float progress = (float)age / PingLife;
                m.Mini.ScalingXY = m.World.ScalingXY = 1 + .2f * (float)Math.Cos(progress * Math.PI * 12);
                m.Mini.Opacity = m.World.Opacity = Math.Min(1, (1 - progress) * 5);
            }
        }

        public void Dispose()
        {
            foreach (var m in markers)
            {
                m.World?.RemoveFromParent();
                m.Mini?.RemoveFromParent();
                m.View?.RemoveFromParent();
            }
            Reset();
        }
    }
}
