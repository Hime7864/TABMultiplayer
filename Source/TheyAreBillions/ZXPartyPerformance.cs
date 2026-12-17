using System;
using System.Drawing;
using System.Threading;
using System.Threading.Tasks;
using DXVision;
using DXVision.GUI;
using static ZXCoopSkin;
using static System.Drawing.ContentAlignment;
using Control = ZXCoopSkin.Control;
using Phase = ZXParty.Phase;

internal sealed partial class ZXPartyMenu
{
    private sealed class BenchmarkPanel
    {
        private readonly ZXPartyMenu menu;
        internal readonly DXObject Screen;
        internal readonly Control Open, Apply;
        internal Page Origin { get; private set; }
        private readonly DXTextObject partyLoad, advice, count, current, cost, impact, spread, suggestion, basis;
        private readonly DXObject[] rows = new DXObject[CoopSetup.MaxPlayers], empty = new DXObject[CoopSetup.MaxPlayers];
        private readonly DXTextObject[] names = new DXTextObject[CoopSetup.MaxPlayers], scores = new DXTextObject[CoopSetup.MaxPlayers];
        private readonly DXTextObject[] roles = new DXTextObject[CoopSetup.MaxPlayers], usable = new DXTextObject[CoopSetup.MaxPlayers];
        private CancellationTokenSource cancellation;
        private Task<int> task;
        private bool failed;

        internal BenchmarkPanel(ZXPartyMenu menu)
        {
            this.menu = menu;
            var ui = menu.ui;
            Open = ui.Switch(menu.window, "PC benchmark", 225, 82, 263, 59, () => {
                Origin = menu.page;
                menu.Show(Page.Benchmark);
            }, DXKeys.B);
            partyLoad = ui.Label(menu.play, " ", 1375, 849, 302, 39, 21, Gold, false, MiddleRight);
            advice = ui.Label(menu.setup, " ", 276, 961, 925, 33, 22, Gold, false, MiddleLeft);

            Screen = ui.Box(menu.window, 0, 0, 1920, 1080);
            ui.Label(Screen, "Party scores", 246, 174, 686, 65, 32, Cream, true);
            ui.Label(Screen, "Map settings", 982, 174, 693, 65, 32, Cream, true);
            ui.Picture(Screen, "Friends", 237, 250, 700, 548);
            ui.Picture(Screen, "Friends", 975, 250, 708, 548);
            count = ui.Label(Screen, " ", 283, 274, 320, 48, 25, Cream, false, MiddleLeft);
            ui.Label(Screen, "Measured", 608, 274, 141, 48, 24, Cream, false, MiddleRight);
            ui.Label(Screen, "Usable", 755, 274, 135, 48, 24, Cream, false, MiddleRight);
            var line = DXImage.FromColor(Color.FromArgb(90, 186, 160, 91));
            for (byte i = 0; i < rows.Length; ++i)
            {
                int y = 337 + 108 * i;
                ui.Box(Screen, 280, y, 611, 2, line);
                var row = rows[i] = ui.Box(Screen, 280, y, 611, 108);
                menu.portraits.Add(row, i, 0, 13, 82);
                names[i] = ui.Label(row, " ", 103, 11, 237, 49, 27, Ivory, false, MiddleLeft);
                roles[i] = ui.Label(row, " ", 103, 59, 237, 37, 21, Gold, false, MiddleLeft);
                scores[i] = ui.Label(row, " ", 341, 18, 128, 72, 24, Muted, false, MiddleRight);
                usable[i] = ui.Label(row, " ", 475, 18, 135, 72, 27, Muted, false, MiddleRight);
                empty[i] = ui.Label(Screen, "Open seat", 387, y + 18, 330, 72, 25, Muted, false, MiddleLeft);
            }
            current = ui.Label(Screen, " ", 995, 283, 666, 62, 29, Ivory);
            cost = ui.Label(Screen, " ", 995, 349, 666, 49, 27, Gold);
            impact = ui.Label(Screen, " ", 995, 403, 666, 43, 23, Cream);
            spread = ui.Label(Screen, " ", 995, 446, 666, 43, 20, Muted);
            ui.Box(Screen, 1019, 508, 620, 2, line);
            ui.Label(Screen, "Party recommendation", 995, 526, 666, 52, 27, Cream, true);
            suggestion = ui.Label(Screen, " ", 995, 584, 666, 58, 30, Bright);
            basis = ui.Label(Screen, " ", 998, 650, 660, 43, 23, Muted);
            Apply = ui.Switch(Screen, "Apply settings", 1150, 709, 357, 63, ApplySettings, DXKeys.A, "Setup");
            ui.Label(Screen, $"Scores measure routes per second, not FPS. The estimate reserves {CoopPerformance.ReservePerGuest}% per guest for the host. Only scores are shared.",
                251, 824, 1418, 58, 25, Cream);
        }

