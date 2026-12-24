using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Threading.Tasks;
using DXVision;
using DXVision.GUI;
using Steamworks;
using ZX;
using ZX.GameSystems;
using static ZXCoopSkin;
using Control = ZXCoopSkin.Control;
using static System.Drawing.ContentAlignment;
using Phase = ZXParty.Phase;

internal sealed partial class ZXPartyMenu
{
    private enum Page { Play, Setup, Friends, Preview, Saves, Workshop, Benchmark }
    private readonly BenchmarkPanel benchmark;
    private static readonly string[] Difficulty = { "Very easy", "Easy", "Accessible", "Challenging", "Brutal", "Nightmare" };
    private readonly ZXCoopSkin ui = new ZXCoopSkin();
    private readonly ZXColonyPortraits portraits;
    private readonly DXObject window = new DXObject();
    private readonly Action closed;
    private readonly bool wasPaused;
    private readonly DXObject play, setup, expanded, friendPage, largeMap, highlight, readyMark;
    private readonly Control thumbnail, terrain, primary, back, setupTab, viewMap, previousColor, nextColor, editSeed, roll, previewBack;
    private readonly Control loadGame, workshopPicker, useGenerator, installMap;
    private readonly Control previousDensity, nextDensity;
    private readonly Control partyPreview, setupPreview;
    private readonly DXTextObject fogCaption;
    private byte? shownSeat;
    private bool awaitingSeat;
    private static byte? PreviewSeat => ZXParty.FullPreview ? null : ZXParty.LocalSeat;
    private readonly DXTextObject density, densityHint;
    private readonly DXTextObject mapNotice, setupNotice;
    private List<ZXFileInfo> workshopMaps;
    private ZXCoopWorkshop.Install install;
    private CoopSetup generated;
    private string previewError, recoveryStatus, alert;
    private Phase alertPhase;
    private bool recovering;
    private readonly DXTextObject title, status, seats, mapName, setupName, hint, seed, size, days, population, spawn, startInfo;
    private readonly DXTextObject[] details = new DXTextObject[4], summary = new DXTextObject[6];
    private List<CoopSave.Info> saves;
    private readonly PlayerRow[] rows = new PlayerRow[CoopSetup.MaxPlayers];
    private readonly List<Control> editors = new List<Control>();
    private readonly Dictionary<ZXMapThemeType, DXObject> gallery = new Dictionary<ZXMapThemeType, DXObject>();
    private readonly List<(DXObject Map, DXObject Pin, byte Seat)> pins = new List<(DXObject, DXObject, byte)>(3 * CoopSetup.MaxPlayers);
    private readonly DXListView friends;
    private readonly List<CSteamID> ids = new List<CSteamID>();
    private Page page, previewOrigin;
    private CoopSetup draft = new CoopSetup(1, ZXParty.RollSeed());
    private CoopSetup shownMap;
    private PointF[] starts, generating;
    private long previewAt;
    private Task<(Bitmap Image, int Cells, string Blocked)> generation;
    private DXImage previewImage;
    private Phase? shownPhase;
    private int shownColors = -1, shownPlayers, shownRevision = -1, readyGuests;
    private bool pickingColor, canInvite;
    private string invitation;
    private bool CanEdit => ZXParty.State == Phase.Idle || (ZXParty.IsHost && ZXParty.Resume == null &&
        (ZXParty.State == Phase.Hosting || ZXParty.State == Phase.Connected || ZXParty.State == Phase.Ready));
    internal bool PreviewIdle => generation == null;
#if COLONY_CHECK
    internal PointF[] CheckStarts => starts;
    internal string CheckMapError => previewError;
#endif
    internal bool StagePreviewReady => !ZXParty.Recovering && !ZXParty.ReceivingSave && previewImage != null && previewError == null && shownMap == ZXParty.Setup &&
        !awaitingSeat && shownSeat == PreviewSeat && shownPlayers == ZXParty.PlayerCount && shownColors == ZXParty.Colors;

    private sealed class PlayerRow
    {
        internal CSteamID Id;
        internal DXObject Portrait, Open, Swatch, Key, KeySwatch, Check, Host;
        internal DXTextObject Name, Role, Color, Readiness, KeyName;
        internal Control Invite;
    }

