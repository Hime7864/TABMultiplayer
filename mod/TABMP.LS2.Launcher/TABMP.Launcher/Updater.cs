using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace TABMP.Launcher;

internal static class Updater
{
	public sealed class Release
	{
		public string Tag;

		public string Name;

		public string Page;

		public string Notes;

		public string ZipUrl;

		public string ZipName;

		public string Sha256;

		public long ZipSize;

		public Version Version;
	}

	public const string Repo = "Tanaille/TABMultiplayer";

	public static Version Parse(string v)
	{
		Match j = Regex.Match(v ?? "", "(\\d+)\\.(\\d+)(?:\\.(\\d+))?(?:\\.(\\d+))?");
		if (!j.Success)
		{
			return null;
		}
		return new Version(G(1), G(2), G(3), G(4));
		int G(int i)
		{
			if (!j.Groups[i].Success)
			{
				return 0;
			}
			return int.Parse(j.Groups[i].Value);
		}
	}

	private static WebClient Client()
	{
		try
		{
			ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
		}
		catch
		{
		}
		return new WebClient
		{
			Headers = 
			{
				[HttpRequestHeader.UserAgent] = ("TABMP-launcher/" + TABMP.ModInfo.Version),
				[HttpRequestHeader.Accept] = "application/vnd.github+json"
			}
		};
	}

