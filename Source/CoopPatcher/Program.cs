using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows.Forms;
using Microsoft.Win32;

namespace CoopPatcher;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length == 0)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new PatcherWindow());
            return 0;
        }
        if (args.Length != 2)
        {
            Console.Error.WriteLine("Usage: TAB Co-op Patcher.exe --install|--verify|--uninstall <game folder>");
            return 2;
        }
        try
        {
            var game = new Installation(args[1]);
            switch (args[0])
            {
                case "--install": game.Install(); break;
                case "--verify": game.Verify(); break;
                case "--uninstall": game.Remove(); break;
                default: Console.Error.WriteLine("Use --install, --verify or --uninstall."); return 2;
            }
            if (args[0] == "--install" && game.LegacyInstalled)
                Console.WriteLine("The running side-by-side copy was left intact. Run Update / repair after closing it to remove it.");
            Console.WriteLine("OK: " + args[0] + " " + args[1]);
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }
}

internal sealed class PatcherWindow : Form
{
    private readonly TextBox path = new TextBox { ReadOnly = true, Dock = DockStyle.Fill, Anchor = AnchorStyles.Left | AnchorStyles.Right };
    private readonly Label status = new Label { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft };
    private readonly Button install = new Button { AutoSize = true };
    private readonly Button remove = new Button { Text = "Uninstall", AutoSize = true };
    private readonly Button play = new Button { Text = "Play co-op", AutoSize = true };

    private static IEnumerable<string> SteamFolders()
    {
        yield return AppDomain.CurrentDomain.BaseDirectory;
        yield return Environment.CurrentDirectory;
        const string key = @"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Steam App 644930";
        if (Registry.GetValue(key, "InstallLocation", null) is string registered) yield return registered;
        string steam = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath", null) as string
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Steam");
        const string relative = @"steamapps\common\They Are Billions";
        yield return Path.Combine(steam, relative);
        string libraries = Path.Combine(steam, "steamapps", "libraryfolders.vdf");
        if (!File.Exists(libraries)) yield break;
        foreach (string line in File.ReadLines(libraries))
        {
            var match = Regex.Match(line, "^\\s*\"path\"\\s*\"([^\"]+)\"", RegexOptions.IgnoreCase);
            if (match.Success) yield return Path.Combine(match.Groups[1].Value.Replace(@"\\", @"\"), relative);
        }
    }

    internal PatcherWindow()
    {
        Text = "They Are Billions  /  Co-op Patcher";
        Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        Font = new Font("Segoe UI", 10);
        AutoScaleMode = AutoScaleMode.Dpi;
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        ClientSize = new Size(610, 290);
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(18), ColumnCount = 2, RowCount = 6 };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        foreach (int height in new[] { 39, 47, 25, 38, 63, 42 }) layout.RowStyles.Add(new RowStyle(SizeType.Absolute, height));
        Controls.Add(layout);
        void Row(Control control, int row)
        {
            layout.Controls.Add(control, 0, row);
            layout.SetColumnSpan(control, 2);
        }
        Row(new Label { Text = "Install DX11 co-op", Font = new Font(Font.FontFamily, 16, FontStyle.Bold), Dock = DockStyle.Fill }, 0);
        Row(new Label { Text = "Steam Play opens the patched game with Multiplayer on the title screen.\nOriginal EXE and runtime: " + Installation.BackupFolder + ". Saves stay separate.", Dock = DockStyle.Fill }, 1);
        Row(new Label { Text = "Game folder", Dock = DockStyle.Fill }, 2);
        layout.Controls.Add(path, 0, 3);
        var browse = new Button { Text = "Browse…", AutoSize = true };
        layout.Controls.Add(browse, 1, 3);
        Row(status, 4);
        var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft, WrapContents = false };
        actions.Controls.AddRange(new Control[] { play, install, remove });
        Row(actions, 5);
        browse.Click += (_, _) =>
        {
            // Antivirus can quarantine the EXE. The data file still identifies the folder.
            using var picker = new OpenFileDialog { Title = "Select the main Steam game executable", Filter = "They Are Billions|" + Installation.Game + ";ZXGame.dxprj",
                InitialDirectory = path.Text, RestoreDirectory = true, CheckFileExists = true };
            if (picker.ShowDialog(this) == DialogResult.OK) SelectFolder(Path.GetDirectoryName(picker.FileName));
        };
        install.Click += (_, _) => Run(game => game.Install(), "Installed and verified. Press Play in Steam, then Multiplayer. Uninstall restores the original files.");
        remove.Click += (_, _) =>
        {
            if (MessageBox.Show(this, "Remove co-op and return Steam to the original game? Your co-op settings and saves will remain.", Text,
                MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) == DialogResult.Yes)
                Run(game => game.Remove(), "Co-op removed. Steam now starts the original game. Your profiles are unchanged.");
        };
        play.Click += (_, _) => Run(game => { game.Play(); Close(); }, null);
        string detected = null;
        try
        {
            detected = SteamFolders().FirstOrDefault(p => File.Exists(Path.Combine(p, "ZXGame.dxprj")) &&
                (File.Exists(Path.Combine(p, Installation.Game)) || Directory.Exists(Path.Combine(p, Installation.BackupFolder))));
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is System.Security.SecurityException) { /* Manual selection remains available. */ }
        SelectFolder(detected);
    }

    private void SelectFolder(string directory)
    {
        path.Text = directory;
        play.Enabled = remove.Enabled = install.Enabled = false;
        install.Text = "Install";
        status.Text = "Browse to the main TheyAreBillions.exe in your Steam library.";
        if (string.IsNullOrEmpty(directory)) return;
        try
        {
            var game = new Installation(directory);
            remove.Enabled = game.Installed || game.LegacyInstalled;
            install.Text = game.Installed ? "Update / repair" : "Install for Steam";
            var build = game.CheckGame();
            install.Enabled = true;
            if (game.Installed) game.VerifyInstalledFiles(build);
            play.Enabled = game.Installed;
            status.Text = game.Installed ? "Game and backup verified. Use Play in Steam, then Multiplayer." :
                game.LegacyInstalled ? "Side-by-side build detected. Install for Steam to replace it and back up the original game." :
                "Compatible game found. Install replaces TheyAreBillions.exe after backing it up.";
        }
        catch (Exception ex) { status.Text = ex.Message; }
        AcceptButton = play.Enabled ? play : install;
    }

    private void Run(Action<Installation> action, string success)
    {
        try
        {
            UseWaitCursor = true;
            action(new Installation(path.Text));
            if (success == null) return;
            SelectFolder(path.Text);
            status.Text = new Installation(path.Text).LegacyInstalled
                ? "Steam now starts co-op. The old copy is in use. Run Update / repair after it closes to remove it."
                : success;
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning); }
        finally { if (!IsDisposed) UseWaitCursor = false; }
    }
}
