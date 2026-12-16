using System;
using System.Diagnostics;
using System.Drawing;
using DXVision;
using static ZXCoopSkin;

// The render and simulation counters advance independently. Sample their
// deltas against wall time so both pauses and network stalls are visible.
internal sealed class ZXCoopTelemetry : IDisposable
{
    private readonly ZXCoopSkin ui;
    private readonly DXObject hud;
    private DXObject strip, banner;
    private DXTextObject client, simulation, network, status;
    private Process process;
    private int frame;
    private long tick, sampledAt;
    private double cpuSeconds;
    private string lastStatus;
    private bool enabled;

    internal ZXCoopTelemetry(ZXCoopSkin ui, DXObject hud)
    {
        this.ui = ui;
        this.hud = hud;
    }

    private DXObject Plate(DXObject parent, float y, float width)
    {
        var plate = ui.Box(parent, (hud.Width / ui.Scale - width) / 2, y, width, 40,
            DXImage.FromColor(Color.FromArgb(215, 22, 23, 12)));
        plate.Border = DXShaderEffect_Border.NewFrame(Ink(0xa57a3a));
        return plate;
    }

    private void BuildStrip()
    {
        strip = Plate(hud, 12, 720);
        strip.Z = 1000001;
        var brass = DXImage.FromColor(Ink(0x876537));
        ui.Box(strip, 218, 8, 1, 24, brass);
        ui.Box(strip, 465, 8, 1, 24, brass);
        client = ui.Label(strip, "Sampling...", 5, 0, 208, 40, 20, Bright);
        simulation = ui.Label(strip, " ", 223, 0, 237, 40, 20, Ivory);
        network = ui.Label(strip, " ", 470, 0, 245, 40, 20, Gold);
    }

    internal void Toggle()
    {
        enabled = !enabled;
        if (enabled && strip == null) BuildStrip();
        strip.Visible = enabled;
        if (!enabled) StopSampling();
        Update(Stopwatch.GetTimestamp());
    }

    private void StopSampling()
    {
        process?.Dispose();
        process = null;
    }

    private void Sample(long now)
    {
        bool first = process == null;
        if (!first && now - sampledAt < Stopwatch.Frequency) return;
        process ??= Process.GetCurrentProcess();
        double seconds = process.TotalProcessorTime.TotalSeconds;
        int frames = DXScene.Current.Render_Iteration;
        long ticks = DXGame.Current.IAIteration;
        if (first)
        {
            client.Text = "Sampling...";
            simulation.Text = "Simulation";
        }
        else
        {
            double elapsed = (double)(now - sampledAt) / Stopwatch.Frequency;
            double cpu = Math.Min(100, 100 * (seconds - cpuSeconds) / (elapsed * Environment.ProcessorCount));
            client.Text = $"{(frames - frame) / elapsed:0} FPS    CPU {cpu:0}%";
            simulation.Text = $"{(ticks - tick) / elapsed:0.0} TPS    {ZXCoop.TickMs:0.0} ms/tick";
        }
        int ping = ZXParty.PingMs;
        string latency = ZXCoop.PlayerCount == 1 ? "Solo" : ping < 0 ? "Ping n/a" : $"{ping} ms ping";
        network.Text = $"{latency}    Lead {ZXCoop.LeadTicks} ticks";
        sampledAt = now;
        frame = frames;
        tick = ticks;
        cpuSeconds = seconds;
    }

    // Called on the ledger's 5 Hz cadence, including while the GUI is hidden.
    internal void Update(long now)
    {
        bool showing = enabled && hud.Visible;
        if (showing) Sample(now);
        else if (process != null) StopSampling();

        string text = ZXCoop.RecoveryStatus;
        if (string.IsNullOrEmpty(text) && showing)
        {
            text = ZXCoop.WaitingFor;
            if (string.IsNullOrEmpty(text) && DXGame.Current.Paused) text = "Simulation paused";
        }
        if (string.IsNullOrEmpty(text))
        {
            if (banner != null) banner.Visible = false;
            return;
        }
        if (banner == null)
        {
            // Recovery cannot be hidden by either F8 or the stock Tab hotkey.
            banner = Plate(hud.Parent, 12, 720);
            banner.State.AreaStyle = DXObjectState.TAreaStyle.AreaInPixels;
            banner.Z = hud.Z + 1;
            status = ui.Label(banner, " ", 12, 0, 696, 40, 21, Warning);
        }
        banner.Visible = true;
        banner.Y = (showing ? 56 : 12) * ui.Scale;
        if (lastStatus != text) FitName(status, lastStatus = text);
    }

    public void Dispose()
    {
        StopSampling();
        strip?.RemoveFromParent();
        banner?.RemoveFromParent();
    }
}
