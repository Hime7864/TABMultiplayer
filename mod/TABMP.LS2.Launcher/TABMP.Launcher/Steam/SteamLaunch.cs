using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace TABMP.Launcher.Steam;

/// <summary>
/// The launcher started by Steam. With the launch option <c>"&lt;launcher exe&gt;" %command%</c> Steam runs the launcher
/// with the game's own command after it: the path of TheyAreBillions.exe, and "+connect_lobby &lt;id&gt;" when the player
/// accepted a party invite. Those are taken off the command line before the launcher reads its own options.
/// </summary>
public static class SteamLaunch
{
	public static string[] Preprocess(string[] args, out string gameDirFromSteam)
	{
		gameDirFromSteam = null;
		List<string> rest = new List<string>();
		for (int i = 0; i < args.Length; i++)
		{
			string a = args[i];
			if (a.Equals("+connect_lobby", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
			{
				if (ulong.TryParse(args[i + 1], out var lobby))
				{
					SteamService.StartupLobby = lobby;
					LauncherLog.Info($"Steam: started to join party {lobby}");
				}
				i++;
				continue;
			}
			string trimmed = a.Trim('"');
			if (trimmed.EndsWith("TheyAreBillions.exe", StringComparison.OrdinalIgnoreCase))
			{
				try
				{
					if (File.Exists(trimmed))
					{
						gameDirFromSteam = Path.GetDirectoryName(Path.GetFullPath(trimmed));
						LauncherLog.Info("Steam: started from Steam's Play button (game at " + gameDirFromSteam + ")");
						continue;
					}
				}
				catch
				{
				}
			}
			rest.Add(a);
		}
		return rest.ToArray();
	}

	/// <summary>The lobby id in a Steam connect string ("+connect_lobby 1234..."), or 0.</summary>
	public static ulong LobbyFromConnect(string connect)
	{
		if (string.IsNullOrEmpty(connect))
		{
			return 0;
		}
		string[] parts = connect.Split(new char[2] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
		for (int i = 0; i + 1 < parts.Length; i++)
		{
			if (parts[i].Equals("+connect_lobby", StringComparison.OrdinalIgnoreCase) && ulong.TryParse(parts[i + 1], out var lobby))
			{
				return lobby;
			}
		}
		return 0;
	}
}

public enum LaunchOptionsState
{
	SteamNotFound,
	NotSet,
	Set,
	Other
}

/// <summary>
/// The game's Steam launch option, so Steam's Play button (and accepted invites) start the launcher: the player's
/// Steam\userdata\&lt;account&gt;\config\localconfig.vdf, UserLocalConfigStore/Software/Valve/Steam/apps/644930/LaunchOptions.
/// Steam rewrites that file when it exits, so Steam is closed while it is edited and started again afterwards. The file
/// is backed up once (localconfig.vdf.tabmp-backup).
/// <para>With Steam running the launcher can't do it itself: closing Steam ends the "game" connected to it (the
/// launcher), and a launcher still connected to a closed Steam keeps the new Steam from signing in. So a helper does
/// it - this exe again with <see cref="HelperArg"/>, without the launcher's Steam game ids - once the launcher has
/// closed: it closes Steam, edits the file, starts Steam and reopens TABMP (<see cref="RunHelper"/>).</para>
/// </summary>
public static class SteamLaunchOptions
{
	private const string App = "644930";

	public static string Desired(string launcherExe)
	{
		return "\"" + launcherExe + "\" %command%";
	}

	public static bool SteamRunning => Process.GetProcessesByName("steam").Length > 0;

	public static LaunchOptionsState Read(string launcherExe, out string current)
	{
		current = null;
		string file = ConfigFile();
		if (file == null)
		{
			return LaunchOptionsState.SteamNotFound;
		}
		try
		{
			Vdf root = Vdf.Parse(File.ReadAllText(file));
			current = AppNode(root, create: false)?.Get("LaunchOptions")?.Value ?? "";
		}
		catch (Exception ex)
		{
			LauncherLog.Warn("Steam launch options: couldn't read " + file + ": " + ex.Message);
			return LaunchOptionsState.SteamNotFound;
		}
		if (string.IsNullOrWhiteSpace(current))
		{
			return LaunchOptionsState.NotSet;
		}
		// ours, also with the player's own options added before or after it
		return current.IndexOf(Desired(launcherExe), StringComparison.OrdinalIgnoreCase) >= 0 ? LaunchOptionsState.Set : LaunchOptionsState.Other;
	}

	/// <summary>The helper's first argument: <c>--steam-launch-options set|remove &lt;account&gt; &lt;launcher pid&gt; "&lt;launcher exe&gt;"</c>.</summary>
	public const string HelperArg = "--steam-launch-options";

	/// <summary>
	/// Starts the helper that sets (or removes) the option with Steam running (<see cref="RunHelper"/>); the launcher
	/// must close right after (the helper waits for it). Returns an error or null.
	/// </summary>
	public static string StartHelper(string launcherExe, bool set)
	{
		uint account = SteamService.Available ? (uint)(SteamService.MyId & 0xFFFFFFFFu) : ActiveAccount();
		try
		{
			ProcessStartInfo psi = new ProcessStartInfo(launcherExe, HelperArg + " " + (set ? "set" : "remove") + " " + account + " " + Process.GetCurrentProcess().Id + " \"" + launcherExe + "\"")
			{
				UseShellExecute = false,
				WorkingDirectory = Path.GetDirectoryName(launcherExe)
			};
			// not "the game" to Steam: it must outlive Steam's shutdown
			psi.EnvironmentVariables.Remove("SteamAppId");
			psi.EnvironmentVariables.Remove("SteamGameId");
			Process.Start(psi);
			LauncherLog.Info("Steam launch options: the helper closes Steam, " + (set ? "sets" : "removes") + " the option and starts Steam again");
			return null;
		}
		catch (Exception ex)
		{
			LauncherLog.Error("Steam launch options: starting the helper failed", ex);
			return "The helper couldn't be started: " + ex.Message;
		}
	}

	/// <summary>
	/// The helper (no window): waits for the launcher to close, closes Steam, sets or removes the option, starts Steam
	/// again and reopens TABMP - through Steam's Play button once the option is set, which is the option at work. A
	/// failure is shown in a message box.
	/// </summary>
	public static int RunHelper(string[] args)
	{
		bool set = args.Length > 1 && args[1] == "set";
		uint.TryParse(args.Length > 2 ? args[2] : "", out uint account);
		int.TryParse(args.Length > 3 ? args[3] : "", out int launcherPid);
		string exe = args.Length > 4 ? args[4] : System.Reflection.Assembly.GetExecutingAssembly().Location;
		// the launcher lets go of Steam before Steam closes (else the new Steam can't sign in)
		try
		{
			using Process launcher = launcherPid > 0 ? Process.GetProcessById(launcherPid) : null;
			if (launcher != null && !launcher.WaitForExit(15000))
			{
				LauncherLog.Warn("Steam launch options: the launcher didn't close - ending it");
				launcher.Kill();
				launcher.WaitForExit(5000);
			}
		}
		catch (ArgumentException)
		{
			// already closed
		}
		string err = Apply(exe, set, account);
		if (err != null)
		{
			LauncherLog.Warn("Steam launch options: " + err);
			System.Windows.Forms.MessageBox.Show("Steam's launch options for They Are Billions couldn't be changed:\n\n" + err + "\n\nYou can set them by hand: Steam > They Are Billions > Properties > Launch options:\n" + Desired(exe), "TABMP", System.Windows.Forms.MessageBoxButtons.OK, System.Windows.Forms.MessageBoxIcon.Exclamation);
		}
		try
		{
			if (set && err == null)
			{
				// Steam takes the request once it is up again
				Thread.Sleep(3000);
				Process.Start(new ProcessStartInfo("steam://rungameid/" + App) { UseShellExecute = true });
			}
			else
			{
				Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(exe) });
			}
		}
		catch (Exception ex)
		{
			LauncherLog.Warn("Steam launch options: reopening TABMP failed: " + ex.Message);
		}
		return err == null ? 0 : 1;
	}

	/// <summary>
	/// Sets (or removes) the launch option in the account's settings file (<paramref name="account"/> 0: the signed-in
	/// or last one). A running Steam is closed first and started again afterwards. Returns an error or null.
	/// </summary>
	public static string Apply(string launcherExe, bool set, uint account)
	{
		string steamDir = SteamDir();
		// found before Steam closes: a closed Steam no longer names its signed-in account
		string file = ConfigFile(account);
		if (steamDir == null || file == null)
		{
			return "Steam's settings for this account weren't found.";
		}
		bool wasRunning = SteamRunning;
		string steamExe = Path.Combine(steamDir, "steam.exe");
		try
		{
			if (wasRunning)
			{
				LauncherLog.Info("Steam launch options: closing Steam to edit its settings");
				Process.Start(steamExe, "-shutdown");
				Stopwatch waited = Stopwatch.StartNew();
				while (SteamRunning)
				{
					if (waited.ElapsedMilliseconds > 60000)
					{
						return "Steam didn't close. Close Steam yourself and try again.";
					}
					Thread.Sleep(500);
				}
				Thread.Sleep(1500);   // Steam writes its settings while it exits
			}
			string text = File.ReadAllText(file);
			string backup = file + ".tabmp-backup";
			if (!File.Exists(backup))
			{
				File.WriteAllText(backup, text);
			}
			Vdf root = Vdf.Parse(text);
			Vdf app = AppNode(root, create: true);
			if (app == null)
			{
				return "Steam's settings file has an unexpected layout - set the launch option by hand.";
			}
			if (set)
			{
				app.Set("LaunchOptions", Desired(launcherExe));
			}
			else if (string.Equals(app.Get("LaunchOptions")?.Value?.Trim(), Desired(launcherExe), StringComparison.OrdinalIgnoreCase))
			{
				app.Set("LaunchOptions", "");
			}
			File.WriteAllText(file, root.Write(), new UTF8Encoding(false));
			LauncherLog.Info("Steam launch options: " + (set ? ("set to " + Desired(launcherExe)) : "removed") + " in " + file);
			return null;
		}
		catch (Exception ex)
		{
			LauncherLog.Error("Steam launch options: editing failed", ex);
			return "Editing Steam's settings failed: " + ex.Message;
		}
		finally
		{
			if (wasRunning)
			{
				try
				{
					Process.Start(steamExe);
				}
				catch
				{
				}
			}
		}
	}

	private static Vdf AppNode(Vdf root, bool create)
	{
		Vdf node = root.Get("UserLocalConfigStore");
		foreach (string key in new string[3] { "Software", "Valve", "Steam" })
		{
			node = node?.Get(key);
		}
		if (node == null)
		{
			return null;
		}
		Vdf apps = node.Get("apps");
		if (apps == null)
		{
			if (!create)
			{
				return null;
			}
			apps = node.Add("apps");
		}
		Vdf app = apps.Get(App);
		if (app == null && create)
		{
			app = apps.Add(App);
		}
		return app;
	}

	private static string SteamDir()
	{
		try
		{
			using RegistryKey k = Registry.CurrentUser.OpenSubKey("Software\\Valve\\Steam");
			string p = k?.GetValue("SteamPath") as string;
			if (!string.IsNullOrEmpty(p) && Directory.Exists(p))
			{
				return Path.GetFullPath(p.Replace('/', '\\'));
			}
		}
		catch
		{
		}
		return null;
	}

	/// <summary>The account Steam is signed in with (from the registry while Steam runs), or 0.</summary>
	private static uint ActiveAccount()
	{
		try
		{
			using RegistryKey k = Registry.CurrentUser.OpenSubKey("Software\\Valve\\Steam\\ActiveProcess");
			if (k?.GetValue("ActiveUser") is int i)
			{
				return (uint)i;
			}
		}
		catch
		{
		}
		return 0;
	}

	/// <summary>The given (else the signed-in, else the last) Steam account's localconfig.vdf.</summary>
	private static string ConfigFile(uint account = 0)
	{
		string steam = SteamDir();
		if (steam == null)
		{
			return null;
		}
		string userdata = Path.Combine(steam, "userdata");
		if (!Directory.Exists(userdata))
		{
			return null;
		}
		if (account == 0)
		{
			account = SteamService.Available ? (uint)(SteamService.MyId & 0xFFFFFFFFu) : ActiveAccount();
		}
		if (account != 0)
		{
			string f = Path.Combine(userdata, account.ToString(), "config", "localconfig.vdf");
			if (File.Exists(f))
			{
				return f;
			}
		}
		return Directory.GetDirectories(userdata).Select((string d) => Path.Combine(d, "config", "localconfig.vdf")).Where(File.Exists).OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
	}
}

/// <summary>Valve's text KeyValues (VDF): just enough to read and rewrite Steam's localconfig.vdf, keeping everything else.</summary>
internal sealed class Vdf
{
	public string Key;

