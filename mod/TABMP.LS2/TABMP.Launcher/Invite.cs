using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.Win32;

namespace TABMP.Launcher;

public sealed class Invite
{
	public List<string> Addresses = new List<string>();

	public int Port = 27077;

	public string Password = "";

	public string Host = "";

	public const string Scheme = "tabmp";

	public string ToLink()
	{
		List<string> list = new List<string>
		{
			"a=" + string.Join(",", Addresses.Select(Uri.EscapeDataString)),
			"p=" + Port
		};
		if (!string.IsNullOrEmpty(Password))
		{
			list.Add("k=" + B64(Password));
		}
		if (!string.IsNullOrEmpty(Host))
		{
			list.Add("n=" + B64(Host));
		}
		return "tabmp://join/?" + string.Join("&", list);
	}

	public static Invite Find(string text)
	{
		if (string.IsNullOrEmpty(text))
		{
			return null;
		}
		int num = text.IndexOf("tabmp://", StringComparison.OrdinalIgnoreCase);
		if (num < 0)
		{
			return null;
		}
		string text2 = new string(text.Substring(num).TakeWhile((char ch) => !char.IsWhiteSpace(ch) && ch != '"' && ch != '\'' && ch != '<' && ch != '>').ToArray());
		int num2 = text2.IndexOf('?');
		if (num2 < 0)
		{
			return null;
		}
		Invite invite = new Invite();
		string[] array = text2.Substring(num2 + 1).Split('&');
		foreach (string text3 in array)
		{
			int num3 = text3.IndexOf('=');
			if (num3 <= 0)
			{
				continue;
			}
			string text4 = text3.Substring(0, num3);
			string text5 = text3.Substring(num3 + 1);
			try
			{
				switch (text4)
				{
				case "a":
					invite.Addresses = (from a in text5.Split(',').Select(Uri.UnescapeDataString)
						select a.Trim()).Where(ValidHost).Distinct().Take(6)
						.ToList();
					break;
				case "p":
				{
					if (int.TryParse(text5, out var result) && result > 0 && result < 65536)
					{
						invite.Port = result;
					}
					break;
				}
				case "k":
					invite.Password = Clip(UnB64(text5), 64);
					break;
				case "n":
					invite.Host = Clip(UnB64(text5), 24);
					break;
				}
			}
			catch
			{
			}
		}
		if (invite.Addresses.Count <= 0)
		{
			return null;
		}
		return invite;
	}

	private static bool ValidHost(string a)
	{
		if (a.Length > 0 && a.Length <= 253)
		{
			return a.All((char ch) => (char.IsLetterOrDigit(ch) && ch < '\u0080') || ch == '.' || ch == '-' || ch == ':');
		}
		return false;
	}

	private static string Clip(string s, int n)
	{
		s = new string((s ?? "").Where((char ch) => !char.IsControl(ch)).ToArray());
		if (s.Length <= n)
		{
			return s;
		}
		return s.Substring(0, n);
	}

	private static string B64(string s)
	{
		return Convert.ToBase64String(Encoding.UTF8.GetBytes(s)).TrimEnd('=').Replace('+', '-')
			.Replace('/', '_');
	}

	private static string UnB64(string s)
	{
		s = s.Replace('-', '+').Replace('_', '/');
		while (s.Length % 4 != 0)
		{
			s += "=";
		}
		return Encoding.UTF8.GetString(Convert.FromBase64String(s));
	}

	public static void RegisterLinkType(string exe)
	{
		try
		{
			string text = "\"" + exe + "\" \"%1\"";
			using RegistryKey registryKey = Registry.CurrentUser.CreateSubKey("Software\\Classes\\tabmp");
			if (registryKey == null)
			{
				return;
			}
			using (RegistryKey registryKey2 = registryKey.OpenSubKey("shell\\open\\command"))
			{
				if (registryKey2 != null && registryKey2.GetValue("") as string == text)
				{
					return;
				}
			}
			registryKey.SetValue("", "URL:They Are Billions Multiplayer invite");
			registryKey.SetValue("URL Protocol", "");
			using (RegistryKey registryKey3 = registryKey.CreateSubKey("DefaultIcon"))
			{
				registryKey3?.SetValue("", "\"" + exe + "\",0");
			}
			using RegistryKey registryKey4 = registryKey.CreateSubKey("shell\\open\\command");
			registryKey4?.SetValue("", text);
		}
		catch
		{
		}
	}
}