        internal void Run()
        {
            if (cancellation != null) return;
            failed = false;
            cancellation = new CancellationTokenSource();
            ZXParty.ReportScore(CoopPerformance.Testing);
            menu.Update();
        }

        internal void Cancel()
        {
            cancellation?.Cancel();
            cancellation?.Dispose();
            cancellation = null;
            task = null;
        }

        internal void Poll(bool previewBusy)
        {
            if (cancellation == null) return;
            if (ZXParty.CpuScore(ZXParty.LocalSeat) != CoopPerformance.Testing) { Cancel(); return; }
            if (task == null)
            {
                if (previewBusy) return;
                var token = cancellation.Token;
                task = Task.Run(() => CoopPerformance.Measure(token), token);
                menu.shownPhase = null;
                return;
            }
            if (!task.IsCompleted) return;
            failed = task.IsFaulted;
            if (failed) DXLog.Write("CPU benchmark failed: " + task.Exception);
            int score = failed ? 0 : task.Result;
            Cancel();
            ZXParty.ReportScore(score);
        }

        private void ApplySettings()
        {
            var map = menu.shownMap;
            if (!menu.CanEdit || map == null || map.IsWorkshop || ZXParty.Recommendation(out _, out _) is not { } pick) return;
            if (map.SizeIndex != pick.Size || map.PopulationIndex != pick.Population || map.Distribution != pick.Distribution)
                menu.Configure(sizeDelta: pick.Size - map.SizeIndex, populationDelta: pick.Population - map.PopulationIndex,
                    distributionDelta: (int)pick.Distribution - (int)map.Distribution);
            menu.Show(Origin);
        }

        private static string Preset(int size, int population, CoopDistribution distribution)
        {
            int side = CoopSetup.Sizes[size];
            return $"{side} × {side} · {CoopSetup.Population[population]}% infected · {distribution} density";
        }

