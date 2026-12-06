using System;
using System.Text.RegularExpressions;

namespace TABMP;

/// <summary>
/// Anonymizes log text: the user folder, this PC's user and machine names, and public IPv4 addresses (private,
/// loopback, link-local and carrier-grade NAT addresses are kept, since they help with connection problems). Used by
/// the launcher's bug report and for the logs a game sends to the other players (<see cref="TABMP.MP.GameLogs"/>).
/// </summary>
public static class Privacy
{
	/// <summary>0.20.0: settings text with every password value hidden (always, whatever the anonymize setting).</summary>
	public static string HidePasswords(string t)
	{
		if (string.IsNullOrEmpty(t))
		{
			return t;
		}
		return Regex.Replace(t, "(?im)^(\\s*[\\w.]*password\\s*=)[^\\r\\n]*", "$1<hidden>");
	}

	public static string Scrub(string t)
	{
		if (string.IsNullOrEmpty(t))
		{
			return t;
		}
		string userName = Environment.UserName;
		string machineName = Environment.MachineName;
		string folderPath = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
		if (!string.IsNullOrEmpty(folderPath))
		{
			t = Regex.Replace(t, Regex.Escape(folderPath), "C:\\Users\\<user>", RegexOptions.IgnoreCase);
		}
		t = Regex.Replace(t, "(?i)\\b[A-Z]:\\\\Users\\\\[^\\\\/\\r\\n\"]+", "C:\\Users\\<user>");
		t = Regex.Replace(t, "OneDrive - [^\\\\/\\r\\n\"]+", "OneDrive - <organisation>");
		if (!string.IsNullOrEmpty(userName) && userName.Length >= 3)
		{
			t = Regex.Replace(t, "\\b" + Regex.Escape(userName) + "\\b", "<user>", RegexOptions.IgnoreCase);
		}
		if (!string.IsNullOrEmpty(machineName) && machineName.Length >= 3)
		{
			t = Regex.Replace(t, "\\b" + Regex.Escape(machineName) + "\\b", "<pc>", RegexOptions.IgnoreCase);
		}
		t = Regex.Replace(t, "\\b(\\d{1,3})\\.(\\d{1,3})\\.(\\d{1,3})\\.(\\d{1,3})\\b", delegate(Match m)
		{
			int num = int.Parse(m.Groups[1].Value);
			int num2 = int.Parse(m.Groups[2].Value);
			if (num > 255 || num2 > 255 || int.Parse(m.Groups[3].Value) > 255 || int.Parse(m.Groups[4].Value) > 255)
			{
				return m.Value;
			}
			return (num != 10 && num != 127 && num != 0 && (num != 192 || num2 != 168) && (num != 172 || num2 < 16 || num2 > 31) && (num != 169 || num2 != 254) && (num != 100 || num2 < 64 || num2 > 127)) ? "x.x.x.x" : m.Value;
		});
		return t;
	}
}
