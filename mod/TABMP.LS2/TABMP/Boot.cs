using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using TABMP.Game;
using TABMP.MP;
using TABMP.Net;

namespace TABMP;

/// <summary>
/// Entry point of the mod inside the game process. The launcher creates an AppDomain in the game folder, makes a
/// <see cref="Boot"/> there (hence MarshalByRefObject) and calls <see cref="Run"/>, which installs the engine,
/// the patches and the multiplayer session and then runs TheyAreBillions.exe in the same AppDomain.
/// </summary>
public sealed class Boot : MarshalByRefObject
{
	/// <summary>True once the lockstep harness (patches + <see cref="Session"/>) is installed.</summary>
	private static bool _harness;

	[DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
	// Native DLLs (Steam API, physics) are looked up in the game folder, not the launcher's.
	private static extern bool SetDllDirectory(string path);

	/// <summary>
	/// Starts the game with the mod. Returns the game's exit code, or 1 if the mod couldn't start.
	/// </summary>
	/// <param name="gameDir">The folder of TheyAreBillions.exe.</param>
	/// <param name="modDir">The mod's folder (logs, runs, engine files).</param>
	/// <param name="configText">The launcher's <see cref="Config"/>, serialized.</param>
	public int Run(string gameDir, string modDir, string configText)
	{
		Config config = (Config.Current = Config.Deserialize(configText));
		Directory.SetCurrentDirectory(gameDir);
		SetDllDirectory(gameDir);
		config.ModDir = modDir;
		// the launcher's map preview: no window, no sound
		if (!string.IsNullOrEmpty(config.MapPreview))
		{
			TABMP.MP.MapPreview.Headless();
		}
		// The rebuilt engine is private and isn't in tester builds: fall back to the woven one.
		bool flag = config.Engine == "rebuilt" && !File.Exists(Path.Combine(modDir, "DXVision.Rebuilt.dll"));
		if (flag)
		{
			config.Engine = "woven";
		}
		// The log name tells the role apart: e.g. "host_woven", "join_woven_live".
		string text = ((config.Mode == Mode.Off) ? "" : (config.Mode.ToString().ToLowerInvariant() + "_")) + config.Engine + (string.IsNullOrEmpty(config.Instance) ? "" : ("_" + config.Instance));
		// The black box first, so it holds every log line (a map preview, killed when the player picks another, has none).
		if (string.IsNullOrEmpty(config.MapPreview))
		{
			Blackbox.Open(LogDir.Of(modDir), text);
		}
		Log.Init(LogDir.File(modDir, "TABMP_" + text + ".log"));
		Log.Info(("TABMP " + TABMP.ModInfo.Version + ": ") + config.Describe() + ((config.Mode == Mode.Replay) ? (" of " + config.Recording) : ""));
		// The RPC log (co-op messages and commands): its dumps, and with --net-log its file, are named after the role.
		NetLog.Start(modDir, ((config.Mode == Mode.Off) ? "game" : config.Mode.ToString().ToLowerInvariant()) + (string.IsNullOrEmpty(config.Instance) ? "" : ("_" + config.Instance)), config.NetLogVerbose);
		if (flag)
		{
			Log.Info("DXVision.Rebuilt.dll isn't in the mod folder - using the woven engine");
		}
		Log.Info("Game folder: " + gameDir);
		Log.Info("Mod folder:  " + modDir);
		Diag.LogEnvironment();
		Log.Info("CPU: " + Hardware.Text);
		// .NET's Math gives the same bits on every processor from here on; the fingerprint is compared between players.
		FloatMath.Init();
		string text2 = Path.Combine(gameDir, "TheyAreBillions.exe");
		string text3 = Diag.Md5(File.ReadAllBytes(text2));
		// Only known game builds (GOG / Steam, by md5) are supported: the name maps for the obfuscated code are per build.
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
		// Started outside Steam, the Steam API needs the app id to attach to the running Steam client.
		if (gameBuild.IsSteam && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SteamAppId")))
		{
			Environment.SetEnvironmentVariable("SteamAppId", "644930");
			Environment.SetEnvironmentVariable("SteamGameId", "644930");
			Log.Info("Steam build: SteamAppId set to 644930 for the Steam API");
		}
		// The Steam physics DLL checksums the program it runs in - here the launcher - and sabotages the physics when it
		// doesn't match the genuine exe: show it TheyAreBillions.exe instead, before the engine first creates a world.
		if (gameBuild.IsSteam)
		{
			SteamPhysicsPath.Init(gameDir, config.SteamPhysicsPath);
		}
		try
		{
			Diag.WatchAssemblyLoads();
			Assembly game = Assembly.LoadFrom(text2);
			// Swaps in the chosen DXVision engine (woven or rebuilt) before the game's code first touches it.
			Embedded.Install(game, config.Engine, modDir);
			InstallMod(game, config, modDir, text);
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
			// the process is going down: the dump and the rest of the RPC log are written now
			NetLog.Dump("crash", "Unhandled exception" + (e.IsTerminating ? " (the game closes)" : "") + ":\r\n" + e.ExceptionObject, sync: true);
			NetLog.Flush();
			Diag.Shutdown("unhandled exception");
		};
		Log.Info("Starting the game");
		try
		{
			// Runs the game's Main on this thread; returns when the game exits.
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
	/// <summary>
	/// Everything that needs the engine, once <see cref="Embedded"/> serves it. Kept out of <see cref="Run"/>: Mono (Wine
	/// Mono under Proton) lays out the classes a method calls into, field types included, when it compiles the method, and
	/// e.g. <see cref="Bench"/>'s fields name DXVision types - Run is compiled before DXVision can be found.
	/// </summary>
	private static void InstallMod(Assembly game, Config config, string modDir, string logName)
	{
		Diag.Start(config, modDir, logName);
		if (config.Affinity != 0L && config.Mode != Mode.Replay)
		{
			ApplyAffinity(config.Affinity);
		}
		if (config.Mode != 0)
		{
			InstallHarness(game, config);
		}
		// --bench: the measurement of the game's logic, in plain or record mode (after the harness, which needs the
		// name map first; plain mode initialises it itself).
		Bench.Install(game, config);
	}

	[MethodImpl(MethodImplOptions.NoInlining)]
	/// <summary>Ends the session cleanly (tells the other player, closes the run files) if the harness is installed.</summary>
	private static void ShutdownHarness(string why)
	{
		if (_harness)
		{
			ShutdownHarnessCore(why);
		}
	}

	[MethodImpl(MethodImplOptions.NoInlining)]
	// Kept apart from ShutdownHarness (NoInlining) so Session is only loaded when the harness was installed.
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
	/// <summary>Pins the game to the given CPU cores (a test option to compare machines with different core counts).</summary>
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

	/// <summary>Installs the harness at start: name maps (<see cref="G"/>), HUD access, the patches and the session.</summary>
	private static void InstallHarness(Assembly game, Config cfg)
	{
		G.Init(game);
		TABMP.MP.Colonies.InstallEarly(new HarmonyLib.Harmony("tabmp.colonies"));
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
