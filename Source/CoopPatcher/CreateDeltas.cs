using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;

// Compiled by MSBuild only. Steam ships its engine inside the game, so the
// same verified EXE is the source for both engine DLLs as well as the game.
public sealed class CreateDeltas : Task
{
    private const string SteamHash = "695CEF4AD913F9FFD1F9F0508D26862546B130922DB53DCE716051FE9B0A9D2D";
    private const long Raw = 1; // DELTA_FILE_TYPE_SET_RAW_ONLY

    [Required] public string Stock { get; set; }
    [Required] public ITaskItem[] Targets { get; set; }
    [Required] public ITaskItem[] RuntimeFiles { get; set; }
    [Required] public string OutputDirectory { get; set; }

    [StructLayout(LayoutKind.Sequential)]
    private struct DeltaInput
    {
        public IntPtr Start;
        public UIntPtr Size;
        public int Editable;
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("msdelta.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateDeltaW(long fileTypes, long setFlags, long resetFlags,
        string source, string target, string sourceOptions, string targetOptions, DeltaInput globalOptions,
        ref long targetFileTime, uint hashAlgorithm, string delta);

    private static string Hash(string path)
    {
        using var sha = SHA256.Create();
        using var file = File.OpenRead(path);
        return BitConverter.ToString(sha.ComputeHash(file)).Replace("-", "");
    }

    public override bool Execute()
    {
        if (!File.Exists(Stock) || Hash(Stock) != SteamHash)
        {
            Log.LogError("Expected the original Steam 1.0.14.29 executable at {0}. Verify in Steam or set StockDir to the verified backup folder.", Stock);
            return false;
        }

        Directory.CreateDirectory(OutputDirectory);
        using var hashes = new StreamWriter(Path.Combine(OutputDirectory, "Hashes.txt"));
        hashes.WriteLine(SteamHash);
        foreach (var item in Targets)
        {
            string target = item.GetMetadata("FullPath");
            string name = Path.GetFileName(target);
            string delta = Path.Combine(OutputDirectory, name + ".delta");
            long fileTime = 116444736000000000L; // Fixed FILETIME (1970-01-01), independent of build time.
            if (!CreateDeltaW(Raw, 0, 0, Stock, target, null, null, default, ref fileTime, 0, delta))
            {
                var error = new Win32Exception(Marshal.GetLastWin32Error());
                Log.LogError("Cannot create {0}: {1} ({2})", delta, error.Message, error.NativeErrorCode);
                return false;
            }
            hashes.WriteLine(name + " " + Hash(target));
        }
        foreach (var item in RuntimeFiles)
        {
            string path = item.GetMetadata("FullPath");
            hashes.WriteLine(Path.GetFileName(path) + " " + Hash(path));
        }
        return true;
    }
}
