using System.IO;
using System.Linq;

namespace TABMP.MP;

/// <summary>The name of a new co-op game (its save's name) when the launcher leaves it to the mod.</summary>
internal static class GameName
{
	/// <summary>
	/// "&lt;map&gt; co-op", numbered ("The Deep Forest co-op 2", "... 3") when a save of that name - or its auto-saves -
	/// is already in the save folder, so each new game gets a save of its own.
	/// </summary>
	public static string Auto(string map)
	{
		string clean = new string((map ?? "").Where((char c) => char.IsLetterOrDigit(c) || c == ' ').ToArray()).Trim();
		string name = ((clean.Length == 0) ? "TABMP" : clean) + " co-op";
		string dir = null;
		try
		{
			dir = Session.SaveDir();
		}
		catch
		{
		}
		if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
		{
			return name;
		}
		for (int i = 1; ; i++)
		{
			string candidate = (i == 1) ? name : (name + " " + i);
			if (!Taken(dir, candidate))
			{
				return candidate;
			}
		}
	}

	private static bool Taken(string dir, string name)
	{
		return File.Exists(Path.Combine(dir, name + ".zxsav")) || File.Exists(Path.Combine(dir, name + " (autosave 1).zxsav")) || File.Exists(Path.Combine(dir, name + " (autosave 2).zxsav"));
	}
}
