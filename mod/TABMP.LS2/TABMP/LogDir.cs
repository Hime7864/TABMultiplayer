using System.IO;

namespace TABMP;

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

	public static string File(string modDir, string fileName)
	{
		return Path.Combine(Of(modDir), fileName);
	}
}
