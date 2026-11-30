using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace TABMP;

/// <summary>
/// 0.13.10: lets the Steam build's physics integrity check see the real game.
/// <para>Each time it creates a physics world, the Steam DXPhysicsNative.dll checksums "the program it runs in"
/// (GetModuleFileNameA(NULL)) and compares the result with DXPhysicsNative.cfg in the game folder, which holds the
/// checksum of the genuine Steam TheyAreBillions.exe. On a mismatch, after 900-1800 physics steps (about 75-150 s),
/// it slows the physics to 1/10 or 1/100 or passes a bad pointer; the effect and the delay come from the local clock,
/// so two PCs break differently and a co-op game desyncs.</para>
/// <para>Under TABMP the game runs inside the launcher's process, so the DLL checksums the launcher and the check
/// always fails. This class redirects the DLL's own import of GetModuleFileNameA: asked for the main program
/// (a null module), it answers with the path of TheyAreBillions.exe. The check then runs exactly as in normal play.
/// It still fails if that exe really has been modified, so the protection keeps working; it just looks at the right
/// file. Nothing is written to the game folder or to the DLL on disk. The GOG DLL has no such check, so nothing is done there.</para>
/// <para>A/B: --no-steam-physics-path.</para>
/// </summary>
internal static class SteamPhysicsPath
{
	[UnmanagedFunctionPointer(CallingConvention.Winapi)]
	private delegate uint GetModuleFileNameADelegate(IntPtr hModule, IntPtr lpFilename, uint nSize);

	/// <summary>The replacement, kept referenced for the whole run (native code holds a pointer to it).</summary>
	private static GetModuleFileNameADelegate _hook;

	/// <summary>TheyAreBillions.exe's full path in the ANSI code page, as GetModuleFileNameA returns it.</summary>
	private static byte[] _exePath;

	/// <summary>The physics DLL's base address once loaded (null if the redirect isn't installed).</summary>
	private static IntPtr _module;

	/// <summary>True if the loaded DLL is the Steam build whose trap flags are at known places (see <see cref="TrapState"/>).</summary>
	private static bool _knownDll;

	/// <summary>The game folder on the Steam build (null on GOG: <see cref="StateLine"/> then logs nothing).</summary>
	private static string _gameDir;

	/// <summary>Times the DLL asked for the main program's path (once per physics world created).</summary>
	public static int Answered;

	/// <summary>md5 of the Steam DXPhysicsNative.dll the trap addresses below belong to.</summary>
	private const string KnownSteamDllMd5 = "7c08a5fc4029d1ed6e71d573d2ce10d2";

	/// <summary>The three trap flags (one byte each) in that DLL's data section, as offsets from its base address.</summary>
	private static readonly int[] TrapFlagRvas = new int[3] { 0x3AE30, 0x3AE31, 0x3AE32 };

