using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using TABMP.Game;
using TABMP.MP;
using TABMP.Net;

namespace TABMP;

public sealed class Boot : MarshalByRefObject
{
	private static bool _harness;

	private static Assembly _game;

	private static Mutex _logMutex;

	public static bool HarnessInstalled => _harness;

	[DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
	private static extern bool SetDllDirectory(string path);

	public int Run(string gameDir, string modDir, string configText)
	{
		Config config = (Config.Current = Config.Deserialize(configText));
		Directory.SetCurrentDirectory(gameDir);
		SetDllDirectory(gameDir);
		config.ModDir = modDir;
		bool flag = config.Engine == "rebuilt" && !File.Exists(Path.Combine(modDir, "DXVision.Rebuilt.dll"));
		if (flag)
		{
			config.Engine = "woven";
		}
		string text = ((config.Mode == Mode.Off) ? "" : (config.Mode.ToString().ToLowerInvariant() + "_")) + config.Engine + (string.IsNullOrEmpty(config.Instance) ? "" : ("_" + config.Instance));
		if (config.Mode == Mode.Menu)
		{
			try
			{
				_logMutex = new Mutex(initiallyOwned: true, "TABMP_log_" + text, out var createdNew);
				if (!createdNew)
				{
					text = text.Replace("menu_", "menu2_");
				}
			}
			catch
			{
			}
		}
		Log.Init(LogDir.File(modDir, "TABMP_" + text + ".log"));
		Log.Info(("TABMP " + TABMP.ModInfo.Version + ": ") + config.Describe() + ((config.Mode == Mode.Replay) ? (" of " + config.Recording) : ""));
		if (flag)
		{
			Log.Info("DXVision.Rebuilt.dll isn't in the mod folder - using the woven engine");
		}
		Log.Info("Game folder: " + gameDir);
		Log.Info("Mod folder:  " + modDir);
		Diag.LogEnvironment();
		string text2 = Path.Combine(gameDir, "TheyAreBillions.exe");
		string text3 = Diag.Md5(File.ReadAllBytes(text2));
		GameBuild gameBuild = ModInfo.BuildFor(text3);
		Log.Info("TheyAreBillions.exe md5 " + text3 + ((gameBuild != null) ? (" (" + gameBuild.Name + " build)") : (" - NOT a build the mod knows (" + ModInfo.SupportedList + ")")));
		if (gameBuild == null)
		{
			MessageBox.Show("This TheyAreBillions.exe is not a build the mod is made for (" + ModInfo.SupportedList + ", 64-bit).\n\nmd5: " + text3, "TABMP", MessageBoxButtons.OK, MessageBoxIcon.Hand);
			return 1;
		}
		ModInfo.Build = gameBuild;
		if (config.Engine == "rebuilt" && gameBuild.Id != "gog")
		{
			config.Engine = "woven";
			Log.Info("The rebuilt engine is the GOG one - using the woven engine for the " + gameBuild.Name + " build");
		}
		if (gameBuild.IsSteam && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SteamAppId")))
		{
			Environment.SetEnvironmentVariable("SteamAppId", "644930");
			Environment.SetEnvironmentVariable("SteamGameId", "644930");
			Log.Info("Steam build: SteamAppId set to 644930 for the Steam API");
		}
		try
		{
			Diag.WatchAssemblyLoads();
			Assembly game = Assembly.LoadFrom(text2);
			Embedded.Install(game, config.Engine, modDir);
			Diag.Start(config, modDir, text);
			if (config.Affinity != 0L && config.Mode != Mode.Replay)
			{
				ApplyAffinity(config.Affinity);
			}
			if (config.Mode == Mode.Menu)
			{
				InstallMenu(game);
			}
			else if (config.Mode != 0)
			{
				InstallHarness(game, config);
			}
		}
		catch (Exception ex)
		{
			Log.Error("Startup failed", ex);
			MessageBox.Show("TABMP failed to start:\n\n" + ex, "TABMP", MessageBoxButtons.OK, MessageBoxIcon.Hand);
			return 1;
		}
		AppDomain.CurrentDomain.ProcessExit += delegate
		{
			try
			{
				Upnp.Close();
			}
			catch
			{
			}
			ShutdownHarness("process exit");
			Diag.Shutdown("process exit");
		};
		AppDomain.CurrentDomain.UnhandledException += delegate(object s, UnhandledExceptionEventArgs e)
		{
			Log.Error("Unhandled exception: " + e.ExceptionObject);
			Diag.Shutdown("unhandled exception");
		};
		Log.Info("Starting the game");
		try
		{
			return AppDomain.CurrentDomain.ExecuteAssembly(text2, new string[0]);
		}
		finally
		{
			ShutdownHarness("game exited");
			Diag.Shutdown("game exited");
			Log.Info("Game exited");
		}
	}

	[MethodImpl(MethodImplOptions.NoInlining)]
	private static void ShutdownHarness(string why)
	{
		if (_harness)
		{
			ShutdownHarnessCore(why);
		}
	}

	[MethodImpl(MethodImplOptions.NoInlining)]
	private static void ShutdownHarnessCore(string why)
	{
		try
		{
			Session.Instance?.Shutdown(why);
		}
		catch (Exception e)
		{
			Log.Error("Shutdown", e);
		}
	}

	private static int CountBits(long v)
	{
		int num = 0;
		while (v != 0L)
		{
			num += (int)(v & 1);
			v >>= 1;
		}
		return num;
	}

	[MethodImpl(MethodImplOptions.NoInlining)]
	public static void ApplyAffinity(long mask)
	{
		try
		{
			Process.GetCurrentProcess().ProcessorAffinity = (IntPtr)mask;
			Log.Info($"CPU affinity set to 0x{mask:X} ({CountBits(mask)} cores)");
		}
		catch (Exception ex)
		{
			Log.Warn("CPU affinity: " + ex.Message);
		}
	}

	[MethodImpl(MethodImplOptions.NoInlining)]
	private static void InstallMenu(Assembly game)
	{
		_game = game;
		G.Init(game);
		TABMP.MP.MainMenu.Install();
	}

	[MethodImpl(MethodImplOptions.NoInlining)]
	public static bool InstallHarnessLate(Config cfg, out string why)
	{
		why = null;
		if (_harness)
		{
			why = "already installed";
			return false;
		}
		if (_game == null)
		{
			why = "not in the menu mode";
			return false;
		}
		try
		{
			Config.Current = cfg;
			Log.Info("Main menu: installing the multiplayer harness in the running game - " + cfg.Describe());
			Hud.Init();
			Patches.Install();
			new Session(cfg);
			Session.MenuShown = true;
			_harness = true;
			return true;
		}
		catch (Exception ex)
		{
			Log.Error("Main menu: installing the harness failed", ex);
			why = ex.Message;
			return false;
		}
	}

	private static void InstallHarness(Assembly game, Config cfg)
	{
		G.Init(game);
		Hud.Init();
		Patches.Install();
		new Session(cfg);
		if (cfg.Mode == Mode.Host || cfg.Mode == Mode.Join)
		{
			TABMP.MP.MainMenu.Install();
		}
		_harness = true;
	}
}
