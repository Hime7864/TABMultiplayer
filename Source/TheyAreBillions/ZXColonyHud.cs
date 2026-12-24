using System;
using System.Diagnostics;
using System.Drawing;
using DXVision;
using DXVision.GUI;
using ZX;
using ZX.GUI;
using static ZXCoopSkin;
using static System.Drawing.ContentAlignment;
using Ledger = ZXColonyLedger;

internal sealed class ZXColonyHud : IDisposable
{
    private enum Drawer { Closed, Scores, Trade }
    private readonly ZXCoopSkin ui = new ZXCoopSkin();
    private readonly DXObject root, dock, plate;
    private readonly ZXCoopTelemetry telemetry;
    private readonly ZXCoopSignals.Overlay signals;
    private readonly DXObject rescueLayer;
    private readonly ZXColonyRescueHud rescue;
    private readonly DXTextObject localScore;
    private readonly byte local = ZXColonies.Local;
    private readonly int players = ZXCoop.PlayerCount;
    private ZXColonyPortraits portraits;
    private DXObject scores;
    private ZXTradePanel trade;
    private DXTextObject day, total;
    private DXTextObject[,] cells;
    private int[,] previous;
    private int lastScore = int.MinValue, lastDay = -1, lastTotal = int.MinValue;
    private long refreshAt;
    private Drawer current, beforePeek;
    private bool peeking;
    private DXKeys consumed;

    internal ZXColonyHud(DXObject parent, OMiniMap map)
    {
        telemetry = new ZXCoopTelemetry(ui, parent);
        signals = new ZXCoopSignals.Overlay(map, ui.Scale);
        root = ui.Box(parent, parent.Width/ui.Scale - 1920, parent.Height/ui.Scale - 1080, 1920, 1080);
        root.Z = 1000000;
        bool solo = players == 1;
        dock = ui.Box(root, solo ? 1697 : 1647, 835, solo ? 103 : 202, 53);
        plate = ui.Picture(dock, "Dock", -12, -51, solo ? 115 : 217, 131);
        if (solo) plate.ImageArea = new RectangleF(0, 0, 115, 131);
        var scoresTab = ui.Button(dock, 0, 0, 103, 53, () => Toggle(Drawer.Scores));
        if (!solo) ui.Button(dock, 103, 0, 99, 53, () => Toggle(Drawer.Trade));
        localScore = ui.Label(scoresTab, " ", 39, 5, 58, 43, 21, Ivory, true, MiddleRight);
        if (!solo)
        {
            rescueLayer = ui.Box(root, 0, 0, 1920, 1080);
            rescue = new ZXColonyRescueHud(ui, rescueLayer);
            Ledger.Transferred += Transferred;
        }
        // Construction can run from the intro animation's render callback.
        // Add scene-level markers and status plates only on the next frame.
    }

    // Keep all non-interactive overlays transparent to world selection.
    internal bool Contains(PointF point) => dock.PreComputedVisible &&
        (dock.ContainsPixelInObjectArea(point) || current == Drawer.Scores && scores.ContainsPixelInObjectArea(point) ||
            current == Drawer.Trade && trade.Panel.ContainsPixelInObjectArea(point) ||
            current != Drawer.Trade && rescue?.Contains(point) == true);

    private void Toggle(Drawer drawer)
    {
        peeking = false;
        Show(drawer == current ? Drawer.Closed : drawer);
    }

    private void Show(Drawer drawer)
    {
        if (current == drawer) return;
        if (drawer != Drawer.Closed && portraits == null) portraits = new ZXColonyPortraits(ui);
        if (drawer == Drawer.Scores && scores == null) BuildScores();
        if (drawer == Drawer.Trade && trade == null) trade = new ZXTradePanel(ui, root, portraits);
        if (scores != null) scores.Visible = drawer == Drawer.Scores;
        if (trade != null) trade.Panel.Visible = drawer == Drawer.Trade;
        if (rescueLayer != null) rescueLayer.Visible = drawer != Drawer.Trade;
        current = drawer;
        plate.Image = Art(drawer == Drawer.Scores ? "DockScores" : drawer == Drawer.Trade ? "DockTrade" : "Dock");
        refreshAt = 0;
        Update();
    }

    private void BuildScores()
    {
        int height = 188 + players*52;
        scores = ui.Box(root, 1153, 803-height, 702, height);
        scores.PixelVisibilityMode = DXObject.TPixelVisibilityMode.ObjectArea;
        scores.MouseClickInteractionEnabled = true;
        ui.Picture(scores, "Ledger" + players, -24, -64, 750, height+128);
        if (players == 1)
        {
            ui.Label(scores, "Your colony", 90, height-66, 235, 40, 19, Bright, false, MiddleLeft);
            ui.Label(scores, "Score", 458, height-66, 120, 40, 20, Cream, false, MiddleRight);
        }
        day = ui.Label(scores, " ", 77, 22, 140, 34, 20, Bright, false, MiddleLeft);
        int[] columns = { 258, 332, 395, 475, 564, 634 };
        int[] widths = { 71, 58, 72, 82, 73, 78 };
        cells = new DXTextObject[players, columns.Length];
        previous = new int[players, columns.Length];
        for (byte seat = 0; seat < players; seat++)
        {
            int cy = 139 + seat*52;
            if (seat == local)
            {
                ui.Box(scores, 39, cy-25, 617, 51, DXImage.FromColor(Color.FromArgb(21, 178, 236, 19)));
                ui.Picture(scores, "Host", 202, cy-11, 22, 22).ColorHue = ZXParty.ColorFor(seat);
            }
            portraits.Add(scores, seat, 37, cy-22, 44);
            var name = ui.Label(scores, " ", 92, cy-22, seat == local ? 109 : 129, 44, 22,
                ZXColonyPortraits.TextColor(seat), false, MiddleLeft);
            FitName(name, ZXColonyPortraits.Name(seat));
            for (int col = 0; col < columns.Length; col++)
            {
                previous[seat,col] = int.MinValue;
                cells[seat,col] = ui.Label(scores, " ", columns[col]-widths[col]/2f, cy-23, widths[col], 46,
                    col == 5 ? 23 : 21, col == 5 ? Gold : Ivory, col == 5);
            }
        }
        total = ui.Label(scores, " ", 586, height-69, 96, 46, 24, Gold, true);
        portraits.Refresh();
    }

