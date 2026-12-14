using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace TABMP.Launcher;

/// <summary>
/// Updates from the project's GitHub releases: finds the latest release, downloads its .zip, checks its SHA-256 and
/// installs it over the mod folder, keeping the player's settings, map list and runs.
/// </summary>
internal static class Updater
{
	/// <summary>A GitHub release: tag, name, page, notes, its .zip (URL, name, size, SHA-256 if published) and version.</summary>
	public sealed class Release
	{
		public string Tag;

		public string Name;

		public string Page;

		public string Notes;

		/// <summary>When the release was published (UTC), for the version picker.</summary>
		public DateTime PublishedAt;

		public string ZipUrl;

		public string ZipName;

		public string Sha256;

		public long ZipSize;

		public Version Version;

		/// <summary>One of the <see cref="StablePins"/>: offered as a stable version to go back to.</summary>
		public bool Stable;
	}

	/// <summary>The GitHub repository (owner/name) the releases come from.</summary>
	public const string Repo = "Hime7864/TABMultiplayer";

	/// <summary>
	/// The versions marked stable, newest first, with the SHA-256 of their release zip. The launcher offers them to go
	/// back to, also when GitHub can't list its releases (the zip's address is known), and checks their download
	/// against this checksum rather than the one the release publishes.
	/// </summary>
	private static readonly (string Version, string Sha256)[] StablePins = new (string, string)[2]
	{
		("0.25.14", "82a83ab45d77d8a0525dbc2db77250b919c0192bb63a8f5627c4a705f1e6a621"),
		("0.24.11", "9ad81f7495aabcc662242e19a92ade1a617d45c31f2f0c4b57957e0aa2acd339")
	};

	/// <summary>How many releases one request lists (GitHub's most), and how many requests at most.</summary>
	private const int PageSize = 100;

	private const int MaxPages = 10;

	/// <summary>The first version number (2 to 4 parts) in a string such as "v0.13.8" or "TABMP 0.13.8", or null.</summary>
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

	/// <summary>A web client for the GitHub API (TLS 1.2 on, which .NET 4.8 doesn't always enable by default).</summary>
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

	/// <summary>
	/// The latest release, or null with the reason. The .zip's SHA-256 comes from the asset's digest, or else from a
	/// line of the release notes that mentions sha256 (and the zip's name, if the notes name any zip).
	/// </summary>
	public static Release Latest(out string why)
	{
		why = null;
		try
		{
			string input;
			using (WebClient webClient = Client())
			{
				input = webClient.DownloadString("https://api.github.com/repos/" + Repo + "/releases/latest");
			}
			Release release = ParseRelease(Json(input));
			if (release.Version == null)
			{
				why = "the latest release has no version number";
				return null;
			}
			return release;
		}
		catch (WebException ex) when (NotFound(ex))
		{
			why = "no releases published yet";
			return null;
		}
		catch (Exception ex2)
		{
			why = "couldn't ask GitHub (" + (ex2.InnerException ?? ex2).Message + ")";
			return null;
		}
	}

	/// <summary>
	/// The published releases that have a TABMP-&lt;version&gt;.zip, newest first, the stable versions always among them;
	/// drafts and prereleases are skipped. GitHub lists 100 per request (/releases?per_page=100&amp;page=N). If it
	/// couldn't be asked, <paramref name="why"/> says why and the list has what was read plus the stable versions.
	/// </summary>
	public static List<Release> Releases(out string why)
	{
		why = null;
		List<Release> releases = new List<Release>();
		try
		{
			for (int page = 1; page <= MaxPages; page++)
			{
				string input;
				using (WebClient webClient = Client())
				{
					input = webClient.DownloadString($"https://api.github.com/repos/{Repo}/releases?per_page={PageSize}&page={page}");
				}
				// A JSON array comes out as object[] (an ArrayList only inside a typed dictionary): both are ILists.
				if (!(new JavaScriptSerializer
				{
					MaxJsonLength = 8388608
				}.DeserializeObject(input) is IList items))
				{
					break;
				}
				foreach (object item in items)
				{
					if (!(item is Dictionary<string, object> dictionary) || B(dictionary, "draft") || B(dictionary, "prerelease"))
					{
						continue;
					}
					Release release = ParseRelease(dictionary);
					// build.ps1 names the release zip "TABMP-<version>.zip": that is the asset a launcher can install.
					if (release.Version != null && release.ZipName != null && release.ZipName.StartsWith("TABMP-", StringComparison.OrdinalIgnoreCase))
					{
						releases.Add(release);
					}
				}
				if (items.Count < PageSize)
				{
					break;
				}
			}
		}
		catch (Exception ex)
		{
			why = "couldn't ask GitHub (" + (ex.InnerException ?? ex).Message + ")";
		}
		foreach ((string version, string sha256) in StablePins)
		{
			Version v = Parse(version);
			if (!releases.Any((Release r) => r.Version == v))
			{
				releases.Add(Pinned(version, sha256));
			}
		}
		return releases.OrderByDescending((Release r) => r.Version).ThenByDescending((Release r) => r.PublishedAt).ToList();
	}

	/// <summary>
	/// The last stable version (the newest pin) when this launcher is a test build (ModInfo.Unstable) newer than it:
	/// the version to go back to. Null for a release, and for the last stable version or an older one.
	/// </summary>
	public static Release AdvisedStable()
	{
		(string version, string sha256) = StablePins[0];
		Version current = Parse(TABMP.ModInfo.Version);
		if (!TABMP.ModInfo.Unstable || current == null || current <= Parse(version))
		{
			return null;
		}
		return Pinned(version, sha256);
	}

