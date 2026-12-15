using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using Mono.Cecil;
using TABMP.Weaving;

namespace TABMP;

/// <summary>
/// Supplies the game's engine assemblies. TheyAreBillions.exe carries DXVision and its other libraries as encrypted,
/// compressed resources and loads them itself through AssemblyResolve. The mod resolves them first: it decrypts them
/// with the game's own decrypt method and, for DXVision, hands out the chosen engine instead:
/// "woven" (the game's DXVision with the mod's determinism hooks woven in, see <see cref="Weaver"/>),
/// "rebuilt" (DXVision.Rebuilt.dll, a recompiled engine with the hooks in its source) or the original.
/// </summary>
public static class Embedded
{
	private static Assembly _game;

	private static string _rebuiltPath;

	private static string _engine;

	private static string _modDir;

	private static MethodInfo _decrypt;

	/// <summary>Each assembly is loaded once; later requests get the same one.</summary>
	private static readonly Dictionary<string, Assembly> _loaded = new Dictionary<string, Assembly>(StringComparer.OrdinalIgnoreCase);

	private static (string name, string resource)[] Items => ModInfo.Build.Assemblies;

	/// <summary>Which engine was loaded: "woven", "rebuilt" or "embedded" (the original). Both players must use the same.</summary>
	public static string DXVisionSource { get; private set; }

	public static string DXVisionMd5 { get; private set; }

	public static Assembly DXVision { get; private set; }

	/// <summary>Hooks AssemblyResolve; must run before the game first needs DXVision.</summary>
	public static void Install(Assembly game, string engine, string modDir)
	{
		_game = game;
		_engine = engine;
		_modDir = modDir;
		_rebuiltPath = ((engine == "rebuilt") ? Path.Combine(modDir, "DXVision.Rebuilt.dll") : null);
		AppDomain.CurrentDomain.AssemblyResolve += OnResolve;
		Log.Info("Engine loader installed; DXVision will come from " + ((engine == "woven") ? "the game exe, with the mod's hooks woven in" : (_rebuiltPath ?? "the game exe (original)")));
	}

	/// <summary>
	/// One embedded assembly's bytes (e.g. "STEAMWORKS.NET") for code outside the game's AppDomain - the launcher's Steam
	/// party. Loads the exe only to read its resources and use its decrypt method; ModInfo.Build must be the exe's build.
	/// </summary>
	public static byte[] ExtractFrom(string exePath, string name)
	{
		lock (_loaded)
		{
			if (_game == null)
			{
				_game = Assembly.LoadFrom(exePath);
			}
		}
		string resource = Items.Single(((string name, string resource) a) => a.name == name).resource;
		return Extract(resource);
	}

	/// <summary>Where the woven engine is cached (engine\DXVision.TABMP.dll).</summary>
	public static string WovenPath(string modDir)
	{
		return Path.Combine(modDir, "engine", "DXVision.TABMP.dll");
	}

	// The launcher runs in another AppDomain. Give it a short diagnosis even when the CLR
	// replaces the resolver's exception with a generic assembly load error.
	private static void EngineIssue(string message, Exception error, bool cacheOnly = false)
	{
		if (cacheOnly)
		{
			Log.Warn(message + " " + error.Message);
		}
		else
		{
			Log.Error(message, error);
		}
		AppDomain.CurrentDomain.SetData("TABMP.EngineIssue", $"{message} {error.GetBaseException().Message} See {Log.FilePath}");
	}

