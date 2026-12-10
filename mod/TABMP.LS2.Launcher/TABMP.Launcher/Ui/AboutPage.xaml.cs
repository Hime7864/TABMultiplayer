using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace TABMP.Launcher.Ui;

/// <summary>A row of the install check.</summary>
public sealed class InstallRow
{
	public string Key { get; set; }

	public string Value { get; set; }

	public string Glyph { get; set; }

	public Brush Color { get; set; }
}

/// <summary>The About page: version, project links, the install check (<see cref="MainForm"/>'s About / install page) and credits.</summary>
internal partial class AboutPage : UserControl, IPage
{
	private const string GitHubUrl = "https://github.com/" + Updater.Repo;

	private readonly LauncherWindow _w;

	private UiContext Ctx => _w.Ctx;

	public AboutPage(LauncherWindow w)
	{
		_w = w;
		InitializeComponent();
		Logo.Source = w.Logo.Source;
		Product.Text = ModInfo.ProductName;
		VersionLine.Text = "TABMP " + ModInfo.Version + "  ·  network protocol 10";
		Bind();
	}

	public void Bind()
	{
		List<InstallRow> rows = new List<InstallRow>();
		string exe = Path.Combine(Ctx.GameDir ?? "", "TheyAreBillions.exe");
		bool exeFound = File.Exists(exe);
		Row("Game version", exeFound ? Ctx.GameVersion() : "TheyAreBillions.exe not found", exeFound);
		GameFolder.Describe(Ctx.GameDir, out bool supported);
		string md5 = GameFolder.Md5(Ctx.GameDir);
		Row("Game fingerprint", md5 == null ? "?" : md5.Substring(0, 12) + "...  (must match the other players')", md5 != null && supported);
		Row("TABMP", ModInfo.Version + ", network protocol 10", true);
		foreach (string f in new[] { "TABMP.Multiplayer.dll", "0Harmony.dll", "Mono.Cecil.dll" })
		{
			string path = Path.Combine(Ctx.ModDir, f);
			string v = "missing";
			if (File.Exists(path))
			{
				try
				{
					using MD5 m = MD5.Create();
					v = "ok  (" + string.Concat(m.ComputeHash(File.ReadAllBytes(path)).Take(6).Select(b => b.ToString("x2"))) + "...)";
				}
				catch
				{
					v = "unreadable";
				}
			}
			Row(f, v, v.StartsWith("ok"));
		}
		Row("Game folder", Ctx.GameDir, supported);
		Row("TABMP folder", Ctx.ModDir, true);
		Rows.ItemsSource = rows;

		void Row(string k, string v, bool good)
		{
			rows.Add(new InstallRow { Key = k, Value = v, Glyph = good ? "\uE73E" : "\uE711", Color = good ? Fx.Text : Fx.Bad });
		}
	}

	public void OnShown()
	{
	}

	private void Open(string url)
	{
		try
		{
			Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
		}
		catch (Exception ex)
		{
			_w.Toast("Couldn't open " + url + ": " + ex.Message, ToastKind.Error);
		}
	}

	private void GitHub_Click(object sender, RoutedEventArgs e) => Open(GitHubUrl);

	private void Releases_Click(object sender, RoutedEventArgs e) => Open(GitHubUrl + "/releases");
}