    internal ZXPartyMenu(Action closed)
    {
        this.closed = closed;
        wasPaused = DXGame.Current.Paused;
        DXGame.Current.Paused = true;
        portraits = new ZXColonyPortraits(ui);
        window.State.AreaStyle = DXObjectState.TAreaStyle.AreaInPixels;
        window.Size = ui.Rect(0, 0, 1920, 1080).Size;
        window.Center = DXScene.ScreenArea.GetCenter();
        window.Image = Art("Cabinet");
        DXModalScreen.AddModal(window).Z = -1;
        DXLog.Write("Window Show: Multiplayer");
        title = ui.Label(window, "Multiplayer", 530, 71, 868, 82, 44, Cream, true);
        play = ui.Box(window, 0, 0, 1920, 1080);
        setup = ui.Box(window, 0, 0, 1920, 1080);
        expanded = ui.Box(window, 0, 0, 1920, 1080);
        friendPage = ui.Box(window, 0, 0, 1920, 1080);
        ui.Picture(play, "Party", 205, 168, 1510, 742);
        ui.Picture(expanded, "Overview", 232, 201, 1468, 789);
        loadGame = ui.Switch(play, "Load game", 450, 243, 218, 53, OpenSaves, DXKeys.L);
        seats = ui.Label(play, " ", 678, 248, 205, 44, 24, Cream, false, MiddleRight);
        highlight = ui.Box(play, 245, 306, 655, 103, DXImage.FromColor(Color.FromArgb(25, 170, 242, 30)));
        for (byte i = 0; i < rows.Length; i++) rows[i] = CreateRow(i);
        previousColor = ui.Button(play, 561, 0, 43, 43, () => PickColor(-1), DXKeys.Left, "Left");
        nextColor = ui.Button(play, 727, 0, 43, 43, () => PickColor(1), DXKeys.Right, "Right");
        mapName = ui.Label(play, " ", 1124, 175, 427, 64, 29, Bright, true);
        thumbnail = ui.Button(play, 997, 261, 674, 437, InspectMap);
        mapNotice = ui.Label(play, " ", 1020, 389, 630, 174, 26, Gold);
        details[0] = ui.Label(play, " ", 994, 720, 184, 44, 24, Cream, false, MiddleLeft);
        details[1] = ui.Label(play, " ", 1227, 720, 156, 44, 24, Cream, false, MiddleLeft);
        details[2] = ui.Label(play, " ", 1432, 720, 254, 44, 24, Cream, false, MiddleLeft);
        details[3] = ui.Label(play, " ", 1056, 802, 176, 44, 22, Ivory, false, MiddleLeft);
        startInfo = ui.Label(play, " ", 994, 849, 679, 39, 21, Muted, false, MiddleLeft);
        viewMap = ui.Switch(play, "Enlarge map", 1240, 792, 206, 62, InspectMap, DXKeys.V, "Enlarge");
        installMap = ui.Switch(play, "Subscribe", 1240, 792, 206, 62, RequestMap);
        setupTab = ui.Switch(play, "Game setup", 1454, 792, 225, 62, () => Show(Page.Setup), DXKeys.G, "Setup");
        partyPreview = ui.Switch(play, " ", 1415, 82, 282, 59, TogglePreview, DXKeys.M);

        ui.Picture(setup, "Settings", 205, 350, 1510, 590);
        var themes = ZXMapTheme.GetDictionary3().Values.OrderBy(t => t.Order).ToArray();
        for (int i = 0; i < themes.Length; i++)
        {
            var theme = themes[i];
            // Art follows the survival progression, not the enum's wire order.
            var tile = ui.Button(setup, 227 + 246*i, 179, 239, 165, () => Configure(theme: theme.MapThemeType),
                (DXKeys)((int)DXKeys.D1 + i), "Biome" + i);
            editors.Add(tile);
            gallery.Add(theme.MapThemeType, ui.Picture(tile, "Chosen", 0, 0, 239, 165));
            ui.Label(tile, theme.Name, 10, 111, 219, 44, 20, Ivory);
        }
        setupName = ui.Label(setup, " ", 253, 360, 387, 62, 27, Bright, true);
        setupPreview = ui.Switch(setup, " ", 652, 364, 270, 54, TogglePreview, DXKeys.M);
        terrain = ui.Button(setup, 260, 443, 659, 428, InspectMap, DXKeys.V);
        setupNotice = ui.Label(setup, " ", 279, 568, 620, 174, 26, Gold);
        workshopPicker = ui.Switch(setup, "Workshop maps", 1434, 82, 261, 59, OpenWorkshop, DXKeys.W);
        useGenerator = ui.Switch(setup, "Generated map", 1307, 751, 351, 52, () => Configure(), DXKeys.R, "Setup");
        size = Stepper(483, d => Configure(sizeDelta: d)).Value;
        days = Stepper(557, d => Configure(daysDelta: d)).Value;
        population = Stepper(631, d => Configure(populationDelta: d)).Value;
        spawn = Stepper(705, d => Configure(spawnDelta: d)).Value;
        seed = ui.Label(setup, " ", 1144, 750, 155, 54, 22, Ivory, false, MiddleRight);
        editSeed = ui.Switch(setup, "Edit seed", 1307, 751, 165, 52, EditSeed, DXKeys.F);
        roll = ui.Switch(setup, "Reroll", 1482, 751, 176, 52, () => Configure(newSeed: ZXParty.RollSeed()), DXKeys.R, "Setup");
        ui.Box(setup, 1037, 812, 615, 1, DXImage.FromColor(Color.FromArgb(90, 186, 160, 91)));
        ui.Label(setup, "Infected density", 1044, 820, 251, 58, 23, Cream, false, MiddleLeft);
        (previousDensity, density, nextDensity) = Stepper(849, d => Configure(distributionDelta: d));
        densityHint = ui.Label(setup, " ", 994, 887, 704, 38, 21, Gold);
        hint = ui.Label(setup, " ", 276, 926, 920, 34, 22, Muted, false, MiddleLeft);
        var done = ui.Glass(setup, 1441, 964, 412, 65, Back, DXKeys.Escape, "Glass", 27);
        done.Text = "Back to party";
        done.Alternate = DXKeys.P;
        largeMap = ui.Box(expanded, 260, 223, 1100, 713);
        fogCaption = ui.Label(expanded, "Fog of war\nYour starting area", 1407, 387, 281, 106, 24, Gold);
        for (int i = 0; i < summary.Length; i++) summary[i] = ui.Label(expanded, " ", 1406, 616 + 41*i, 284, 41, 23, Cream);
        previewBack = ui.Glass(expanded, 1546, 909, 312, 59, Back, DXKeys.Escape, "Back", 24);
        previewBack.Alternate = DXKeys.Enter;
        AddPins(thumbnail, 19);
        AddPins(terrain, 19);
        AddPins(largeMap, 25);
        benchmark = new BenchmarkPanel(this);

        ui.Picture(friendPage, "Friends", 426, 192, 1068, 672);
        friends = ui.Add(friendPage, new DXListView { ColumnsRowVisible = false, Border = null }, 455, 220, 1010, 616);
        friends.AddColumn(null, null);
        friends.GridRows.DefaultRowHeight = 50 * ui.Scale;
        friends.Image = DXImage.FromColor(ZXStyleManager.Color6);
        friends.OSelector.Image = DXImage.FromColor(ZXStyleManager.Color7);
        friends.OIluminator.Image = DXImage.FromColor(ZXStyleManager.Color3);
        ZXStyleManager.DoAction48(friends.VerticalScrollbar);
        status = ui.Label(window, " ", 641, 921, 610, 70, 23, Cream);
        readyMark = ui.Picture(play, "Check", 755, 935, 42, 42);
        back = ui.Glass(window, 443, 957, 383, 62, Back, DXKeys.Escape, "Back", 26);
        primary = ui.Glass(window, 1482, 957, 442, 68, Primary, DXKeys.Enter, "Glass", 30);
        primary.Symbol = ui.Picture(primary, "Allies", 57, 10, 48, 48);
        Show(Page.Play);
    }