        internal void Bind(CoopSetup map, int players, bool restoring, bool saved)
        {
            Open.Visible = menu.page == Page.Play || menu.page == Page.Setup;
            Open.Enabled = !restoring && map != null && ZXParty.State is Phase.Idle or Phase.Hosting or Phase.Connected or Phase.Ready;
            partyLoad.Visible = map != null && !map.IsWorkshop && !saved;
            if (map == null) return;
            var pick = ZXParty.Recommendation(out int tested, out byte lowest);
            Open.Text = cancellation != null ? "Testing CPU…" : tested == 0 ? "PC benchmark" : $"Benchmark  {tested}/{players}";
            bool custom = map.IsWorkshop;
            int side = CoopSetup.Sizes[map.SizeIndex], population = CoopSetup.Population[map.PopulationIndex];
            int demand = custom ? 0 : CoopPerformance.Demand(map.SizeIndex, map.PopulationIndex, map.Distribution);
            bool over = pick is { } target && demand > CoopPerformance.Demand(target.Size, target.Population, target.Distribution);
            string load = custom ? "Map defined" : CoopPerformance.Load(demand);
            Color ink = custom ? Muted : over || demand >= 200 || side >= 512 ? Warning : demand > 110 ? Gold : Bright;
            menu.size.TextRenderer.ColorText = custom ? Ivory : side >= 512 ? Warning : side >= 384 ? Gold : Ivory;
            menu.population.TextRenderer.ColorText = custom ? Ivory : population >= 150 ? Warning : population > 100 ? Gold : Ivory;
            partyLoad.TextRenderer.ColorText = ink;
            partyLoad.Text = "CPU: " + load + (over ? " · Over target" : "");
            string reason = custom ? "Large hordes can slow the whole party." :
                side >= 512 ? "Even with fewer infected, 512 × 512 can cause FPS drops." :
                population > 100 ? "Dense hordes can slow the whole party." : "Larger maps and more infected need more CPU.";
            string guidance = !custom && !saved && pick is { } p ? "Suggested: " + Preset(p.Size, p.Population, p.Distribution) :
                !custom && !saved && side < 512 ? "On laptops, try 256 × 256 at 50% infected." : reason;
            advice.Text = "CPU load: " + load + "   ·   " + guidance;
            advice.TextRenderer.ColorText = demand > 110 || over || side >= 512 ? ink : Cream;
            if (menu.page != Page.Benchmark) return;

            count.Text = $"{tested} of {players} tested";
            for (byte i = 0; i < rows.Length; ++i)
            {
                rows[i].Visible = i < players;
                empty[i].Visible = i >= players;
                if (i >= players) continue;
                int value = ZXParty.CpuScore(i);
                bool host = i == ZXParty.HostSeat;
                FitName(names[i], ZXColonyPortraits.Name(i));
                names[i].TextRenderer.ColorText = ZXColonyPortraits.TextColor(i);
                string you = i == ZXParty.LocalSeat ? " (you)" : "";
                roles[i].Text = !host ? "Guest" + you : players == 1 ? "Solo" : $"Host{you}  ·  -{CoopPerformance.HostReserve(players)}%";
                scores[i].Text = value == CoopPerformance.Testing ? "Testing…" : value == 0 ? "Not tested" : value.ToString("N0");
                scores[i].TextRenderer.ColorText = value <= 0 ? Muted : Ivory;
                usable[i].Text = value <= 0 ? "—" : CoopPerformance.Usable(value, players, host).ToString("N0");
                usable[i].TextRenderer.ColorText = value <= 0 ? Muted : pick.HasValue && i == lowest ? Gold : Bright;
            }
            current.Text = custom ? "Steam Workshop" : Preset(map.SizeIndex, map.PopulationIndex, map.Distribution);
            cost.TextRenderer.ColorText = ink;
            cost.Text = "Estimated CPU load: " + load + (over && !saved ? "   ·   Above recommendation" : "");
            impact.Text = reason;
            spread.Text = menu.densityHint.Text;
            suggestion.Text = pick is { } best ? Preset(best.Size, best.Population, best.Distribution) : "Waiting for scores";
            suggestion.TextRenderer.ColorText = pick.HasValue ? Bright : Gold;
            basis.Text = !pick.HasValue ? "Each player needs to test their own PC." : players == 1 ? "Based on your CPU score." :
                "Lowest usable score: " + Fit(basis.TextRenderer, 390 * menu.ui.Scale, ZXColonyPortraits.Name(lowest));
            bool applied = pick is { } match && match.Size == map.SizeIndex && match.Population == map.PopulationIndex &&
                match.Distribution == map.Distribution;
            Apply.Enabled = menu.CanEdit && pick.HasValue && !custom && !saved && !applied && !restoring;
            Apply.Text = custom || saved ? "Map settings locked" : applied ? "Settings in use" : !menu.CanEdit ? "Host only" : "Apply settings";
            menu.primary.Symbol.Visible = false;
            menu.primary.Caption.X = 46 * menu.ui.Scale;
            menu.primary.Text = cancellation != null ? "Testing…" : ZXParty.CpuScore(ZXParty.LocalSeat) > 0 ? "Test again" : "Test this PC";
            menu.primary.Enabled = Open.Enabled && cancellation == null;
            menu.back.Enabled = true;
            menu.back.Text = Origin == Page.Setup ? "Back to setup" : "Back to party";
            menu.status.TextRenderer.ColorText = failed ? Warning : Cream;
            menu.status.Text = failed ? "Test failed. Try again." : cancellation != null ?
                (task == null ? "Waiting for the map preview…" : "Timing unit paths…") :
                Apply.Enabled && players > 1 ? "Applying changes resets readiness." : "This test is optional.";
        }
    }
}
