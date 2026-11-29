using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using DXVision;
using DXVision.GUI;
using HarmonyLib;
using TABMP.Game;
using TABMP.Launcher;
using TABMP.Net;

namespace TABMP.MP;

public static class MainMenu
{
	private static Harmony _h;

	private static object _menu;

	private static Type _buttonType;

	private static bool _hostPending;

	private static bool _ourSurvivalCall;

	private static object _renderer;

	private static Config _menuCfg;

	private static bool Live
	{
		get
		{
			if (_menuCfg != null && _menuCfg.MenuLive && !string.IsNullOrEmpty(_menuCfg.MenuHost))
			{
				return !string.IsNullOrEmpty(_menuCfg.MenuJoin);
			}
			return false;
		}
	}

	public static void Install()
	{
		if (_h != null)
		{
			return;
		}
		_menuCfg = Config.Current;
		_h = new Harmony("tabmp.mainmenu");
		try
		{
			_buttonType = G.T("ZX.GUI.ZXButtonLink");
			_h.Patch(G.M("Class49::OnLoad"), null, new HarmonyMethod(typeof(MainMenu), "OnLoad_Postfix"));
			_h.Patch(G.M("Class49::method_19"), new HarmonyMethod(typeof(MainMenu), "SurvivalButton_Prefix"));
			_h.Patch(G.M("Class44::smethod_1", "ZX.GameSystems.ZXRandomLevelParams"), new HarmonyMethod(typeof(MainMenu), "Generate_Prefix"));
			Log.Info("Main menu: Multiplayer entry installed (New Game > Multiplayer)");
		}
		catch (Exception e)
		{
			Log.Error("Main menu: installing the Multiplayer entry failed", e);
		}
	}

	private static void OnLoad_Postfix(object __instance)
	{
		try
		{
			_menu = __instance;
			IDictionary dictionary = (IDictionary)Field("dictionary_0");
			object obj = null;
			foreach (object key in dictionary.Keys)
			{
				if (Convert.ToInt32(key) == 1)
				{
					obj = key;
				}
			}
			if (obj == null)
			{
				Log.Warn("Main menu: no New Game list");
				return;
			}
			IList list = (IList)dictionary[obj];
			foreach (object item in list)
			{
				if (item != null)
				{
					_renderer = TextRendererProp(item)?.GetValue(item);
					break;
				}
			}
			int i;
			for (i = 0; i < list.Count && list[i] != null; i++)
			{
			}
			list.Insert(i, Button("Multiplayer", ShowMultiplayer));
		}
		catch (Exception e)
		{
			Log.Error("Main menu: adding Multiplayer failed", e);
		}
	}

	private static object Field(string name)
	{
		return G.F("Class49::" + name).GetValue(_menu);
	}

	private static DXButton Button(string text, Action click)
	{
		DXButton dXButton = (DXButton)Activator.CreateInstance(_buttonType, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, new object[2]
		{
			text,
			new DXKeys[0]
		}, null);
		if (_renderer != null)
		{
			try
			{
				TextRendererProp(dXButton)?.SetValue(dXButton, _renderer);
			}
			catch
			{
			}
		}
		dXButton.Activated += delegate
		{
			try
			{
				click();
			}
			catch (Exception e)
			{
				Log.Error("Main menu: " + text, e);
			}
		};
		return dXButton;
	}