    private PlayerRow CreateRow(byte seat)
    {
        int y = 357 + 105*seat;
        var row = new PlayerRow {
            Portrait = portraits.Add(play, seat, 265, y-41, 82),
            Open = ui.Picture(play, "Open", 267, y-39, 78, 78),
            Name = ui.Label(play, " ", 364, y-40, 197, 50, 29, Ivory, false, MiddleLeft),
            Role = ui.Label(play, " ", 364, y+3, 197, 36, 21, Gold, false, MiddleLeft),
            Swatch = Keep(play, 622, y-11, 22),
            Color = ui.Label(play, " ", 653, y-22, 77, 44, 22, Ivory, false, MiddleLeft),
            Host = ui.Picture(play, "Host", 811, y-21, 42, 42),
            Check = ui.Picture(play, "Check", 780, y-15, 30, 30),
            Readiness = ui.Label(play, " ", 773, y-22, 116, 44, 22, Bright),
            Invite = ui.Switch(play, "Invite friend", 654, y-27, 217, 54, Invite, DXKeys.I, "Invite"),
            Key = ui.Box(expanded, 1412, 299 + seat*70, 280, 62)
        };
        row.KeySwatch = Keep(row.Key, 22, 18, 26);
        row.KeyName = ui.Label(row.Key, " ", 76, 6, 204, 50, 25, Ivory, false, MiddleLeft);
        return row;
    }

    private DXObject Keep(DXObject parent, int x, int y, int size)
    {
        var pin = ui.Box(parent, x, y, size, size, ZXStyleManager.ColonyBase);
        pin.PixelAligned = true;
        pin.ImageFilter = DXObject.TImageFilter.Point;
        return pin;
    }

    private void AddPins(DXObject map, int size)
    {
        for (byte seat = 0; seat < rows.Length; seat++)
        {
            var pin = Keep(map, 0, 0, size);
            pin.Visible = false;
            pins.Add((map, pin, seat));
        }
    }

    private (Control Previous, DXTextObject Value, Control Next) Stepper(int y, Action<int> change)
    {
        var previous = ui.Button(setup, 1299, y-26, 52, 52, () => change(-1), DXKeys.None, "Left");
        var next = ui.Button(setup, 1612, y-26, 52, 52, () => change(1), DXKeys.None, "Right");
        editors.Add(previous);
        editors.Add(next);
        return (previous, ui.Label(setup, " ", 1351, y-30, 261, 60, 25, Ivory), next);
    }

    private void Show(Page next)
    {
        page = next;
        play.Visible = next == Page.Play;
        setup.Visible = next == Page.Setup;
        benchmark.Screen.Visible = next == Page.Benchmark;
        friendPage.Visible = next == Page.Friends || next == Page.Saves || next == Page.Workshop;
        expanded.Visible = next == Page.Preview;
        back.Visible = primary.Visible = status.Visible = next != Page.Setup && next != Page.Preview;
        previewBack.Text = previewOrigin == Page.Play ? "Back to party" : "Back to setup";
        shownPhase = null;
        Update();
    }

    // Keep a failure readable until the player acts or the party moves on.
    private void Alert(string text)
    {
        alert = text;
        alertPhase = ZXParty.State;
    }

    private void ClearAlert()
    {
        if (alert == null) return;
        alert = null;
        shownPhase = null;
    }

    private void Back()
    {
        ClearAlert();
        if (page == Page.Preview) Show(previewOrigin);
        else if (page == Page.Benchmark) Show(benchmark.Origin);
        else if (page == Page.Workshop) Show(Page.Setup);
        else if (page != Page.Play) Show(Page.Play);
        else if (ZXParty.State != Phase.Idle) { ZXParty.Leave(); Show(Page.Play); }
        else { ZXParty.Leave(); Close(); }
    }