	/// <summary>Reuse a matching cache or weave the game's engine. Keep Cecil references inside this
	/// method so a missing Mono.Cecil.dll is caught by the caller, even at JIT time.</summary>
	[MethodImpl(MethodImplOptions.NoInlining)]
	private static byte[] Woven(byte[] original)
	{
		byte[] array;
		using (Stream stream = typeof(Embedded).Assembly.GetManifestResourceStream("TABMP.SimShim.dll"))
		{
			if (stream == null)
			{
				throw new InvalidDataException("TABMP.Multiplayer.dll has no embedded TABMP.SimShim.dll.");
			}
			array = new byte[stream.Length];
			int num;
			for (int i = 0; i < array.Length; i += num)
			{
				num = stream.Read(array, i, array.Length - i);
				if (num <= 0)
				{
					break;
				}
			}
		}
		string text = $"original {Diag.Md5(original)}; shim {Diag.Md5(array)}; weaver {TABMP.Weaving.Weaver.Version}; cecil {typeof(AssemblyDefinition).Assembly.GetName().Version}";
		string text2 = WovenPath(_modDir);
		string path = Path.ChangeExtension(text2, ".txt");
		try
		{
			if (File.Exists(text2) && File.Exists(path))
			{
				string[] array2 = File.ReadAllLines(path);
				byte[] array3 = File.ReadAllBytes(text2);
				if (array2.Length >= 2 && array2[0] == text && array2[1] == "woven " + Diag.Md5(array3))
				{
					Log.Info("Woven engine from the cache: " + text2);
					return array3;
				}
				Log.Info("The cached woven engine is out of date or damaged - weaving again");
			}
		}
		catch (Exception ex)
		{
			Log.Warn($"Couldn't read the cache at {text2} ({ex.Message}). Regenerating it from TheyAreBillions.exe.");
		}
		Stopwatch stopwatch = Stopwatch.StartNew();
		byte[] array4 = Weaver.Weave(original, array, Path.GetDirectoryName(typeof(object).Assembly.Location), out var report);
		Log.Info("Wove the engine in " + stopwatch.ElapsedMilliseconds + " ms: " + report.Replace("\n", "\n    "));
		try
		{
			Directory.CreateDirectory(Path.GetDirectoryName(text2));
			File.WriteAllBytes(text2, array4);
			File.WriteAllLines(path, new string[3]
			{
				text,
				"woven " + Diag.Md5(array4),
				"; TABMP builds this from your game's own engine (TheyAreBillions.exe) when the engine option is 'woven'. Safe to delete: it is made again."
			});
			Log.Info("Cached the woven engine: " + text2);
		}
		catch (Exception ex2)
		{
			EngineIssue($"DXVision was generated in memory but couldn't be cached at {text2}. This run can continue. Check free space and write access to the engine folder.", ex2, cacheOnly: true);
		}
		return array4;
	}

	/// <summary>Escapes the characters that are special in a type name for Type.GetType (the obfuscated names contain them).</summary>
	private static string Esc(string n)
	{
		StringBuilder stringBuilder = new StringBuilder();
		foreach (char value in n)
		{
			if (",+&*[]\\".IndexOf(value) >= 0)
			{
				stringBuilder.Append('\\');
			}
			stringBuilder.Append(value);
		}
		return stringBuilder.ToString();
	}