	private static PropertyInfo TextRendererProp(object o)
	{
		return o.GetType().GetProperty("TextRenderer", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
	}

	private static void ShowRows(IEnumerable<DXButton> rows)
	{
		DXGridLayout dXGridLayout = (DXGridLayout)Field("dxgridLayout_0");
		dXGridLayout.DeleteAllRows();
		foreach (DXButton row in rows)
		{
			if (row == null)
			{
				dXGridLayout.AddRow();
				continue;
			}
			dXGridLayout.AddRow(row);
		}
	}

	private static void BackToNewGame()
	{
		MethodInfo methodInfo = G.M("Class49::method_2");
		object obj = Enum.ToObject(methodInfo.GetParameters()[0].ParameterType, 1);
		methodInfo.Invoke(_menu, new object[1] { obj });
	}

	private static void ShowMultiplayer()
	{
		Session instance = Session.Instance;
		if (instance != null && instance.HostMode)
		{
			DXButton copy = null;
			copy = Button("Copy the invite link", delegate
			{
				CopyInvite(copy);
			});
			DXGridLayout dXGridLayout = (DXGridLayout)Field("dxgridLayout_0");
			dXGridLayout.DeleteAllRows();
			dXGridLayout.AddRow(copy);
			dXGridLayout.AddRow(Button("Choose the map and start", OpenSurvivalWindow));
			dXGridLayout.AddRow(Button("Host a saved game", ShowSaves));
			dXGridLayout.AddRow();
			dXGridLayout.AddRow(Button("Leave multiplayer (restarts the game)", delegate
			{
				Restart("menu");
			}));
			dXGridLayout.AddRow(Button("(Back)", BackToNewGame));
			return;
		}
		List<DXButton> list = new List<DXButton>();
		if (instance != null && instance.IsClient)
		{
			list.Add(Button("Joining " + instance.Cfg.JoinAddress + " - the game loads when the host starts it", delegate
			{
			}));
			list.Add(null);
			list.Add(Button("Leave multiplayer (restarts the game)", delegate
			{
				Restart("menu");
			}));
			list.Add(Button("(Back)", BackToNewGame));
			ShowRows(list);
			return;
		}
		list.Add(Button("Host a new game", HostNew));
		list.Add(Button("Host a saved game", ShowSaves));
		list.Add(Button("Join a game", Join));
		list.Add(null);
		list.Add(Button("TABMP launcher", delegate
		{
			Restart("launcher");
		}));
		list.Add(Button("(Back)", BackToNewGame));
		ShowRows(list);
	}

	private static string PublicAddress()
	{
		if (Upnp.ExternalIp == null || Upnp.IsPrivate(Upnp.ExternalIp))
		{
			return PublicIp();
		}
		return Upnp.ExternalIp;
	}

	private static Config RoleConfig(bool host)
	{
		Config config = Config.Deserialize(Encoding.UTF8.GetString(Convert.FromBase64String(host ? _menuCfg.MenuHost : _menuCfg.MenuJoin)));
		config.ModDir = _menuCfg.ModDir;
		config.MenuHost = _menuCfg.MenuHost;
		config.MenuJoin = _menuCfg.MenuJoin;
		config.MenuLive = _menuCfg.MenuLive;
		return config;
	}

	private static bool GoLive(Config c)
	{
		if (!Boot.InstallHarnessLate(c, out var why))
		{
			Log.Warn("Main menu: hosting / joining in the running game didn't work (" + why + ") - starting the game again instead");
			return false;
		}
		return true;
	}

	private static void HostNew()
	{
		Session instance = Session.Instance;
		if (instance == null && Live)
		{
			Config config = RoleConfig(host: true);
			config.HostGame = "";
			if (GoLive(config))
			{
				ShowMultiplayer();
				return;
			}
		}
		if (instance != null && instance.HostMode)
		{
			ShowMultiplayer();
			return;
		}
		_hostPending = true;
		OpenSurvivalWindow();
	}

	private static void OpenSurvivalWindow()
	{
		_ourSurvivalCall = true;
		try
		{
			G.M("Class49::method_19").Invoke(_menu, new object[1]);
		}
		finally
		{
			_ourSurvivalCall = false;
		}
	}

	private static void HostSave(string name)
	{
		Session instance = Session.Instance;
		if (instance == null && Live)
		{
			Config config = RoleConfig(host: true);
			config.HostGame = "load";
			config.HostSave = name;
			if (GoLive(config))
			{
				ShowMultiplayer();
				return;
			}
		}
		if (instance != null && instance.HostMode)
		{
			Log.Info("Main menu: hosting the save " + name);
			G.M("Class39::method_30").Invoke(DXGame.Current, new object[1] { name });
		}
		else
		{
			Restart("host-load", "--save", name);
		}
	}

	private static void JoinTarget(string text)
	{
		if (Session.Instance == null && Live)
		{
			Config c = RoleConfig(host: false);
			string target = text;
			Thread thread = new Thread((ThreadStart)delegate
			{
				bool ok = Resolve(target, c);
				DXGame.Current.InvokeOnStartFrame(delegate
				{
					try
					{
						if (!ok)
						{
							Log.Warn("Main menu: can't use \"" + target + "\" as a host address");
						}
						else
						{
							Log.Info($"Main menu: joining {c.JoinAddress}:{c.Port}");
							if (GoLive(c))
							{
								ShowMultiplayer();
							}
							else
							{
								Restart("join", "--target", target);
							}
						}
					}
					catch (Exception e)
					{
						Log.Error("Main menu: joining", e);
					}
				});
			});
			thread.IsBackground = true;
			thread.Start();
		}
		else
		{
			Restart("join", "--target", text);
		}
	}

	private static bool Resolve(string t, Config c)
	{
		Invite invite = Invite.Find(t);
		if (invite != null)
		{
			c.Port = invite.Port;
			c.Password = invite.Password;
			string joinAddress = invite.Addresses[0];
			if (invite.Addresses.Count > 1)
			{
				foreach (string item in invite.Addresses.OrderBy((string x) => (!x.StartsWith("192.168.") && !x.StartsWith("10.") && !x.StartsWith("172.")) ? 1 : 0))
				{
					if (StatusServer.Query(item, invite.Port, 1500, out var _) != null)
					{
						joinAddress = item;
						break;
					}
				}
			}
			c.JoinAddress = joinAddress;
			return true;
		}
		if (t.StartsWith("tabmp://", StringComparison.OrdinalIgnoreCase) || t == "")
		{
			return false;
		}
		int num = t.LastIndexOf(':');
		if (num > 0 && t.IndexOf(':') == num && int.TryParse(t.Substring(num + 1), out var result) && result > 0 && result < 65536)
		{
			c.Port = result;
			t = t.Substring(0, num);
		}
		c.JoinAddress = t;
		return true;
	}

	private static void CopyInvite(DXButton b)
	{
		Config cfg = Session.Instance?.Cfg;
		if (cfg == null)
		{
			return;
		}
		Thread thread = new Thread((ThreadStart)delegate
		{
			Invite invite = new Invite
			{
				Port = cfg.Port,
				Password = (cfg.Password ?? ""),
				Host = (cfg.PlayerName ?? "")
			};
			string text = PublicAddress();
			if (text != null)
			{
				invite.Addresses.Add(text);
			}
			invite.Addresses.AddRange(LanAddresses().Take(2));
			string link = ((invite.Addresses.Count > 0) ? invite.ToLink() : null);
			bool done = false;
			if (link != null)
			{
				Thread thread2 = new Thread((ThreadStart)delegate
				{
					try
					{
						System.Windows.Forms.Clipboard.SetText(link);
						done = true;
					}
					catch
					{
					}
				});
				thread2.SetApartmentState(ApartmentState.STA);
				thread2.Start();
				thread2.Join(2000);
			}
			Log.Info(done ? ("Main menu: invite link copied: " + link) : "Main menu: couldn't copy an invite link");
			DXGame.Current.InvokeOnStartFrame(delegate
			{
				try
				{
					SetText(b, done ? "Invite link copied" : "No invite link (no network?)");
				}
				catch
				{
				}
			});
		});
		thread.IsBackground = true;
		thread.Start();
	}

	private static void SetText(DXButton b, string text)
	{
		PropertyInfo property = b.GetType().GetProperty("Text", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
		if (property != null && property.CanWrite)
		{
			property.SetValue(b, text);
		}
	}

	private static string PublicIp()
	{
		try
		{
			ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
		}
		catch
		{
		}
		string[] array = new string[3] { "https://api.ipify.org", "https://icanhazip.com", "https://checkip.amazonaws.com" };
		foreach (string requestUriString in array)
		{
			try
			{
				HttpWebRequest obj2 = (HttpWebRequest)WebRequest.Create(requestUriString);
				obj2.Timeout = 3000;
				obj2.ReadWriteTimeout = 3000;
				obj2.UserAgent = "TABMP";
				using WebResponse webResponse = obj2.GetResponse();
				using StreamReader streamReader = new StreamReader(webResponse.GetResponseStream());
				string text = streamReader.ReadToEnd().Trim();
				if (IPAddress.TryParse(text, out var address) && address.AddressFamily == AddressFamily.InterNetwork)
				{
					return text;
				}
			}
			catch
			{
			}
		}
		return null;
	}

	private static IEnumerable<string> LanAddresses()
	{
		try
		{
			return (from a in (from n in NetworkInterface.GetAllNetworkInterfaces()
					where n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback
					select n).SelectMany((NetworkInterface n) => n.GetIPProperties().UnicastAddresses)
				where a.Address.AddressFamily == AddressFamily.InterNetwork && !a.Address.ToString().StartsWith("169.254")
				select a.Address.ToString() into a
				orderby (!a.StartsWith("192.168.")) ? (a.StartsWith("10.") ? 1 : 2) : 0
				select a).Distinct().ToList();
		}
		catch
		{
			return new string[0];
		}
	}

	private static void SurvivalButton_Prefix()
	{
		if (!_ourSurvivalCall)
		{
			_hostPending = false;
		}
	}

	private static bool Generate_Prefix(object __0)
	{
		if (!_hostPending)
		{
			return true;
		}
		_hostPending = false;
		object p = __0;
		int num = Convert.ToInt32(V("ThemeType"));
		float num2 = Convert.ToSingle(V("FactorGameDuration"));
		float num3 = Convert.ToSingle(V("FactorZombiePopulation"));
		string text = (V("Name") as string) ?? "TABMP co-op";
		Log.Info($"Main menu: host a new game - theme {num}, duration {num2}, population {num3}, name \"{text}\"");
		Restart("host-new", "--theme", num.ToString(), "--duration", num2.ToString(CultureInfo.InvariantCulture), "--population", num3.ToString(CultureInfo.InvariantCulture), "--menu-name", text);
		return false;
		object V(string n)
		{
			return p.GetType().GetProperty(n, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(p);
		}
	}

	private static void ShowSaves()
	{
		List<DXButton> list = new List<DXButton>();
		try
		{
			string text = Session.SaveDir();
			if (!string.IsNullOrEmpty(text) && Directory.Exists(text))
			{
				foreach (FileInfo item in (from f in new DirectoryInfo(text).GetFiles("*.zxsav")
					where !f.Name.StartsWith("TABMP_", StringComparison.OrdinalIgnoreCase)
					orderby f.LastWriteTime descending
					select f).Take(5))
				{
					string name = Path.GetFileNameWithoutExtension(item.Name);
					string arg = ((name.Length > 18) ? (name.Substring(0, 17) + ".") : name);
					list.Add(Button($"{arg}  ({item.LastWriteTime:d MMM})", delegate
					{
						HostSave(name);
					}));
				}
			}
		}
		catch (Exception ex)
		{
			Log.Warn("Main menu: listing the saves failed: " + ex.Message);
		}
		if (list.Count == 0)
		{
			list.Add(Button("(no saves yet)", delegate
			{
			}));
		}
		list.Add(Button("(Back)", ShowMultiplayer));
		ShowRows(list);
	}

	private static void Join()
	{
		string text2 = Clipboard();
		if (text2 == null || text2.IndexOf("tabmp://", StringComparison.OrdinalIgnoreCase) < 0)
		{
			text2 = LastJoinAddress();
		}
		MethodInfo methodInfo = G.M("Class58::smethod_7");
		object obj = Enum.Parse(methodInfo.GetParameters()[3].ParameterType, "AllCharactersExceptNewLines");
		Action<string> action = delegate(string text)
		{
			if (!string.IsNullOrWhiteSpace(text))
			{
				JoinTarget(text.Trim());
			}
		};
		Action action2 = delegate
		{
		};
		Func<string, bool> func = (string text) => !string.IsNullOrWhiteSpace(text);
		methodInfo.Invoke(null, new object[8]
		{
			"Join a game",
			"Paste the host's invite link, or type its address (host or host:port)",
			text2 ?? "",
			obj,
			400,
			action,
			action2,
			func
		});
	}

	private static string Clipboard()
	{
		string text = null;
		Thread thread = new Thread((ThreadStart)delegate
		{
			try
			{
				if (System.Windows.Forms.Clipboard.ContainsText())
				{
					text = System.Windows.Forms.Clipboard.GetText();
				}
			}
			catch
			{
			}
		});
		thread.SetApartmentState(ApartmentState.STA);
		thread.Start();
		thread.Join(1000);
		if (text == null || text.Length >= 2000)
		{
			return null;
		}
		return text.Trim();
	}

	private static string LastJoinAddress()
	{
		try
		{
			string[] array = File.ReadAllLines(Path.Combine(Config.Current.ModDir, "TABMP_launcher.ini"));
			foreach (string text in array)
			{
				if (text.StartsWith("join=", StringComparison.OrdinalIgnoreCase))
				{
					return text.Substring(5).Trim();
				}
			}
		}
		catch
		{
		}
		return "";
	}

	private static void Restart(string action, params string[] extra)
	{
		string text = Path.Combine(Config.Current.ModDir, "They Are Billions Multiplayer.exe");
		List<string> list = new List<string> { "--from-menu", action };
		list.AddRange(extra);
		string text2 = string.Join(" ", list.Select(Quote));
		Log.Info("Main menu: starting again - \"" + text + "\" " + text2);
		ShowNoticeSafe((action == "launcher") ? "Opening the TABMP launcher..." : "The game restarts...");
		try
		{
			Process.Start(new ProcessStartInfo(text, text2)
			{
				UseShellExecute = false,
				WorkingDirectory = Config.Current.ModDir
			});
		}
		catch (Exception e)
		{
			Log.Error("Main menu: starting the launcher failed", e);
			return;
		}
		try
		{
			Diag.Shutdown("restarting from the main menu (" + action + ")");
		}
		catch
		{
		}
		Environment.Exit(0);
	}

	private static string Quote(string s)
	{
		if (s.Length <= 0 || s.IndexOfAny(new char[3] { ' ', '"', '&' }) >= 0)
		{
			return "\"" + s.Replace("\"", "\\\"") + "\"";
		}
		return s;
	}

	private static void ShowNoticeSafe(string text)
	{
		try
		{
			Session.Instance?.ShowNotice(text, 5000);
		}
		catch
		{
		}
	}
}