    private void Primary()
    {
        if (ZXParty.Recovering || !string.IsNullOrEmpty(ZXParty.RecoveryStatus)) return;
        ClearAlert();
        if (page == Page.Benchmark) { benchmark.Run(); return; }
        if (page == Page.Workshop)
        {
            if (!CanEdit) return;
            if (workshopMaps.Count == 0) { OpenWorkshop(); return; }
            if ((uint)friends.SelectedIndex >= workshopMaps.Count) return;
            var choice = workshopMaps[friends.SelectedIndex];
            try
            {
                var selected = ZXCoopWorkshop.Stage(choice.SteamID, ZXParty.IsHost ? shownMap.Revision + 1 : 1, shownMap.Seed);
                if (!shownMap.IsWorkshop) generated = shownMap;
                draft = selected;
            }
            catch (Exception ex) when (!DXGame.IsDebuggerAttached)
            {
                DXLog.Write("Workshop map selection failed: " + ex);
                status.Text = "Cannot open this Workshop map. Check Steam or choose another.";
                return;
            }
            if (ZXParty.IsHost) ZXParty.Configure(draft);
            Show(Page.Setup);
            return;
        }
        if (page == Page.Saves)
        {
            if (!ZXParty.CanLoad || (uint)friends.SelectedIndex >= saves.Count) return;
            try
            {
                ZXParty.StageSave(saves[friends.SelectedIndex].Path);
                Show(Page.Play);
            }
            catch (Exception ex) when (CoopSave.FileError(ex))
            {
                Show(Page.Play);
                status.Text = "Cannot load save: " + ex.Message;
            }
            return;
        }
        if (page == Page.Friends)
        {
            if (!ZXParty.CanInvite || (uint)friends.SelectedIndex >= ids.Count) return;
            var id = ids[friends.SelectedIndex];
            bool sent = !IsMember(id) && ZXParty.Invite(id);
            Show(Page.Play);
            status.Text = sent ? "Invitation sent." : "Steam could not send the invitation.";
            return;
        }
        switch (ZXParty.State)
        {
            case Phase.Idle: ZXParty.OpenLobby(draft); Show(Page.Play); break;
            case Phase.Hosting:
            case Phase.Connected:
            case Phase.Ready:
                if (StagePreviewReady) ZXParty.Ready();
                Update();
                break;
        }
    }

    private void Configure(ZXMapThemeType? theme = null, int sizeDelta = 0, int daysDelta = 0, int populationDelta = 0,
        int? newSeed = null, int spawnDelta = 0, int distributionDelta = 0)
    {
        if (!CanEdit || shownMap == null || !shownMap.IsWorkshop && (theme == shownMap.Theme || newSeed == shownMap.Seed)) return;
        if (distributionDelta != 0 && (shownMap.IsWorkshop || shownMap.LegacyTerrain)) return;
        ClearAlert();
        var basis = shownMap.IsWorkshop ? generated ?? shownMap : shownMap;
        int Cycle(int index, int delta, int length) => (index + length + delta) % length;
        int sizeIndex = Cycle(basis.SizeIndex, sizeDelta, CoopSetup.Sizes.Length);
        var distribution = CoopSetup.Sizes[sizeIndex] <= 256 ? CoopDistribution.Normal :
            (CoopDistribution)Cycle((int)basis.Distribution, distributionDelta, (int)CoopDistribution.Fixed + 1);
        draft = new CoopSetup(ZXParty.IsHost ? shownMap.Revision + 1 : 1, newSeed ?? basis.Seed, theme ?? basis.Theme,
            sizeIndex, Cycle(basis.DaysIndex, daysDelta, CoopSetup.Days.Length),
            Cycle(basis.PopulationIndex, populationDelta, CoopSetup.Population.Length),
            (CoopSpawn)Cycle((int)basis.Spawn, spawnDelta, (int)CoopSpawn.Clustered + 1),
            distribution: distribution, legacyTerrain: basis.LegacyTerrain);
        if (ZXParty.IsHost) ZXParty.Configure(draft);
        Update();
    }

    private void PickColor(int step)
    {
        ZXParty.CycleColor(step);
        Update();
    }

    private void EditSeed()
    {
        ZXWindowManager.GetWindow11("Map seed", "Enter a signed number from -2147483647 to 2147483647.", shownMap.Seed.ToString(),
            DXEditBoxObject.TypeOfInput.AllCharactersExceptNewLines, 11, text => Configure(newSeed: int.Parse(text)), null,
            text => int.TryParse(text, out int value) && value != int.MinValue);
    }

    private void RequestMap()
    {
        if (shownMap != ZXParty.Setup && ZXParty.State != Phase.Idle) return;
        install?.Request();
        Update();
    }

    private void TogglePreview()
    {
        ZXParty.TogglePreview();
        Update();
    }

    private void InspectMap()
    {
        if (shownMap == null || generation != null || previewAt != 0 || recovering || install?.AvailableLocally == false) return;
        if (previewImage == null)
        {
            previewError = null;
            previewAt = Stopwatch.GetTimestamp();
            Update();
            return;
        }
        previewOrigin = page;
        Show(Page.Preview);
    }