	/// <summary>The game's own method that decrypts its embedded assemblies (byte[] to byte[]), found by the build's names.</summary>
	private static MethodInfo Decryptor()
	{
		if (_decrypt != null)
		{
			return _decrypt;
		}
		_decrypt = _game.GetType(Esc(ModInfo.Build.LoaderType), throwOnError: true).GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic).Single((MethodInfo m) => m.Name == ModInfo.Build.DecryptMethod && m.GetParameters().Length == 1 && m.ReturnType == typeof(byte[]));
		return _decrypt;
	}

	/// <summary>Reads, decrypts and inflates one embedded assembly from the game exe.</summary>
	public static byte[] Extract(string resource)
	{
		byte[] array;
		using (Stream stream = _game.GetManifestResourceStream(resource))
		{
			if (stream == null)
			{
				throw new InvalidDataException($"TheyAreBillions.exe has no embedded resource '{resource}' for the {ModInfo.Build.Name} build.");
			}
			array = new byte[stream.Length];
			int num;
			for (int i = 0; i < array.Length; i += num)
			{
				num = stream.Read(array, i, array.Length - i);
				if (num <= 0)
				{
					break;
				}
			}
		}
		array = (byte[])Decryptor().Invoke(null, new object[1] { array });
		// Bytes 4-7 hold the uncompressed length; its byte order differs between builds, so both readings are accepted.
		int num2 = (array[4] << 24) | (array[5] << 8) | array[6] | (array[7] << 16);
		int num3 = (array[4] << 24) | (array[5] << 16) | (array[6] << 8) | array[7];
		byte[] array2;
		using (DeflateStream deflateStream = new DeflateStream(new MemoryStream(array, 8, array.Length - 8), CompressionMode.Decompress))
		{
			using MemoryStream memoryStream = new MemoryStream(Math.Max(Math.Min(Math.Max(num2, num3), 67108864), 65536));
			deflateStream.CopyTo(memoryStream);
			array2 = memoryStream.ToArray();
		}
		if (array2.Length != num2 && array2.Length != num3)
		{
			throw new InvalidDataException($"Embedded assembly {resource}: {array2.Length} bytes, header says {num2} / {num3}");
		}
		return array2;
	}

	/// <summary>AssemblyResolve handler: serves the game's embedded assemblies, with the chosen engine for DXVision.</summary>
	private static Assembly OnResolve(object sender, ResolveEventArgs args)
	{
		string text = new AssemblyName(args.Name).Name.ToUpperInvariant();
		// The desktop assembly is loaded from bytes. Its renderer factory must use this game
		// domain's mod instance, not a second copy from another install.
		if (args.Name == typeof(Embedded).Assembly.FullName) return typeof(Embedded).Assembly;
		(string, string)[] items = Items;
		for (int i = 0; i < items.Length; i++)
		{
			var (text2, resource) = items[i];
			if (text2 != text)
			{
				continue;
			}
			lock (_loaded)
			{
				if (_loaded.TryGetValue(text2, out var value))
				{
					return value;
				}
				string text3 = "embedded";
				byte[] array2 = null;
				try
				{
					if (text2 == "DXVISION")
					{
						byte[] array = Extract(resource);
						Log.Info("Original (embedded) DXVision md5 " + Diag.Md5(array) + ", " + array.Length + " bytes");
						array2 = array;
						if (_engine == "woven")
						{
							try
							{
								array2 = Woven(array);
								text3 = "woven";
							}
							catch (Exception error)
							{
								EngineIssue("Couldn't generate DXVision.TABMP.dll. Falling back to the original engine without co-op hooks. " +
									"Extract the complete TABMP release into a clean folder so TABMP.Multiplayer.dll and Mono.Cecil.dll match. Don't copy another player's engine.", error);
							}
						}
						else if (_rebuiltPath != null)
						{
							if (File.Exists(_rebuiltPath))
							{
								array2 = File.ReadAllBytes(_rebuiltPath);
								text3 = "rebuilt";
							}
							else
							{
								Log.Warn("DXVision.Rebuilt.dll not found at " + _rebuiltPath + " - FALLING BACK to the original engine");
							}
						}
					}
					else
					{
						array2 = Extract(resource);
						if (text2 == "DXPLATFORM_DESKTOP" && Config.Current.Dx11 && string.IsNullOrEmpty(Config.Current.MapPreview))
						{
							try
							{
								array2 = RendererWeaver.Weave(array2);
								text3 = "DX11 desktop";
							}
							catch (InvalidDataException error)
							{
								Log.Warn("Incompatible desktop platform; using Direct3D 9: " + error.Message);
							}
						}
					}
					value = Assembly.Load(array2);
					_loaded[text2] = value;
					string text4 = Diag.Md5(array2);
					if (text2 == "DXVISION")
					{
						DXVision = value;
						DXVisionSource = text3;
						DXVisionMd5 = text4;
					}
					Log.Info(string.Format("Loaded {0} {1}, md5 {2}, {3} bytes (requested by: {4})", text3, value.FullName, text4, array2.Length, args.RequestingAssembly?.GetName().Name ?? "?"));
					return value;
				}
				catch (Exception e)
				{
					if (text2 != "DXVISION")
					{
						Log.Error("Failed to load " + text2, e);
					}
					else if (array2 == null)
					{
						EngineIssue("Couldn't extract DXVision from TheyAreBillions.exe. Verify the game files in Steam or GOG and check the selected game folder.", e);
					}
					else
					{
						string advice = text3 == "woven"
							? $"Close TABMP and delete {WovenPath(_modDir)} to regenerate it on the next start."
							: text3 == "rebuilt"
								? "Move DXVision.Rebuilt.dll out of the mod folder and restart to use the woven engine."
								: "Verify the game files in Steam or GOG.";
						EngineIssue($"Couldn't load the {text3} DXVision engine. {advice} If it still fails, attach the launcher and game logs to your report.", e);
					}
					return null;
				}
			}
		}
		return null;
	}
}
