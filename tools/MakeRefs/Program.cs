using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using TABMP;
using TABMP.Weaving;

namespace TABMP.MakeRefs;

/// <summary>
/// Build tool: makes refs/DXVision.woven.dll, the engine the mod is compiled against, from the builder's own copy of
/// They Are Billions. The engine is the game's code, so it can't be in the repository; every builder makes it from
/// their own game instead, the same way the mod makes it on a player's PC at runtime:
/// <list type="number">
/// <item>recognise the game build (GOG or Steam) by the MD5 of TheyAreBillions.exe;</item>
/// <item>take DXVision.dll out of the exe, where it is stored encrypted and compressed, using the game's own decryption;</item>
/// <item>weave the mod's hooks into it with <see cref="Weaver"/> and the hook interface (TABMP.SimShim.dll).</item>
/// </list>
/// Usage: MakeRefs --game-dir "&lt;They Are Billions folder&gt;" --shim &lt;TABMP.SimShim.dll&gt; --out &lt;file&gt;
///        [--steamworks-out &lt;file&gt;] (the game's Steamworks.NET, which the launcher's Steam party compiles against)
/// </summary>
internal static class Program
{
	private static int Main(string[] args)
	{
		string gameDir = Arg(args, "--game-dir");
		string shimPath = Arg(args, "--shim");
		string outPath = Arg(args, "--out");
		string steamworksOut = Arg(args, "--steamworks-out");
		if (gameDir == null || shimPath == null || outPath == null)
		{
			Console.Error.WriteLine("Usage: MakeRefs --game-dir \"<They Are Billions folder>\" --shim <TABMP.SimShim.dll> --out <file>");
			return 2;
		}
		try
		{
			string exe = Path.Combine(gameDir, "TheyAreBillions.exe");
			if (!File.Exists(exe))
			{
				throw new FileNotFoundException("TheyAreBillions.exe isn't in " + gameDir);
			}
			string md5 = Md5(File.ReadAllBytes(exe));
			GameBuild build = ModInfo.BuildFor(md5);
			if (build == null)
			{
				throw new InvalidDataException("this TheyAreBillions.exe (md5 " + md5 + ") isn't a build TABMP supports (" + ModInfo.SupportedList + ")");
			}
			Console.WriteLine("Game: " + build.Name + " build, " + exe);

			byte[] original = ExtractAssembly(exe, build, "DXVISION");
			Console.WriteLine($"Engine taken out of the game: {original.Length} bytes, md5 {Md5(original)}");

			byte[] woven = Weaver.Weave(original, File.ReadAllBytes(shimPath), Path.GetDirectoryName(typeof(object).Assembly.Location), out string report);
			Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath)));
			File.WriteAllBytes(outPath, woven);
			Console.WriteLine($"Woven engine written: {outPath} ({woven.Length} bytes, md5 {Md5(woven)})");
			Console.WriteLine("  " + report.Replace("\n", "\n  "));
			if (steamworksOut != null)
			{
				byte[] steamworks = ExtractAssembly(exe, build, "STEAMWORKS.NET");
				Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(steamworksOut)));
				File.WriteAllBytes(steamworksOut, steamworks);
				Console.WriteLine($"Steamworks.NET written: {steamworksOut} ({steamworks.Length} bytes, md5 {Md5(steamworks)})");
			}
			return 0;
		}
		catch (Exception e)
		{
			Console.Error.WriteLine("MakeRefs failed: " + (e.InnerException ?? e).Message);
			return 1;
		}
	}

	/// <summary>The value after <paramref name="name"/> on the command line, or null.</summary>
	private static string Arg(string[] args, string name)
	{
		int i = Array.IndexOf(args, name);
		return (i >= 0 && i + 1 < args.Length) ? args[i + 1] : null;
	}

	/// <summary>
	/// One of the game's embedded assemblies (DXVision, Steamworks.NET, ...) from the exe: the embedded resource is
	/// decrypted with the game's own method (found through the build's obfuscated names in <see cref="GameBuild"/>),
	/// then inflated. The same steps as TABMP.Embedded.Extract.
	/// </summary>
	private static byte[] ExtractAssembly(string exe, GameBuild build, string name)
	{
		string resource = build.Assemblies.Single(a => a.name == name).resource;
		Assembly game = Assembly.LoadFrom(exe);
		MethodInfo decrypt = game.GetType(Esc(build.LoaderType), throwOnError: true)
			.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
			.Single(m => m.Name == build.DecryptMethod && m.GetParameters().Length == 1 && m.ReturnType == typeof(byte[]));
		byte[] data;
		using (Stream stream = game.GetManifestResourceStream(resource))
		{
			if (stream == null)
			{
				throw new InvalidDataException("the game has no embedded resource " + resource);
			}
			data = new byte[stream.Length];
			int read;
			for (int i = 0; i < data.Length; i += read)
			{
				read = stream.Read(data, i, data.Length - i);
				if (read <= 0)
				{
					break;
				}
			}
		}
		data = (byte[])decrypt.Invoke(null, new object[1] { data });
		// Bytes 4-7 hold the uncompressed length; its byte order differs between builds, so both readings are accepted.
		int lenA = (data[4] << 24) | (data[5] << 8) | data[6] | (data[7] << 16);
		int lenB = (data[4] << 24) | (data[5] << 16) | (data[6] << 8) | data[7];
		byte[] result;
		using (DeflateStream deflate = new DeflateStream(new MemoryStream(data, 8, data.Length - 8), CompressionMode.Decompress))
		using (MemoryStream ms = new MemoryStream())
		{
			deflate.CopyTo(ms);
			result = ms.ToArray();
		}
		if (result.Length != lenA && result.Length != lenB)
		{
			throw new InvalidDataException($"the engine came out as {result.Length} bytes, the header says {lenA} / {lenB}");
		}
		return result;
	}

	/// <summary>Escapes the characters that are special in a type name for Assembly.GetType (the obfuscated names contain them).</summary>
	private static string Esc(string n)
	{
		StringBuilder sb = new StringBuilder();
		foreach (char c in n)
		{
			if (",+&*[]\\".IndexOf(c) >= 0)
			{
				sb.Append('\\');
			}
			sb.Append(c);
		}
		return sb.ToString();
	}

	private static string Md5(byte[] b)
	{
		using MD5 md5 = MD5.Create();
		return string.Concat(md5.ComputeHash(b).Select(x => x.ToString("x2")));
	}
}