    private void UpdatePreview()
    {
        if (generation?.IsCompleted == true)
        {
            if (generation.IsFaulted)
            {
                DXLog.Write("Map preview failed: " + generation.Exception);
                if (generating == starts && shownMap?.IsWorkshop == true)
                    previewError = generation.Exception.InnerException is System.IO.InvalidDataException reason
                        ? reason.Message : "Cannot load this Workshop level. Choose another map.";
            }
            else if (generating != starts || recovering) generation.Result.Image?.Dispose();
            else
            {
                var (image, cells, blocked) = generation.Result;
                previewError = blocked;
                if (image != null) previewImage = largeMap.Image = terrain.Image = thumbnail.Image = new DXImageBitmap(image);
                if (shownMap.IsWorkshop) summary[0].Text = details[0].Text = size.Text = cells + " × " + cells + " cells";
            }
            generation = null;
            generating = null;
        }
        // Generation uses the global simulation grid. Serialize workers and coalesce rapid edits.
        if (recovering || generation != null || previewAt == 0 || Stopwatch.GetTimestamp() < previewAt) return;
        previewAt = 0;
        var map = shownMap;
        var points = generating = starts;
        var seat = shownSeat;
        generation = Task.Run(() => ZXColonyPreview.Generate(map, points, seat));
    }

    private void BindPins()
    {
        foreach (var (map, pin, seat) in pins)
        {
            // Visible includes the active tab. Prepare the hidden views before they are opened.
            bool occupied = previewImage != null && previewError == null && seat < starts.Length &&
                (!shownSeat.HasValue || shownSeat == seat);
            pin.Visible = occupied;
            if (!occupied) continue;
            var position = starts[seat];
            pin.Center = shownSeat.HasValue ? map.InnerCenter : new PointF(position.X * map.Width, position.Y * map.Height);
            pin.ColorHue = ZXParty.ColorFor(seat);
        }
    }

    private void ReleasePreview()
    {
        largeMap.Image = terrain.Image = thumbnail.Image = null;
        previewImage?.Dispose();
        previewImage = null;
    }

    private void BindMap(CoopSetup map, int players)
    {
        ReleasePreview();
        previewError = null;
        ulong id = recovering ? 0 : map?.WorkshopId ?? 0;
        if ((install?.Id ?? 0) != id)
        {
            install?.Dispose();
            install = id == 0 ? null : new ZXCoopWorkshop.Install(id);
        }
        // The save header, not lobby order, resolves each Steam account's colony.
        // Never render the temporary link index while a save is arriving.
        shownSeat = PreviewSeat;
        awaitingSeat = ZXParty.ReceivingSave;
        starts = map == null || recovering || awaitingSeat || install?.AvailableLocally == false ? null : new PointF[players];
        previewAt = starts == null ? 0 : Stopwatch.GetTimestamp() + Stopwatch.Frequency / 5;
        if (map == null)
        {
            mapName.Text = "Waiting for host";
            foreach (var field in details) field.Text = " ";
            return;
        }
        foreach (var tile in gallery) tile.Value.Visible = !map.IsWorkshop && tile.Key == map.Theme;
        var name = map.WorkshopTitle ?? ZXMapTheme.GetDictionary3()[map.Theme].Name;
        FitName(mapName, name);
        FitName(setupName, name);
        int cells = CoopSetup.Sizes[map.SizeIndex];
        details[0].Text = size.Text = map.IsWorkshop ? "Workshop" : cells + " × " + cells + " cells";
        details[1].Text = days.Text = map.IsWorkshop ? "Custom" : CoopSetup.Days[map.DaysIndex] + " days";
        details[2].Text = population.Text = map.IsWorkshop ? "Map defined" : Difficulty[map.PopulationIndex] + "   " + CoopSetup.Population[map.PopulationIndex] + "%";
        details[3].Text = seed.Text = map.Seed.ToString();
        spawn.Text = map.IsWorkshop ? "Independent" : map.Spawn.ToString();
        density.Text = map.IsWorkshop ? "Map defined" : map.Distribution.ToString();
        densityHint.Text = map.IsWorkshop ? "Workshop maps set their own infected population." :
            cells <= 256 ? "Larger maps unlock Balanced and Fixed density." : map.Distribution switch {
                CoopDistribution.Balanced => "Normal density near colonies, fewer infected farther away.",
                CoopDistribution.Fixed => "A 256 × 256 population spread evenly across this map.",
                _ => "Normal density throughout the map. Larger maps have more infected."
            };
        for (int i = 0; i < details.Length; i++) summary[i].Text = (i == 3 ? "Seed   " : "") + details[i].Text;
        summary[4].Text = "Spawn   " + spawn.Text;
        summary[5].Text = map.IsWorkshop ? " " : "Density   " + density.Text;
    }

    internal void Close()
    {
        DXModalScreen.RemoveModal(window);
        DXGame.Current.Paused = wasPaused;
        benchmark.Cancel();
        ReleasePreview();
        install?.Dispose();
        portraits.Dispose();
        DXLog.Write("Window Hide: Multiplayer");
        closed();
    }