	public string Value;

	public List<Vdf> Children;

	public Vdf Get(string key)
	{
		return Children?.FirstOrDefault((Vdf c) => string.Equals(c.Key, key, StringComparison.OrdinalIgnoreCase));
	}

	public Vdf Add(string key)
	{
		Vdf v = new Vdf
		{
			Key = key,
			Children = new List<Vdf>()
		};
		Children.Add(v);
		return v;
	}

	public void Set(string key, string value)
	{
		Vdf v = Get(key);
		if (v == null)
		{
			Children.Add(new Vdf
			{
				Key = key,
				Value = value
			});
		}
		else
		{
			v.Value = value;
			v.Children = null;
		}
	}

	public static Vdf Parse(string text)
	{
		int pos = 0;
		Vdf root = new Vdf
		{
			Key = "",
			Children = new List<Vdf>()
		};
		ReadChildren(text, ref pos, root, top: true);
		return root;
	}

	private static void ReadChildren(string t, ref int p, Vdf parent, bool top)
	{
		while (true)
		{
			string key = Token(t, ref p, out var kind);
			if (kind == '\0')
			{
				if (!top)
				{
					throw new FormatException("unexpected end of file");
				}
				return;
			}
			if (kind == '}')
			{
				if (top)
				{
					throw new FormatException("unexpected '}'");
				}
				return;
			}
			if (kind != 's')
			{
				throw new FormatException("expected a key at " + p);
			}
			string value = Token(t, ref p, out var kind2);
			if (kind2 == '{')
			{
				Vdf node = new Vdf
				{
					Key = key,
					Children = new List<Vdf>()
				};
				ReadChildren(t, ref p, node, top: false);
				parent.Children.Add(node);
			}
			else if (kind2 == 's')
			{
				parent.Children.Add(new Vdf
				{
					Key = key,
					Value = value
				});
			}
			else
			{
				throw new FormatException("expected a value at " + p);
			}
		}
	}

