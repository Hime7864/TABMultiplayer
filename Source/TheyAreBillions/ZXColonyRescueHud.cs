using System.Drawing;
using DXVision;
using static System.Drawing.ContentAlignment;
using static ZXColonySurvival;
using static ZXCoopSkin;

internal sealed class ZXColonyRescueHud
{
    private sealed class Row
    {
        internal Control Button;
        internal DXTextObject Hint;
        internal DXObject Bar;
        internal Rescue LastStatus;
        internal int LastSeconds;
    }

    private readonly ZXCoopSkin ui;
    private readonly DXObject root;
    private readonly Row[] rows = new Row[ZXCoop.PlayerCount];

    internal ZXColonyRescueHud(ZXCoopSkin ui, DXObject root)
    {
        this.ui = ui;
        this.root = root;
    }

    private Row Create(byte colony)
    {
        var button = ui.Button(root, 1520, 225, 380, 50, () => Focus(colony));
        button.Image = DXImage.FromColor(Color.FromArgb(229, 34, 27, 15));
        ui.Box(button, 0, 0, 5, 50, DXImage.FromColor(ZXColonies.ColorFor(colony)));
        ui.Label(button, "Rescue " + ZXParty.ColorName(colony), 15, 1, 258, 23, 18,
            ZXColonyPortraits.TextColor(colony), true, MiddleLeft);
        ui.Label(button, "Locate", 273, 1, 94, 23, 17, Gold, false, MiddleRight);
        return new Row {
            Button = button,
            Hint = ui.Label(button, " ", 15, 21, 356, 25, 18, Ivory, false, MiddleLeft),
            Bar = ui.Box(button, 5, 47, 375, 3, DXImage.FromColor(Mint))
        };
    }

    internal bool Contains(PointF point)
    {
        foreach (var row in rows)
            if (row != null && row.Button.PreComputedVisible && row.Button.ContainsPixelInObjectArea(point)) return true;
        return false;
    }

    internal void Update()
    {
        int nextY = 225;
        for (byte colony = 0; colony < rows.Length; colony++)
        {
            Rescue status = Status(colony);
            if (status == Rescue.None || Defeated)
            {
                if (rows[colony] != null) rows[colony].Button.Visible = false;
                continue;
            }
            var row = rows[colony] ??= Create(colony);
            row.Button.Visible = true;
            row.Button.Y = nextY * ui.Scale;
            nextY += 55;
            int progress = Progress(colony);
            row.Bar.Visible = progress > 0;
            if (progress > 0) row.Bar.Width = 375 * ui.Scale * progress / RepairTicks;
            int seconds = RepairSeconds - progress / DXGame.IAUpdatesPerSecond;
            if (row.LastStatus == status && row.LastSeconds == seconds) continue;
            row.LastStatus = status;
            row.LastSeconds = seconds;
            row.Hint.Text = status switch {
                Rescue.ClearEnemies => $"Clear enemies within {ClearRadius} tiles of the ruins.",
                Rescue.ClearSite => "Move troops just outside the ruins.",
                Rescue.SendGuard => $"Surviving troops: guard within {GuardRadius} tiles for {RepairSeconds}s.",
                _ => $"Repairing: keep guarding for {seconds}s."
            };
        }
    }
}