    private bool BindRoster(Phase state, int players)
    {
        byte local = ZXParty.LocalSeat;
        bool membershipChanged = false;
        readyGuests = 0;
        portraits.Refresh();
        for (byte seat = 0; seat < rows.Length; seat++)
        {
            var row = rows[seat];
            bool occupied = seat < players, you = seat == local;
            var id = ZXParty.PlayerId(seat);
            membershipChanged |= id != row.Id;
            row.Id = id;
            row.Key.Visible = occupied && (!shownSeat.HasValue || you) && !awaitingSeat;
            row.Key.Y = (299 + (shownSeat.HasValue ? 0 : seat*70))*ui.Scale;
            row.KeySwatch.ColorHue = row.Swatch.ColorHue = ZXParty.ColorFor(seat);
            row.KeyName.TextRenderer.ColorText = row.Color.TextRenderer.ColorText = ZXColonyPortraits.TextColor(seat);
            row.Swatch.Visible = row.Color.Visible = row.Portrait.Visible = occupied;
            row.Open.Visible = !occupied;
            row.Invite.Visible = canInvite && !occupied;
            row.Color.Text = ZXParty.ColorName(seat);
            string name = occupied ? ZXColonyPortraits.Name(seat) : "Open seat";
            FitName(row.Name, name);
            FitName(row.KeyName, name);
            row.Name.TextRenderer.ColorText = you ? Bright : occupied ? Ivory : Muted;
            row.Name.Y = (357 + seat*105 - (occupied ? 40 : 25))*ui.Scale;
            bool unassigned = state == Phase.Idle || state == Phase.Joining || state == Phase.Connecting;
            bool host = seat == ZXParty.HostSeat;
            row.Role.Text = !occupied ? " " : unassigned && you ? "You" :
                host ? (you ? "Host  ·  You" : "Host") : (you ? "Guest  ·  You" : "Guest");
            row.Role.TextRenderer.ColorText = you ? Bright : Gold;
            row.Host.Visible = host && !unassigned;
            bool ready = occupied && !host && ZXParty.IsReady(seat);
            if (ready) readyGuests++;
            row.Check.Visible = ready;
            row.Readiness.X = (ready ? 788 : 773)*ui.Scale;
            row.Readiness.Text = !occupied || host ? " " : ready ? "Ready" : "Not ready";
            row.Readiness.TextRenderer.ColorText = ready ? Bright : Gold;
        }
        highlight.Y = (306 + local*105)*ui.Scale;
        previousColor.Y = nextColor.Y = (335 + local*105)*ui.Scale;
        seats.Text = players + " of " + rows.Length + " players";
        return membershipChanged;
    }

