using System;
using System.Drawing;
using DXVision;
using static System.Drawing.ContentAlignment;
using static ZXCoopSkin;
using Ledger = ZXColonyLedger;
using Resource = ZXColonyLedger.Resource;

internal sealed class ZXTradePanel
{
    private const int BarWidth = 375;
    private static readonly string[] Materials = { "Gold", "Wood", "Stone", "Iron", "Oil" };
    private readonly ZXCoopSkin ui;
    internal readonly DXObject Panel;
    private readonly byte local = ZXColonies.Local;
    private readonly Control[] allies = new Control[ZXCoop.PlayerCount];
    private readonly Control[] resources = new Control[Materials.Length];
    private readonly DXTextObject[] amounts = new DXTextObject[Materials.Length];
    private readonly int[] stock = new int[Materials.Length];
    private readonly DXTextObject description, gross, percentage, tax, receives, net, storage;
    private readonly DXObject track, available, filled, knob, icon;
    private readonly Control send, less, more;
    private byte recipient;
    private Resource resource;
    private int amount, quoted;
    private (byte To, Resource Type, int Amount, int Stock, int Owned, int Capacity, bool Pending, bool Alive) last;

    internal ZXTradePanel(ZXCoopSkin skin, DXObject parent, ZXColonyPortraits portraits)
    {
        ui = skin;
        Panel = ui.Box(parent, 1293, 287, 562, 516);
        Panel.PixelVisibilityMode = DXObject.TPixelVisibilityMode.ObjectArea;
        Panel.MouseClickInteractionEnabled = true;
        ui.Picture(Panel, "Trade", -24, -64, 610, 644);
        recipient = local == 0 ? (byte)1 : (byte)0;
        int x = 36;
        for (byte seat = 0; seat < allies.Length; seat++)
        {
            if (seat == local) continue;
            if (!ZXColonies.Alive(recipient) && ZXColonies.Alive(seat)) recipient = seat;
            byte target = seat;
            var ally = allies[seat] = ui.Button(Panel, x, 58, 162, 58, () => Select(target, resource));
            portraits.Add(ally, seat, 6, 5, 48);
            var label = ui.Label(ally, " ", 59, 6, 101, 46, 21, ZXColonyPortraits.TextColor(seat), false, MiddleLeft);
            FitName(label, ZXColonyPortraits.Name(seat));
            x += 162;
        }
        portraits.Refresh();
        for (int i = 0; i < Materials.Length; i++)
        {
            var type = (Resource)i;
            var item = resources[i] = ui.Button(Panel, 42+i*96, 139, 88, 108, () => Select(recipient, type));
            item.Caption = ui.Label(item, Materials[i], 0, 0, 88, 34, 18, Cream);
            item.Symbol = ui.Picture(item, Materials[i], 20, 29, 48, 44);
            amounts[i] = ui.Label(item, " ", 2, 69, 84, 38, 21, Ivory);
            stock[i] = -1;
        }
        description = ui.Label(Panel, " ", 44, 262, 184, 44, 21, Bright, false, MiddleLeft);
        gross = ui.Label(Panel, " ", 212, 262, 130, 44, 25, Ivory, true);
        percentage = ui.Label(Panel, " ", 339, 262, 175, 44, 19, Cream, false, MiddleRight);
        less = ui.Button(Panel, 42, 302, 40, 40, () => Adjust(-1), texture: "Left");
        more = ui.Button(Panel, 473, 302, 40, 40, () => Adjust(1), texture: "Right");
        track = ui.Box(Panel, 90, 302, BarWidth, 40);
        track.PixelVisibilityMode = DXObject.TPixelVisibilityMode.ObjectArea;
        track.MouseClickInteractionEnabled = track.MouseDragEnabled = true;
        track.MouseLeftDown += Move;
        track.MouseDrag += (sender, start, end) => Move(sender);
        ui.Picture(track, "Excess", 0, 13, BarWidth, 15);
        available = ui.Picture(track, "Stock", 0, 13, BarWidth, 15);
        filled = ui.Picture(track, "Amount", 0, 13, BarWidth, 15);
        knob = ui.Picture(track, "Knob", -16, 4, 32, 32);
        tax = ui.Label(Panel, " ", 214, 346, 126, 38, 21, Warning);
        receives = ui.Label(Panel, " ", 44, 382, 181, 40, 20, Bright, false, MiddleLeft);
        net = ui.Label(Panel, " ", 221, 380, 112, 44, 25, Mint, true);
        icon = ui.Box(Panel, 307, 388, 30, 28);
        storage = ui.Label(Panel, " ", 344, 382, 170, 40, 22, Ivory, false, MiddleRight);
        send = ui.Glass(Panel, 277, 463, 297, 48, Send, DXKeys.None, "Transfer", 21);
        Select(recipient, Resource.Gold);
    }