	[DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
	private static extern IntPtr LoadLibraryW(string path);

	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern bool VirtualProtect(IntPtr address, UIntPtr size, uint newProtect, out uint oldProtect);

	/// <summary>The real GetModuleFileNameA (a P/Invoke call goes straight to kernel32, not through the DLL's import table).</summary>
	[DllImport("kernel32.dll", EntryPoint = "GetModuleFileNameA", SetLastError = true)]
	private static extern uint RealGetModuleFileNameA(IntPtr hModule, IntPtr lpFilename, uint nSize);

	/// <summary>Called by Boot on the Steam build: installs the redirect, or (A/B, <paramref name="enabled"/> false) only remembers the folder for the log.</summary>
	public static void Init(string gameDir, bool enabled)
	{
		_gameDir = gameDir;
		if (enabled)
		{
			Install(gameDir);
		}
		else
		{
			Log.Info("Steam physics path: off (--no-steam-physics-path) - the physics DLL's integrity check reads the launcher exe and will fail");
		}
	}

	/// <summary>
	/// Loads the game's physics DLL early (before the engine first uses it; later loads by name get this same module)
	/// and points its import of GetModuleFileNameA at <see cref="Hook"/>. Called by Boot on the Steam build.
	/// </summary>
	private static void Install(string gameDir)
	{
		string dll = Path.Combine(gameDir, "DXPhysicsNative.dll");
		string exe = Path.Combine(gameDir, "TheyAreBillions.exe");
		try
		{
			if (!File.Exists(dll))
			{
				Log.Warn("Steam physics path: " + dll + " not found - nothing done");
				return;
			}
			_knownDll = Diag.Md5(File.ReadAllBytes(dll)) == KnownSteamDllMd5;
			_exePath = Encoding.Default.GetBytes(Path.GetFullPath(exe));
			IntPtr module = LoadLibraryW(dll);
			if (module == IntPtr.Zero)
			{
				Log.Warn($"Steam physics path: couldn't load {dll} (error {Marshal.GetLastWin32Error()}) - nothing done");
				return;
			}
			IntPtr slot = FindImportSlot(module, "kernel32.dll", "GetModuleFileNameA");
			if (slot == IntPtr.Zero)
			{
				Log.Warn("Steam physics path: the physics DLL doesn't import GetModuleFileNameA - nothing done");
				return;
			}
			_hook = Hook;
			IntPtr fn = Marshal.GetFunctionPointerForDelegate(_hook);
			// The import table is read-only once loaded: unprotect the one 8-byte slot, write, restore.
			if (!VirtualProtect(slot, (UIntPtr)8u, 0x04 /* PAGE_READWRITE */, out uint old))
			{
				Log.Warn($"Steam physics path: couldn't unprotect the import slot (error {Marshal.GetLastWin32Error()}) - nothing done");
				return;
			}
			Marshal.WriteIntPtr(slot, fn);
			VirtualProtect(slot, (UIntPtr)8u, old, out uint _);
			_module = module;
			Log.Info("Steam physics path: the physics DLL's integrity check will read " + exe + (_knownDll ? "" : " (DLL build not the known one: trap state can't be checked)"));
		}
		catch (Exception ex)
		{
			Log.Warn("Steam physics path: " + ex.Message + " - nothing done");
		}
	}

	/// <summary>
	/// The address of the import-table slot through which <paramref name="module"/> calls <paramref name="function"/>
	/// of <paramref name="dllName"/>, found by walking the loaded image's PE import directory; zero if it has none.
	/// </summary>
	private static IntPtr FindImportSlot(IntPtr module, string dllName, string function)
	{
		int peHeader = Marshal.ReadInt32(module, 0x3C);
		// PE32+ (64-bit): the optional header starts 24 bytes into the PE header; its data directories start 112
		// bytes into the optional header, and entry 1 is the import directory (RVA, size).
		int importRva = Marshal.ReadInt32(module, peHeader + 24 + 112 + 8);
		if (importRva == 0)
		{
			return IntPtr.Zero;
		}
		// IMAGE_IMPORT_DESCRIPTOR (20 bytes each, ends with a zeroed one): OriginalFirstThunk, TimeDateStamp,
		// ForwarderChain, Name, FirstThunk.
		for (int d = importRva; ; d += 20)
		{
			int originalFirstThunk = Marshal.ReadInt32(module, d);
			int nameRva = Marshal.ReadInt32(module, d + 12);
			int firstThunk = Marshal.ReadInt32(module, d + 16);
			if (nameRva == 0)
			{
				return IntPtr.Zero;
			}
			if (!string.Equals(Marshal.PtrToStringAnsi(module + nameRva), dllName, StringComparison.OrdinalIgnoreCase))
			{
				continue;
			}
			int lookup = (originalFirstThunk != 0) ? originalFirstThunk : firstThunk;
			for (int i = 0; ; i++)
			{
				long entry = Marshal.ReadInt64(module, lookup + i * 8);
				if (entry == 0)
				{
					break;
				}
				// The high bit marks an import by ordinal; otherwise the entry is the RVA of a hint (2 bytes) + name.
				if (entry >= 0 && Marshal.PtrToStringAnsi(module + (int)entry + 2) == function)
				{
					return module + firstThunk + i * 8;
				}
			}
		}
	}

	/// <summary>
	/// The replacement GetModuleFileNameA: for the main program (null module) it returns TheyAreBillions.exe's path,
	/// with the same buffer rules as the real function; any other module goes to the real function.
	/// </summary>
	private static uint Hook(IntPtr hModule, IntPtr lpFilename, uint nSize)
	{
		if (hModule != IntPtr.Zero || _exePath == null)
		{
			return RealGetModuleFileNameA(hModule, lpFilename, nSize);
		}
		Answered++;
		if (nSize == 0)
		{
			return 0u;
		}
		// Copies as much as fits and always ends with a NUL; a truncated result returns nSize, like the real function.
		int n = Math.Min(_exePath.Length, (int)nSize - 1);
		Marshal.Copy(_exePath, 0, lpFilename, n);
		Marshal.WriteByte(lpFilename, n, 0);
		return (_exePath.Length < nSize) ? (uint)_exePath.Length : nSize;
	}

	/// <summary>
	/// A log line on the Steam build (null on GOG): whether the physics DLL's trap is armed. "clear" means the
	/// integrity check passed for every physics world created so far.
	/// </summary>
	public static string StateLine()
	{
		if (_gameDir == null)
		{
			return null;
		}
		return "Steam physics integrity check: " + ((_module != IntPtr.Zero) ? TrapState() : ("redirect off, trap " + (TrapStateUnhooked(_gameDir) ?? "state unknown")));
	}

	/// <summary>Whether the trap is armed (read-only look at its three flags; only for the known DLL).</summary>
	private static string TrapState()
	{
		if (_module == IntPtr.Zero)
		{
			return "redirect not installed";
		}
		if (!_knownDll)
		{
			return $"unknown DLL build (answered {Answered}x)";
		}
		int armed = 0;
		foreach (int rva in TrapFlagRvas)
		{
			armed |= Marshal.ReadByte(_module, rva);
		}
		return ((armed == 0) ? "clear" : "ARMED") + $" (main-program path answered {Answered}x)";
	}

	/// <summary>
	/// For the log when the redirect is off (A/B) on the Steam build: whether the trap is armed, found by looking up the
	/// already-loaded DLL. Null if it isn't loaded or isn't the known build.
	/// </summary>
	private static string TrapStateUnhooked(string gameDir)
	{
		try
		{
			string dll = Path.Combine(gameDir, "DXPhysicsNative.dll");
			if (Diag.Md5(File.ReadAllBytes(dll)) != KnownSteamDllMd5)
			{
				return null;
			}
			IntPtr module = LoadLibraryW(dll);
			if (module == IntPtr.Zero)
			{
				return null;
			}
			int armed = 0;
			foreach (int rva in TrapFlagRvas)
			{
				armed |= Marshal.ReadByte(module, rva);
			}
			return (armed == 0) ? "clear" : "ARMED";
		}
		catch
		{
			return null;
		}
	}
}
