using System;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace TABMP.Launcher;

/// <summary>
/// What changed, for the launcher's "What's new" after an update and its update question. The installed versions'
/// notes come from the mod folder's README-TABMP.txt, where each release has a block: a "TABMP x.y.z (community
/// build). ..." line, then its "- " points (continued on indented lines), then a blank line - newest first.
/// </summary>
internal static class ReleaseNotes
{
	private static readonly Regex Head = new Regex("^TABMP (\\d+(?:\\.\\d+){1,3}) \\(community build\\)", RegexOptions.CultureInvariant);

	/// <summary>
	/// The points of the versions after <paramref name="since"/> (null: of <paramref name="current"/> only) up to
	/// <paramref name="current"/>, newest first and at most <paramref name="maxVersions"/> of them, each under its
	/// version; null if the README has none.
	/// </summary>
	public static string Since(string modDir, Version since, Version current, int maxVersions = 6)
	{
		string path = Path.Combine(modDir, "README-TABMP.txt");
		if (!File.Exists(path))
		{
			return null;
		}
		StringBuilder sb = new StringBuilder();
		int versions = 0;
		bool take = false;
		foreach (string line in File.ReadLines(path))
		{
			Match m = Head.Match(line);
			if (m.Success)
			{
				Version v = Updater.Parse(m.Groups[1].Value);
				take = v != null && v <= current && (since == null ? v == current : v > since) && versions < maxVersions;
				if (take)
				{
					versions++;
					if (sb.Length > 0)
					{
						sb.Append("\n\n");
					}
					sb.Append("TABMP ").Append(v.ToString(3)).Append(':');
				}
				continue;
			}
			if (!take)
			{
				continue;
			}
			if (line.Trim().Length == 0)
			{
				take = false;
			}
			else if (line.StartsWith("- ", StringComparison.Ordinal))
			{
				sb.Append("\n•  ").Append(line.Substring(2).Trim());
			}
			else
			{
				// a point continued on the next line
				sb.Append(' ').Append(line.Trim());
			}
		}
		return versions == 0 ? null : sb.ToString();
	}

	/// <summary>A GitHub release's notes (Markdown) as plain text for a dialog: no bold marks, bullets, at most <paramref name="max"/> characters.</summary>
	public static string Plain(string markdown, int max = 1500)
	{
		if (string.IsNullOrWhiteSpace(markdown))
		{
			return "";
		}
		StringBuilder sb = new StringBuilder();
		foreach (string raw in markdown.Replace("\r", "").Split('\n'))
		{
			string line = raw.Replace("**", "").Replace("`", "");
			if (line.StartsWith("- ", StringComparison.Ordinal))
			{
				sb.Append(sb.Length > 0 ? "\n" : "").Append("•  ").Append(line.Substring(2).Trim());
			}
			else if (line.Trim().Length == 0)
			{
				if (sb.Length > 0 && !sb.ToString().EndsWith("\n\n", StringComparison.Ordinal))
				{
					sb.Append("\n");
				}
			}
			else
			{
				sb.Append(sb.Length > 0 && !line.StartsWith(" ", StringComparison.Ordinal) ? "\n" : " ").Append(line.Trim());
			}
		}
		string text = sb.ToString().Trim();
		return text.Length <= max ? text : text.Substring(0, max).TrimEnd() + "...";
	}
}