	/// <summary>A stable version's release from its pin alone: the zip's address on GitHub and the pinned checksum.</summary>
	private static Release Pinned(string version, string sha256)
	{
		string zip = "TABMP-" + version + ".zip";
		return new Release
		{
			Tag = "v" + version,
			Name = "TABMP " + version,
			Page = "https://github.com/" + Repo + "/releases/tag/v" + version,
			Notes = "",
			ZipName = zip,
			ZipUrl = "https://github.com/" + Repo + "/releases/download/v" + version + "/" + zip,
			Sha256 = sha256,
			Version = Parse(version),
			Stable = true
		};
	}

	private static Dictionary<string, object> Json(string text)
	{
		return new JavaScriptSerializer
		{
			MaxJsonLength = 8388608
		}.Deserialize<Dictionary<string, object>>(text);
	}

	/// <summary>One release from the API: its fields, the .zip asset (the first one) and the SHA-256 from its digest or notes.</summary>
	private static Release ParseRelease(Dictionary<string, object> dictionary)
	{
		Release release = new Release
		{
			Tag = S(dictionary, "tag_name"),
			Name = S(dictionary, "name"),
			Page = S(dictionary, "html_url"),
			Notes = (S(dictionary, "body") ?? ""),
			PublishedAt = Date(S(dictionary, "published_at"))
		};
		release.Version = Parse(release.Tag) ?? Parse(release.Name);
		if (dictionary.TryGetValue("assets", out var value) && value is IList assets)
		{
			foreach (Dictionary<string, object> item in assets.OfType<Dictionary<string, object>>())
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
		foreach ((string version, string sha256) in StablePins)
		{
			if (release.Version != null && Parse(version) == release.Version)
			{
				release.Stable = true;
				release.Sha256 = sha256;
				break;
			}
		}
		return release;
	}

	private static string S(IDictionary d, string k)
	{
		if (!d.Contains(k))
		{
			return null;
		}
		return d[k] as string;
	}

	private static bool B(IDictionary d, string k)
	{
		return d.Contains(k) && d[k] is bool flag && flag;
	}

	private static DateTime Date(string s)
	{
		return DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out DateTime when) ? when : default;
	}

	private static bool NotFound(WebException ex)
	{
		return (ex.Response as HttpWebResponse)?.StatusCode == HttpStatusCode.NotFound;
	}

	/// <summary>True if the release is newer than this version.</summary>
	public static bool IsNewer(Release r)
	{
		if (r?.Version != null)
		{
			return r.Version > (Parse((TABMP.ModInfo.Version)) ?? new Version(0, 0));
		}
		return false;
	}

	/// <summary>
	/// Downloads and installs a release; returns null on success, else the reason. Safety checks: the download must
	/// be on GitHub and not oversized, its SHA-256 must match (or the player accepts an unverified one), no zip entry
	/// may point outside the unpack folder, and it must contain the launcher exe and TABMP.Multiplayer.dll.
	/// <para>Files being replaced are moved to _old\&lt;time&gt; first rather than overwritten: Windows lets a running
	/// exe (this launcher) be moved but not overwritten. <see cref="CleanOld"/> removes them at the next start.</para>
	/// </summary>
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
		// The launcher was renamed after 0.13.8: a release has it under the new name or (older releases) the old one.
		string text5 = Directory.GetFiles(text4, ModInfo.LauncherExe, SearchOption.AllDirectories).FirstOrDefault() ?? Directory.GetFiles(text4, ModInfo.OldLauncherExe, SearchOption.AllDirectories).FirstOrDefault();
		if (text5 == null)
		{
			return "the .zip has no \"" + ModInfo.LauncherExe + "\" - not a TABMP release";
		}
		string directoryName = Path.GetDirectoryName(text5);
		if (!File.Exists(Path.Combine(directoryName, "TABMP.Multiplayer.dll")))
		{
			return "the .zip has no TABMP.Multiplayer.dll - not a TABMP release";
		}
		progress("Installing...");
		string path = Path.Combine(modDir, "_old", DateTime.Now.ToString("yyyyMMdd-HHmmss"));
		// The player's own files (settings, game folder, map list, game info) and the runs and logs folders are never replaced.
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
		// Only one launcher is left in the mod folder, and it is the release's: a release with the renamed launcher moves
		// the old-named exe (and its .config) to _old, an older release (before the rename) the current one. A running exe
		// can be moved; ModInfo.LauncherPath then starts the release's launcher.
		if (string.Equals(Path.GetFileName(text5), ModInfo.LauncherExe, StringComparison.OrdinalIgnoreCase))
		{
			string[] array2 = new string[2] { ModInfo.OldLauncherExe, ModInfo.OldLauncherExe + ".config" };
			foreach (string text10 in array2)
			{
				string text11 = Path.Combine(modDir, text10);
				if (File.Exists(text11))
				{
					string text12 = Path.Combine(path, text10);
					Directory.CreateDirectory(Path.GetDirectoryName(text12));
					File.Move(text11, text12);
				}
			}
		}
		else
		{
			string[] array3 = new string[2] { ModInfo.LauncherExe, ModInfo.LauncherExe + ".config" };
			foreach (string text13 in array3)
			{
				string text14 = Path.Combine(modDir, text13);
				if (File.Exists(text14))
				{
					string text15 = Path.Combine(path, text13);
					Directory.CreateDirectory(Path.GetDirectoryName(text15));
					File.Move(text14, text15);
				}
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

	/// <summary>Deletes the files an earlier update moved aside (_old).</summary>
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