	/// <summary>The next token: kind 's' (a string), '{', '}' or '\0' at the end. Skips white space, comments and [conditions].</summary>
	private static string Token(string t, ref int p, out char kind)
	{
		while (true)
		{
			while (p < t.Length && char.IsWhiteSpace(t[p]))
			{
				p++;
			}
			if (p + 1 < t.Length && t[p] == '/' && t[p + 1] == '/')
			{
				while (p < t.Length && t[p] != '\n')
				{
					p++;
				}
				continue;
			}
			if (p < t.Length && t[p] == '[')
			{
				while (p < t.Length && t[p] != ']')
				{
					p++;
				}
				p++;
				continue;
			}
			break;
		}
		if (p >= t.Length)
		{
			kind = '\0';
			return null;
		}
		char c = t[p];
		if (c == '{' || c == '}')
		{
			p++;
			kind = c;
			return null;
		}
		StringBuilder sb = new StringBuilder();
		kind = 's';
		if (c == '"')
		{
			p++;
			while (p < t.Length && t[p] != '"')
			{
				if (t[p] == '\\' && p + 1 < t.Length)
				{
					p++;
					sb.Append(t[p] switch
					{
						'n' => '\n',
						't' => '\t',
						_ => t[p],
					});
				}
				else
				{
					sb.Append(t[p]);
				}
				p++;
			}
			p++;
			return sb.ToString();
		}
		while (p < t.Length && !char.IsWhiteSpace(t[p]) && t[p] != '{' && t[p] != '}' && t[p] != '"')
		{
			sb.Append(t[p]);
			p++;
		}
		return sb.ToString();
	}

	public string Write()
	{
		StringBuilder sb = new StringBuilder();
		foreach (Vdf c in Children)
		{
			c.Write(sb, 0);
		}
		return sb.ToString();
	}

	private void Write(StringBuilder sb, int depth)
	{
		string ind = new string('\t', depth);
		if (Children != null)
		{
			sb.Append(ind).Append(Quote(Key)).Append('\n');
			sb.Append(ind).Append("{\n");
			foreach (Vdf c in Children)
			{
				c.Write(sb, depth + 1);
			}
			sb.Append(ind).Append("}\n");
		}
		else
		{
			sb.Append(ind).Append(Quote(Key)).Append("\t\t").Append(Quote(Value ?? "")).Append('\n');
		}
	}

	private static string Quote(string s)
	{
		return "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n").Replace("\t", "\\t") + "\"";
	}
}