    private void Select(byte seat, Resource type)
    {
        recipient = seat;
        resource = type;
        amount = 0;
        for (byte i = 0; i < allies.Length; i++)
            if (i != local) allies[i].Image = i == seat ? Art("Focus") : null;
        for (int i = 0; i < resources.Length; i++)
        {
            resources[i].Image = i == (int)type ? Art("Selected") : null;
            resources[i].Caption.TextRenderer.ColorText = i == (int)type ? Bright : Cream;
        }
        string name = ZXColonyPortraits.Name(seat);
        receives.TextRenderer.ColorText = ZXColonyPortraits.TextColor(seat);
        receives.Text = Fit(receives.TextRenderer, receives.Width - receives.TextRenderer.ComputeSize(" receives").Width, name) + " receives";
        description.Text = Materials[(int)type] + " to send";
        icon.Image = Art(Materials[(int)type]);
        Update();
    }

    private void Move(DXObject sender)
    {
        float fraction = Math.Max(0, Math.Min(1, sender.MousePosition.X / sender.Width));
        amount = (int)Math.Round(fraction * Ledger.Stock(local, resource));
        Update();
    }

    internal void Adjust(int direction)
    {
        int count = Ledger.Stock(local, resource);
        amount = Math.Max(0, Math.Min(count, amount + direction * Math.Max(1, (count + 19) / 20)));
        Update();
    }

    // Clip the existing segmented textures. Stretching a short strip would
    // move the individual cells every time the player drags the knob.
    private void Meter(DXObject bar, int value, int count)
    {
        bar.Visible = value > 0;
        if (value <= 0) return;
        int width = Math.Max(1, (int)Math.Round(BarWidth * (double)value / count));
        bar.Width = width * ui.Scale;
        bar.ImageArea = new RectangleF(0, 0, width, 15);
    }

    internal void Update()
    {
        bool live = ZXColonies.Alive(local);
        for (byte i = 0; i < allies.Length; i++)
            if (i != local) allies[i].Enabled = live && ZXColonies.Alive(i);
        for (int i = 0; i < stock.Length; i++)
        {
            int value = Ledger.Stock(local, (Resource)i);
            if (stock[i] == value) continue;
            stock[i] = value;
            ui.Number(amounts[i], value, 21);
            amounts[i].TextRenderer.ColorText = value > 0 ? Ivory : Muted;
            resources[i].Symbol.Brightness = value > 0 ? 1 : .65f;
        }
        int count = stock[(int)resource];
        amount = Math.Min(amount, Math.Max(0, count));
        int owned = Ledger.Stock(recipient, resource), capacity = Ledger.Capacity(recipient, resource);
        bool alive = allies[recipient].Enabled;
        var state = (recipient, resource, amount, count, owned, capacity, Ledger.Pending, alive);
        if (state == last) return;
        last = state;
        var quote = Ledger.Quote(local, recipient, resource, amount);
        quoted = quote.Sent;
        ui.Number(gross, quoted, 25, true);
        ui.Number(net, quote.Delivered, 25, true);
        tax.Text = quoted == 0 ? "0" : "−" + (quoted - quote.Delivered);
        percentage.Text = !alive ? "Colony lost" : owned >= capacity ? "Storage full" : amount > quote.Limit && count > 1 ?
            "Storage limit" : (count <= 0 ? 0 : (int)Math.Round(100.0 * quoted / count)) + "% of stock";
        percentage.TextRenderer.ColorText = !alive || amount > quote.Limit || owned >= capacity ? Warning : Cream;
        storage.Text = (owned + quote.Delivered).ToString("N0") + " / " + capacity.ToString("N0");
        icon.CenterX = net.CenterX + net.TextRenderer.ComputeSize(net.Text).Width/2 + 16*ui.Scale;
        if (count == 0) Meter(available, 1, 1);
        else Meter(available, quote.Limit, count);
        Meter(filled, quoted, count);
        knob.CenterX = count > 0 ? track.Width * amount / count : 0;
        less.Enabled = amount > 0;
        more.Enabled = amount < count;
        send.Enabled = quoted > 0 && !Ledger.Pending;
        send.Text = Ledger.Pending ? "Sending…" : !alive ? "Colony lost" : owned >= capacity ? "Storage full" :
            count < 2 ? "Not enough stock" : quoted == 0 ? "Set amount" : $"Send {quoted} {Materials[(int)resource]}";
    }

    private void Send()
    {
        // Never debit more than was displayed, even if the recipient has
        // just spent stock. The synchronized turn validates both balances again.
        if (send.Enabled && Ledger.Send(recipient, resource, quoted)) amount = 0;
        Update();
    }
}
