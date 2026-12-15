using System;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace TABMP;

/// <summary>The runtime actually hosting the launcher and game. Wine can advertise a Framework
/// release in the registry even when Mono is running the code.</summary>
public static class RuntimeInfo
{
	[DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
	private static extern IntPtr GetModuleHandle(string name);

	[DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Ansi)]
	private static extern IntPtr GetProcAddress(IntPtr module, string name);

	public static string Describe()
	{
		bool mono = typeof(object).Assembly.GetType("Mono.Runtime") != null;
		IntPtr ntdll = Environment.OSVersion.Platform == PlatformID.Win32NT ? GetModuleHandle("ntdll.dll") : IntPtr.Zero;
		bool wine = ntdll != IntPtr.Zero && GetProcAddress(ntdll, "wine_get_version") != IntPtr.Zero;
		return $"CLR {Environment.Version}, {RuntimeName(mono, wine)}";
	}

	private static string RuntimeName(bool mono, bool wine)
	{
		if (mono) return wine ? "Wine Mono" : "Mono";
		return wine ? NetFrameworkName() + " under Wine" : NetFrameworkName();
	}

	private static string NetFrameworkName()
	{
		try
		{
			using RegistryKey key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\NET Framework Setup\NDP\v4\Full");
			object release = key?.GetValue("Release");
			if (release == null) return ".NET Framework 4.5+ not found in the registry";
			if (!int.TryParse(release.ToString(), out int number)) return ".NET Framework version unknown";
			string version = number >= 533320 ? "4.8.1" : number >= 528040 ? "4.8" : number >= 461808 ? "4.7.2" :
				number >= 461308 ? "4.7.1" : number >= 460798 ? "4.7" : number >= 394802 ? "4.6.2" : "older than 4.6.2";
			return $".NET Framework {version} (release {number})";
		}
		catch (Exception ex) when (ex is System.Security.SecurityException || ex is UnauthorizedAccessException || ex is System.IO.IOException)
		{
			return ".NET Framework version unknown";
		}
	}
}