	public static Release Latest(out string why)
	{
		why = null;
		try
		{
			string input;
			using (WebClient webClient = Client())
			{
				input = webClient.DownloadString("https://api.github.com/repos/Tanaille/TABMultiplayer/releases/latest");
			}
			Dictionary<string, object> dictionary = new JavaScriptSerializer
			{
				MaxJsonLength = 8388608
			}.Deserialize<Dictionary<string, object>>(input);
			Release release = new Release
			{
				Tag = S(dictionary, "tag_name"),
				Name = S(dictionary, "name"),
				Page = S(dictionary, "html_url"),
				Notes = (S(dictionary, "body") ?? "")
			};
			release.Version = Parse(release.Tag) ?? Parse(release.Name);
			if (dictionary.TryGetValue("assets", out var value) && value is ArrayList arrayList)
			{
				foreach (Dictionary<string, object> item in arrayList)
				{
					string text = S(item, "name") ?? "";
					if (text.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
					{
						release.ZipName = text;
						release.ZipUrl = S(item, "browser_download_url");
						release.ZipSize = (item.TryGetValue("size", out var value2) ? Convert.ToInt64(value2) : 0);
						string text2 = S(item, "digest");
						if (text2 != null && text2.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
						{
							release.Sha256 = text2.Substring(7).ToLowerInvariant();
						}
						break;
					}
				}
			}
			if (release.Sha256 == null && release.ZipName != null)
			{
				string[] array = release.Notes.Split('\n');
				foreach (string text3 in array)
				{
					if (text3.IndexOf("sha256", StringComparison.OrdinalIgnoreCase) >= 0 && (text3.Contains(release.ZipName) || !release.Notes.Contains(".zip")))
					{
						Match match = Regex.Match(text3, "\\b[0-9a-fA-F]{64}\\b");
						if (match.Success)
						{
							release.Sha256 = match.Value.ToLowerInvariant();
							break;
						}
					}
				}
			}
			if (release.Version == null)
			{
				why = "the latest release has no version number";
				return null;
			}
			return release;
		}
		catch (WebException ex) when (((Func<bool>)delegate
		{
			// Could not convert BlockContainer to single expression
			HttpWebResponse obj = ex.Response as HttpWebResponse;
			return obj != null && obj.StatusCode == HttpStatusCode.NotFound;
		}).Invoke())
		{
			why = "no releases published yet";
			return null;
		}
		catch (Exception ex2)
		{
			why = "couldn't ask GitHub (" + (ex2.InnerException ?? ex2).Message + ")";
			return null;
		}
		static string S(IDictionary d, string k)
		{
			if (!d.Contains(k))
			{
				return null;
			}
			return d[k] as string;
		}
	}

	public static bool IsNewer(Release r)
	{
		if (r?.Version != null)
		{
			return r.Version > (Parse((TABMP.ModInfo.Version)) ?? new Version(0, 0));
		}
		return false;
	}

	public static string Install(Release r, string modDir, Func<bool> askUnverified, Action<string> progress)
	{
		if (r.ZipUrl == null)
		{
			return "the release has no .zip to install - download it from the release page";
		}
		if (r.ZipSize > 314572800)
		{
			return "the release's .zip is unexpectedly large";
		}
		if (!r.ZipUrl.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase) && !r.ZipUrl.StartsWith("https://objects.githubusercontent.com/", StringComparison.OrdinalIgnoreCase))
		{
			return "the download isn't on GitHub - not installing";
		}
		string text = Path.Combine(modDir, "updates");
		Directory.CreateDirectory(text);
		string text2 = Path.Combine(text, Path.GetFileName(r.ZipName));
		progress("Downloading " + r.ZipName + "...");
		using (WebClient webClient = Client())
		{
			webClient.Headers[HttpRequestHeader.Accept] = "application/octet-stream";
			webClient.DownloadFile(r.ZipUrl, text2);
		}
		string text3;
		using (SHA256 sHA = SHA256.Create())
		{
			using FileStream inputStream = File.OpenRead(text2);
			text3 = string.Concat(from b in sHA.ComputeHash(inputStream)
				select b.ToString("x2"));
		}
		if (r.Sha256 != null)
		{
			if (text3 != r.Sha256)
			{
				try
				{
					File.Delete(text2);
				}
				catch
				{
				}
				return "the download's SHA-256 doesn't match the release's (" + text3.Substring(0, 12) + "... vs " + r.Sha256.Substring(0, 12) + "...) - not installing";
			}
		}
		else if (!askUnverified())
		{
			return "cancelled (the release publishes no checksum)";
		}
		progress("Unpacking...");
		string text4 = Path.Combine(text, "v" + r.Version);
		if (Directory.Exists(text4))
		{
			Directory.Delete(text4, recursive: true);
		}
		Directory.CreateDirectory(text4);
		string value = Path.GetFullPath(text4) + Path.DirectorySeparatorChar;
		using (ZipArchive zipArchive = ZipFile.OpenRead(text2))
		{
			foreach (ZipArchiveEntry entry in zipArchive.Entries)
			{
				if (!string.IsNullOrEmpty(entry.Name))
				{
					string fullPath = Path.GetFullPath(Path.Combine(text4, entry.FullName));
					if (!fullPath.StartsWith(value, StringComparison.OrdinalIgnoreCase))
					{
						return "the .zip has a file outside its folder (" + entry.FullName + ") - not installing";
					}
					Directory.CreateDirectory(Path.GetDirectoryName(fullPath));
					entry.ExtractToFile(fullPath, overwrite: true);
				}
			}
		}
		string text5 = Directory.GetFiles(text4, "They Are Billions Multiplayer.exe", SearchOption.AllDirectories).FirstOrDefault();
		if (text5 == null)
		{
			return "the .zip has no \"They Are Billions Multiplayer.exe\" - not a TABMP release";
		}
		string directoryName = Path.GetDirectoryName(text5);
		if (!File.Exists(Path.Combine(directoryName, "TABMP.Multiplayer.dll")))
		{
			return "the .zip has no TABMP.Multiplayer.dll - not a TABMP release";
		}
		progress("Installing...");
		string path = Path.Combine(modDir, "_old", DateTime.Now.ToString("yyyyMMdd-HHmmss"));
		HashSet<string> hashSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "TABMP.ini", "TABMP_launcher.ini", "TABMP_gamedir.txt", "TABMP_seeds.txt", "TABMP_gameinfo.txt" };
		string[] files = Directory.GetFiles(directoryName, "*", SearchOption.AllDirectories);
		foreach (string text6 in files)
		{
			string text7 = text6.Substring(directoryName.Length).TrimStart('\\', '/');
			if (!hashSet.Contains(text7) && !text7.StartsWith("runs", StringComparison.OrdinalIgnoreCase) && !text7.StartsWith("logs", StringComparison.OrdinalIgnoreCase))
			{
				string text8 = Path.Combine(modDir, text7);
				Directory.CreateDirectory(Path.GetDirectoryName(text8));
				if (File.Exists(text8))
				{
					string text9 = Path.Combine(path, text7);
					Directory.CreateDirectory(Path.GetDirectoryName(text9));
					File.Move(text8, text9);
				}
				File.Copy(text6, text8);
			}
		}
		try
		{
			Directory.Delete(text4, recursive: true);
			File.Delete(text2);
		}
		catch
		{
		}
		return null;
	}

	public static void CleanOld(string modDir)
	{
		try
		{
			string path = Path.Combine(modDir, "_old");
			if (Directory.Exists(path))
			{
				Directory.Delete(path, recursive: true);
			}
		}
		catch
		{
		}
	}
}