    private void SetCell(byte seat, int column, int value)
    {
        if (previous[seat,column] == value) return;
        previous[seat,column] = value;
        var cell = cells[seat,column];
        if (column != 5) cell.TextRenderer.ColorText = value == 0 ? Muted : Ivory;
        ui.Number(cell, value, column == 5 ? 23 : 21, column == 5);
    }

    // The ledger itself is updated by simulation events. Only sample visible
    // fields here, and only rebuild a text texture if its number changed.
    internal void Update()
    {
        if (!ZXCoop.Started) return;
        long now = Stopwatch.GetTimestamp();
        signals.Update(now);
        if (now < refreshAt) return;
        refreshAt = now + Stopwatch.Frequency/5;
        telemetry.Update(now);
        if (!root.Visible) return;
        if (current != Drawer.Trade) rescue?.Update();
        var ours = Ledger.Stats(local);
        if (ours.Score != lastScore) ui.Number(localScore, lastScore = ours.Score, 21, true);
        if (current == Drawer.Trade) trade.Update();
        if (current != Drawer.Scores) return;
        int today = ZXLevelState.GetInstance().ColonyDays;
        if (today != lastDay) day.Text = "Day " + (lastDay = today);
        int sum = 0;
        for (byte seat = 0; seat < players; seat++)
        {
            var stats = seat == local ? ours : Ledger.Stats(seat);
            SetCell(seat, 0, stats.Colonists);
            SetCell(seat, 1, stats.Army);
            SetCell(seat, 2, stats.Kills);
            SetCell(seat, 3, stats.BuildingsLost);
            SetCell(seat, 4, stats.UnitsLost);
            SetCell(seat, 5, stats.Score);
            sum += stats.Score;
        }
        if (sum != lastTotal) ui.Number(total, lastTotal = sum, 24, true);
    }

    internal bool KeyDown(DXKeys key)
    {
        if (!ZXCoop.Started) return false;
        if (consumed == key && key != DXKeys.None) return true;
        if (ZXParty.RecoveryKey(key)) { consumed = key; return true; }
        if (!dock.PreComputedVisible) return false;
        if (key == DXKeys.Oem3)
        {
            if (!peeking)
            {
                peeking = true;
                beforePeek = current;
                Show(Drawer.Scores);
            }
            return true;
        }
        if (key == DXKeys.F8) telemetry.Toggle();
        else if (key == DXKeys.F9) ZXCoopSignals.Jump();
        else if ((key == DXKeys.S || players > 1 && key == DXKeys.T) && DXInputState.Current.IsKeyPressed(DXKeys.Control) &&
            DXInputState.Current.IsKeyPressed(DXKeys.Shift))
            Toggle(key == DXKeys.S ? Drawer.Scores : Drawer.Trade);
        else if (key == DXKeys.Escape && current != Drawer.Closed) Toggle(current);
        else if (current == Drawer.Trade && (key == DXKeys.Oemplus || key == DXKeys.Add)) trade.Adjust(1);
        else if (current == Drawer.Trade && (key == DXKeys.OemMinus || key == DXKeys.Subtract)) trade.Adjust(-1);
        else return false;
        consumed = key;
        return true;
    }

    internal bool KeyUp(DXKeys key)
    {
        if (key == DXKeys.Oem3 && peeking)
        {
            peeking = false;
            Show(beforePeek);
            return true;
        }
        if (key != consumed || key == DXKeys.None) return false;
        consumed = DXKeys.None;
        return true;
    }

    private void Transferred(byte from, byte to, Ledger.Resource resource, int sent, int delivered)
    {
        refreshAt = 0;
        string message = sent == 0 ? "Trade canceled. Check stock and storage, then try again." :
            from == local ? $"Sent {sent} {resource} to {ZXColonyPortraits.Name(to)}. {delivered} delivered." :
            $"Received {delivered} {resource} from {ZXColonyPortraits.Name(from)}.";
        ZXSystem_GameLevel.GetInstance().DoAction590(message, sent == 0 ? Warning : Mint, 2400);
    }

    public void Dispose()
    {
        if (players > 1) Ledger.Transferred -= Transferred;
        telemetry.Dispose();
        signals.Dispose();
        root.RemoveFromParent();
        portraits?.Dispose();
    }
}
