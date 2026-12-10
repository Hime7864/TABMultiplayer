using System;
using System.Windows;
using System.Windows.Threading;

namespace TABMP.Launcher.Ui;

/// <summary>Shows the WPF launcher window from <see cref="Program"/> (on its STA thread) and returns the choice.</summary>
internal static class LauncherUi
{
	public sealed class Choice
	{
		/// <summary>The config to start the game with (null: closed without starting).</summary>
		public Config Config;

		public string GameDir;

		/// <summary>Started for a Steam party (the config holds the tunnel's address and password: not to be saved).</summary>
		public bool SteamParty;
	}

	/// <summary>
	/// The one WPF Application of the process (there can only be one per AppDomain), with the launcher's styles. It
	/// never shuts down by itself: after the window closes the game runs on this thread.
	/// </summary>
	private static void EnsureApplication()
	{
		if (Application.Current != null)
		{
			return;
		}
		Application app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
		app.Resources.MergedDictionaries.Add(new Styles());
		app.DispatcherUnhandledException += delegate(object sender, DispatcherUnhandledExceptionEventArgs e)
		{
			LauncherLog.Error("Error in the launcher window", e.Exception);
			System.Windows.Forms.MessageBox.Show("TABMP hit an error:\n\n" + e.Exception.Message + "\n\nDetails are in " + (LauncherLog.FilePath ?? "(no log could be written)") + ".", "TABMP", System.Windows.Forms.MessageBoxButtons.OK, System.Windows.Forms.MessageBoxIcon.Exclamation);
			e.Handled = true;
		};
	}

	/// <summary>Shows the launcher window until it closes (a dispatcher frame, so the window can hide while the classic launcher is open).</summary>
	public static Choice Run(Config cfg, string modDir, string gameDir)
	{
		EnsureApplication();
		UiContext ctx = new UiContext(cfg, modDir, gameDir);
		LauncherWindow w = new LauncherWindow(ctx);
		DispatcherFrame frame = new DispatcherFrame();
		w.Closed += delegate
		{
			frame.Continue = false;
		};
		w.Show();
		w.Activate();
		Dispatcher.PushFrame(frame);
		return new Choice { Config = w.Result, GameDir = w.GameDir, SteamParty = w.SteamPartyLaunch };
	}
}