    internal void Update()
    {
        string error = ZXParty.TakeError();
        if (ZXParty.JoinRequested && generation == null && DXModalScreen.CurrentModalObject == window)
            ZXParty.OpenLobby(draft);
        var state = ZXParty.State;
        if (error != null) Alert(error);
        else if (state != alertPhase && state != Phase.Idle) ClearAlert();
        bool host = ZXParty.IsHost, idle = state == Phase.Idle;
        var map = idle ? draft : ZXParty.Setup;
        benchmark.Poll(generation != null || previewAt != 0);
        int players = ZXParty.PlayerCount;
        bool viewChanged = shownSeat != PreviewSeat || awaitingSeat != ZXParty.ReceivingSave;
        bool rosterChanged = viewChanged || shownRevision != ZXParty.RosterRevision || shownPlayers != players;
        bool recoveryChanged = recovering != ZXParty.Recovering || recoveryStatus != ZXParty.RecoveryStatus;
        recovering = ZXParty.Recovering;
        recoveryStatus = ZXParty.RecoveryStatus;
        bool installationChanged = install?.Poll() == true;
        bool due = generation == null && previewAt != 0 && Stopwatch.GetTimestamp() >= previewAt;
        if (!recoveryChanged && !installationChanged && shownPhase == state && invitation == ZXParty.InvitedBy && !rosterChanged && shownMap == map && shownColors == ZXParty.Colors &&
            canInvite == ZXParty.CanInvite && pickingColor == ZXParty.PickingColor && error == null && !due && generation?.IsCompleted != true) return;
        if (page == Page.Friends && !ZXParty.CanInvite || page == Page.Saves && !ZXParty.CanLoad ||
            page == Page.Workshop && (!CanEdit || map == null) || recovering && page != Page.Play ||
            (page == Page.Setup || page == Page.Preview || page == Page.Benchmark) && map == null)
        {
            Show(Page.Play);
            return;
        }
        if (viewChanged || recoveryChanged || installationChanged || shownPlayers != players || shownMap != map && shownMap?.SameMap(map) != true)
            BindMap(map, players);
        shownMap = map;
        UpdatePreview();
        BindPins();
        bool busy = generation != null || previewAt != 0;
        bool refreshRoster = rosterChanged || shownPhase != state || shownColors != ZXParty.Colors || canInvite != ZXParty.CanInvite;
        shownPhase = state;
        invitation = ZXParty.InvitedBy;
        shownRevision = ZXParty.RosterRevision;
        shownPlayers = players;
        shownColors = ZXParty.Colors;
        canInvite = ZXParty.CanInvite;
        pickingColor = ZXParty.PickingColor;
        bool membershipChanged = refreshRoster && BindRoster(state, players);
        if (page == Page.Saves && (membershipChanged || saves.Count > 0 &&
            CoopSeats.Match(saves[0].Owners, ZXParty.SteamRoster()) == null))
        {
            Alert("Party changed. Open Load game again to see matching saves.");
            Show(Page.Play);
            return;
        }
        if (page == Page.Friends && membershipChanged && !LoadFriends())
        {
            Show(Page.Play);
            if (alert == null) status.Text = "No other Steam friends are online.";
            return;
        }
        previousColor.Enabled = nextColor.Enabled = ZXParty.CanPickColor;
        var resume = ZXParty.Resume?.Header;
        previousColor.Visible = nextColor.Visible = resume == null && !ZXParty.ReceivingSave;
        loadGame.Visible = loadGame.Enabled = ZXParty.CanLoad;
        loadGame.Text = resume == null ? "Load game" : "New game";
        bool workshop = map?.IsWorkshop == true;
        startInfo.Text = map == null ? " " : (workshop ? "Steam Workshop  ·  " + map.WorkshopId :
            "Spawn: " + map.Spawn + "   ·   Density: " + map.Distribution) +
            (resume == null ? "" : "     ·     " + (resume.Automatic ? "Autosave" : "Saved game") + "     ·     " + resume.Time);
        bool editable = CanEdit && !recovering;
        title.Text = page switch {
            Page.Setup => "Game setup", Page.Friends => "Invite a friend", Page.Saves => "Load multiplayer game",
            Page.Workshop => "Steam Workshop",
            Page.Benchmark => "PC benchmark",
            Page.Preview => workshop ? Fit(title.TextRenderer, title.Width, map.WorkshopTitle) : ZXMapTheme.GetDictionary3()[map.Theme].Name,
            _ => "Multiplayer"
        };
        (string message, string action) = state switch
        {
            Phase.Idle when invitation != null => ("Invitation from " + Fit(status.TextRenderer, 395 * ui.Scale, invitation), "Join party"),
            Phase.Idle => ("Create a party to play solo or invite up to three friends.", "Create party"),
            Phase.Creating => ("Creating a private party…", null),
            Phase.Joining => ("Joining the Steam party…", null),
            Phase.Hosting when resume != null => ("Your previous colony is ready.", "Resume game"),
            Phase.Hosting => ("Start alone or invite friends from the open seats.", "Start solo"),
            Phase.Connecting => ("Connecting to the party…", null),
            Phase.Connected when host => ("Guests ready: " + readyGuests + " of " + (players - 1) + ". Waiting for confirmation.", null),
            Phase.Connected when pickingColor => ("Confirming your colony color…", null),
            Phase.Connected when ZXParty.ReceivingSave => ("Receiving the host’s save…", null),
            Phase.Connected when resume != null => ("Your Steam account is matched to your original colony.", "Ready"),
            Phase.Ready when host && resume != null => ("All " + players + " colonies matched.", "Resume game"),
            Phase.Connected when map != null => ("Review the map and choose your colony color.", "Ready"),
            Phase.Ready when host => ("All " + players + " players are ready.", "Start game"),
            Phase.Ready => ("You’re ready. Waiting for the host to start.", null),
            _ => ("Synchronizing map settings…", null)
        };
        string notice = previewError ?? install?.Message;
        mapNotice.Text = setupNotice.Text = previewImage == null ? notice ?? " " : " ";
        if (page == Page.Friends) (message, action) = ("Select an online friend.", "Send invite");
        else if (page == Page.Saves) (message, action) = ("Only saves for this exact Steam party are listed.", "Load game");
        else if (page == Page.Workshop) (message, action) = workshopMaps.Count == 0
            ? ("No installed Workshop levels. Subscribe in Steam first.", "Refresh")
            : ("Choose an installed survival map.", "Select map");
        else if (map != null && (previewImage == null || previewError != null))
            message = notice ?? (busy ? (workshop ? "Checking the installed Workshop map…" : "Generating a " + players + "-player map…")
                : "Map preview failed. Retry or choose another seed.");
        bool restoring = recovering || !string.IsNullOrEmpty(recoveryStatus);
        bool allReady = !restoring && page == Page.Play && ZXParty.CanStart && alert == null && StagePreviewReady;
        readyMark.Visible = allReady && players > 1;
        status.TextRenderer.ColorText = alert != null || previewError != null && page == Page.Play ? Warning : allReady ? Bright : Cream;
        status.Text = !string.IsNullOrEmpty(recoveryStatus) ? recoveryStatus : alert ?? message;
        back.Text = page == Page.Workshop ? "Back to setup" : page != Page.Play ? "Back to party" : idle ? "Main menu" : "Leave party";
        back.Enabled = generation == null || page != Page.Play;
        primary.Text = restoring ? "Rejoining…" : action ?? (host && state == Phase.Connected ? "Start game" : "Waiting");
        primary.Enabled = !restoring && action != null && page is not (Page.Preview or Page.Setup) &&
            (page != Page.Play || idle || StagePreviewReady && (!host || ZXParty.CanStart));
        primary.Symbol.Visible = page == Page.Play && (idle || host && (ZXParty.CanStart || state == Phase.Connected));
        primary.Symbol.Image = Art(idle ? "Allies" : "Ready");
        primary.Caption.X = (primary.Symbol.Visible ? 72 : 46)*ui.Scale;
        setupTab.Enabled = map != null && !restoring;
        setupTab.Text = editable ? "Game setup" : "Map settings";
        partyPreview.Enabled = setupPreview.Enabled = ZXParty.CanSetPreview && !restoring && map != null;
        partyPreview.Text = setupPreview.Text = shownSeat.HasValue ? "Preview: My spawn" : "Preview: Full map";
        fogCaption.Visible = shownSeat.HasValue;
        workshopPicker.Visible = editable;
        workshopPicker.Enabled = editable && generation == null;
        useGenerator.Visible = useGenerator.Enabled = workshop && editable;
        roll.Visible = editSeed.Visible = !workshop;
        roll.Enabled = editSeed.Enabled = editable && !workshop;
        foreach (var button in editors)
        {
            bool biome = button.Shortcut != DXKeys.None;
            button.Visible = biome || !workshop;
            button.Enabled = editable && (biome || !workshop);
        }
        previousDensity.Enabled = nextDensity.Enabled = editable && !workshop && map != null && !map.LegacyTerrain &&
            CoopSetup.Sizes[map.SizeIndex] > 256;
        bool missing = install?.AvailableLocally == false;
        installMap.Visible = missing;
        installMap.Enabled = !restoring && install?.Action != null;
        installMap.Text = install?.Action ?? "Steam…";
        viewMap.Visible = !missing && (previewImage != null || previewError == null);
        viewMap.Text = previewImage != null ? "Enlarge map" : busy ? (workshop ? "Checking…" : "Generating…") : "Retry preview";
        viewMap.Enabled = terrain.Enabled = thumbnail.Enabled = !restoring && !awaitingSeat && map != null && !busy && !missing &&
            (previewImage != null || previewError == null);
        hint.Text = previewError ?? (previewImage == null ? message : resume != null ? "Map settings are locked for a saved game." :
            workshop ? "Verified Steam Workshop map. Each player has a separate Command Center." :
            map.Spawn switch {
                CoopSpawn.Balanced => "Natural clearings with wood and stone in reach of every Command Center.",
                CoopSpawn.Random => "Natural clearings. Nearby resources depend entirely on the map.",
                CoopSpawn.Clustered => "Neighboring Command Centers in one clearing, each with wood and stone.",
                _ => "Evenly spaced clearings with matching starting resources."
            });
        benchmark.Bind(map, players, restoring, resume != null);
    }

