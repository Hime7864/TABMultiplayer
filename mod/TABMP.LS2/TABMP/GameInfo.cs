using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace TABMP;

/// <summary>
/// What the launcher can't find out by itself: the game's save folder and its map themes (with the account's locks).
/// The game writes TABMP_gameinfo.txt at the main menu; the launcher reads it.
/// </summary>
public sealed class GameInfo
{
	public const string FileName = "TABMP_gameinfo.txt";

	public string SaveDir = "";

	public List<(int type, string name, bool locked, int order, string description)> Themes = new List<(int, string, bool, int, string)>();

	/// <summary>Reads TABMP_gameinfo.txt; an empty GameInfo if it isn't there (the game hasn't run with the mod yet).</summary>
	public static GameInfo Load(string modDir)
	{
		GameInfo gameInfo = new GameInfo();
		try
		{
			string path = Path.Combine(modDir, "TABMP_gameinfo.txt");
			if (!File.Exists(path))
			{
				return gameInfo;
			}
			string[] array = File.ReadAllLines(path);
			foreach (string text in array)
			{
				int num = text.IndexOf('=');
				if (num <= 0)
				{
					continue;
				}
				string text2 = text.Substring(0, num);
				string text3 = text.Substring(num + 1);
				if (text2 == "savedir")
				{
					gameInfo.SaveDir = text3;
				}
				else if (text2 == "theme")
				{
					string[] array2 = text3.Split('|');
					if (array2.Length >= 5 && int.TryParse(array2[0], out var result) && int.TryParse(array2[3], out var result2))
					{
						gameInfo.Themes.Add((result, array2[1], array2[2] == "1", result2, array2[4]));
					}
				}
			}
			gameInfo.Themes = gameInfo.Themes.OrderBy(((int type, string name, bool locked, int order, string description) x) => x.order).ToList();
		}
		catch
		{
		}
		return gameInfo;
	}

	/// <summary>Writes TABMP_gameinfo.txt (one "key=value" per line; a theme is "type|name|locked|order|description").</summary>
	public static void Write(string modDir, string saveDir, IEnumerable<(int type, string name, bool locked, int order, string description)> themes)
	{
		List<string> list = new List<string>
		{
			"# written by the game at the main menu, read by the launcher",
			"savedir=" + saveDir
		};
		foreach (var theme in themes)
		{
			list.Add($"theme={theme.type}|{C(theme.name)}|{(theme.locked ? 1 : 0)}|{theme.order}|{C(theme.description)}");
		}
		try
		{
			File.WriteAllLines(Path.Combine(modDir, "TABMP_gameinfo.txt"), list);
		}
		catch
		{
		}
		// The fields are separated by '|' and lines by newlines: keep them out of the text.
		static string C(string s)
		{
			return (s ?? "").Replace('|', '/').Replace('\r', ' ').Replace('\n', ' ');
		}
	}
}
