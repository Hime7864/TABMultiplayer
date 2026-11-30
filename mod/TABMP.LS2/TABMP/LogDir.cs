using System.IO;

namespace TABMP;

/// <summary>The mod's "logs" folder (created on first use).</summary>
public static class LogDir
{
	public const string Name = "logs";

	public static string Of(string modDir)
	{
		string text = Path.Combine(modDir, "logs");
		try
		{
			Directory.CreateDirectory(text);
		}
		catch
		{
		}
		return text;
	}

	/// <summary>The full path of a log file in the logs folder.</summary>
	public static string File(string modDir, string fileName)
	{
		return Path.Combine(Of(modDir), fileName);
	}
}