    private void OpenWorkshop()
    {
        if (!CanEdit) return;
        workshopMaps = ZXSteam.GetList29();
        friends.DeleteAllRows();
        ids.Clear();
        var renderer = ZXWindowManager.GetRenderer47();
        int selection = 0;
        for (int i = 0; i < workshopMaps.Count; i++)
        {
            var info = workshopMaps[i];
            info.PreviewImage?.Dispose();
            info.PreviewImage = null;
            string text = ZXCoopWorkshop.Title(info) + "    ·    " + info.Author + "    ·    " + info.SteamID;
            friends.AddRow(renderer.CreateObject(Fit(renderer, 955 * ui.Scale, text), MiddleCenter));
            if (shownMap.WorkshopId == info.SteamID) selection = i;
        }
        friends.SelectedIndex = workshopMaps.Count == 0 ? -1 : selection;
        friends.Update();
        Show(Page.Workshop);
    }

    private void OpenSaves()
    {
        if (!ZXParty.CanLoad) return;
        ClearAlert();
        if (ZXParty.Resume != null) { ZXParty.NewGame(); Update(); return; }
        try { saves = CoopSave.Find(ZXParty.SaveDirectory, ZXParty.SteamRoster()); }
        catch (Exception ex) when (CoopSave.FileError(ex)) { status.Text = "Cannot list saves: " + ex.Message; return; }
        if (saves.Count == 0)
        {
            status.Text = "No saves for this party. Invite the original Steam players first.";
            return;
        }
        ids.Clear();
        friends.DeleteAllRows();
        var renderer = ZXWindowManager.GetRenderer47();
        foreach (var save in saves)
        {
            var map = save.Setup;
            string name = map.IsWorkshop ? $"Workshop  ·  {map.WorkshopTitle}  ·  {map.WorkshopId}" :
                $"{ZXMapTheme.GetDictionary3()[map.Theme].Name}   ·   {CoopSetup.Sizes[map.SizeIndex]}   ·   {map.Spawn} spawn   ·   {map.Distribution} density";
            string text = $"{save.Utc.ToLocalTime():yyyy-MM-dd  HH:mm}    ·    {save.Time}    ·    {name}" +
                (save.Automatic ? "    ·    Autosave" : "");
            friends.AddRow(renderer.CreateObject(Fit(renderer, 955 * ui.Scale, text), MiddleCenter));
        }
        friends.SelectedIndex = 0;
        friends.Update();
        Show(Page.Saves);
    }

    private void Invite()
    {
        if (!ZXParty.CanInvite) return;
        if (SteamUtils.IsOverlayEnabled()) { ZXParty.OpenInviteDialog(); return; }
        if (!LoadFriends()) { status.Text = "No other Steam friends are online."; return; }
        Show(Page.Friends);
    }

    private static bool IsMember(CSteamID id)
    {
        for (byte seat = 0; seat < ZXParty.PlayerCount; seat++)
            if (ZXParty.PlayerId(seat) == id) return true;
        return false;
    }

    private bool LoadFriends()
    {
        var selectedId = (uint)friends.SelectedIndex < ids.Count ? ids[friends.SelectedIndex] : CSteamID.Nil;
        ids.Clear();
        friends.DeleteAllRows();
        const EFriendFlags flags = EFriendFlags.k_EFriendFlagImmediate;
        int count = SteamFriends.GetFriendCount(flags);
        var renderer = ZXWindowManager.GetRenderer47();
        int selection = selectedId == CSteamID.Nil ? 0 : -1;
        for (int i = 0; i < count; ++i)
        {
            var id = SteamFriends.GetFriendByIndex(i, flags);
            if (IsMember(id) || SteamFriends.GetFriendPersonaState(id) == EPersonaState.k_EPersonaStateOffline) continue;
            if (id == selectedId) selection = ids.Count;
            ids.Add(id);
            string name = Fit(renderer, 955 * ui.Scale, SteamFriends.GetFriendPersonaName(id));
            friends.AddRow(renderer.CreateObject(name, ContentAlignment.MiddleCenter));
        }
        if (ids.Count == 0) return false;
        friends.SelectedIndex = selection;
        friends.Update();
        return true;
    }
}
