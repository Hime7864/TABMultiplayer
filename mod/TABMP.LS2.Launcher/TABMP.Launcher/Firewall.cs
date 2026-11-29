using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;

namespace TABMP.Launcher;

internal static class Firewall
{
	public const string RuleName = "They Are Billions Multiplayer";

	private static readonly string[] OldNames = new string[1] { "TABMP LS2 co-op" };

	public static bool OurRuleExists()
	{
		try
		{
			Type typeFromProgID = Type.GetTypeFromProgID("HNetCfg.FwPolicy2");
			if (typeFromProgID == null)
			{
				return false;
			}
			foreach (object item in (IEnumerable)Get(Activator.CreateInstance(typeFromProgID), "Rules"))
			{
				try
				{
					string text = Get(item, "Name") as string;
					if (text == "They Are Billions Multiplayer" || OldNames.Contains(text))
					{
						return true;
					}
				}
				catch
				{
				}
			}
		}
		catch
		{
		}
		return false;
	}

	private static object Get(object o, string p, params object[] a)
	{
		return o.GetType().InvokeMember(p, BindingFlags.GetProperty, null, o, a);
	}

	public static bool? Check(int port, string exe, out string why)
	{
		List<string> rules;
		return Check(port, exe, out why, out rules);
	}

	public static bool? Check(int port, string exe, out string why, out List<string> rules)
	{
		why = "";
		rules = new List<string>();
		try
		{
			Type typeFromProgID = Type.GetTypeFromProgID("HNetCfg.FwPolicy2");
			if (typeFromProgID == null)
			{
				why = "the firewall can't be queried";
				return null;
			}
			object o = Activator.CreateInstance(typeFromProgID);
			int num = Convert.ToInt32(Get(o, "CurrentProfileTypes"));
			bool flag = false;
			int[] array = new int[3] { 1, 2, 4 };
			foreach (int num2 in array)
			{
				if ((num & num2) != 0 && Convert.ToBoolean(Get(o, "FirewallEnabled", num2)))
				{
					flag = true;
				}
			}
			if (!flag)
			{
				why = "the Windows firewall is off on this network";
				return true;
			}
			bool flag2 = false;
			bool flag3 = false;
			List<string> list = rules;
			foreach (object item2 in (IEnumerable)Get(o, "Rules"))
			{
				try
				{
					if (Convert.ToInt32(Get(item2, "Direction")) != 1 || !Convert.ToBoolean(Get(item2, "Enabled")) || (Convert.ToInt32(Get(item2, "Profiles")) & num) == 0)
					{
						continue;
					}
					int num3 = Convert.ToInt32(Get(item2, "Protocol"));
					if (num3 != 6 && num3 != 256)
					{
						continue;
					}
					string text = Get(item2, "ApplicationName") as string;
					if ((!string.IsNullOrEmpty(text) && !string.Equals(Path.GetFullPath(text), Path.GetFullPath(exe), StringComparison.OrdinalIgnoreCase)) || !PortIn(Get(item2, "LocalPorts") as string, port))
					{
						continue;
					}
					if (Convert.ToInt32(Get(item2, "Action")) == 1)
					{
						flag2 = true;
						string item = Get(item2, "Name") as string;
						if (!list.Contains(item))
						{
							list.Add(item);
						}
					}
					else
					{
						flag3 = true;
					}
				}
				catch
				{
				}
			}
			if (flag3)
			{
				why = "a firewall rule BLOCKS this program or port (perhaps \"cancel\" was clicked at a firewall prompt)";
				return false;
			}
			if (flag2)
			{
				why = "allowed by " + ((list.Count == 1) ? "the rule " : "the rules ") + string.Join(", ", list.Select((string n) => "\"" + n + "\""));
				return true;
			}
			why = "no firewall rule allows it yet";
			return false;
		}
		catch (Exception ex)
		{
			why = "the firewall can't be queried (" + ex.Message + ")";
			return null;
		}
	}

	private static bool PortIn(string spec, int port)
	{
		if (string.IsNullOrEmpty(spec) || spec == "*")
		{
			return true;
		}
		string[] array = spec.Split(',');
		for (int i = 0; i < array.Length; i++)
		{
			string text = array[i].Trim();
			int num = text.IndexOf('-');
			int result3;
			if (num > 0)
			{
				if (int.TryParse(text.Substring(0, num), out var result) && int.TryParse(text.Substring(num + 1), out var result2) && port >= result && port <= result2)
				{
					return true;
				}
			}
			else if (int.TryParse(text, out result3) && result3 == port)
			{
				return true;
			}
		}
		return false;
	}

	public static bool Run(string netshArgs)
	{
		try
		{
			using Process process = Process.Start(new ProcessStartInfo("cmd.exe", "/c " + netshArgs)
			{
				Verb = "runas",
				UseShellExecute = true,
				WindowStyle = ProcessWindowStyle.Hidden
			});
			process.WaitForExit(20000);
			return process.ExitCode == 0;
		}
		catch
		{
			return false;
		}
	}

	public static bool Create(int port)
	{
		return Run(string.Format("netsh advfirewall firewall delete rule name=\"{0}\" >nul & netsh advfirewall firewall add rule name=\"{1}\" dir=in action=allow protocol=TCP localport={2} profile=any", "They Are Billions Multiplayer", "They Are Billions Multiplayer", port));
	}

	public static bool Remove()
	{
		return Run(string.Join(" & ", from n in new string[1] { "They Are Billions Multiplayer" }.Concat(OldNames)
			select "netsh advfirewall firewall delete rule name=\"" + n + "\""));
	}
}
