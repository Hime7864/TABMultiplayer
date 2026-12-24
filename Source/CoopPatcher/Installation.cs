using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace CoopPatcher;

internal sealed class Installation
{
    internal const string Game = "TheyAreBillions.exe";
    internal const string BackupFolder = "TAB-Coop.backup";
    private const string Marker = "TAB-Coop.install";
    private const string LegacySignature = "TAB-Coop/1";
    // Steam and the earlier local rebuild both report 1.0.14.29. Only the
    // Steam binary matches the original DXPhysicsNative.cfg.
    private static readonly string SteamHash;
    private const string RebuildHash = "C429057787948600DD26E9CC5E3622AA0A6317124A94C811540D9DFEFBD48C99";
    internal enum GameBuild { Steam, Rebuild, Coop, Missing }
    private static readonly Assembly Package = typeof(Installation).Assembly;
    private static readonly Dictionary<string, string> TargetHashes = new();
    private static readonly string[] Payload;

    static Installation()
    {
        using var hashes = new StreamReader(Package.GetManifestResourceStream("Hashes.txt"));
        SteamHash = hashes.ReadLine();
        while (hashes.ReadLine() is string line)
        {
            int split = line.LastIndexOf(' ');
            TargetHashes.Add(line.Substring(0, split), line.Substring(split + 1));
        }
        // Preserve the exact /2 backup fingerprint order, including the EXE last.
        Payload = TargetHashes.Keys.OrderBy(name => name == Game).ThenBy(name => name, StringComparer.Ordinal).ToArray();
    }

    private static readonly string[] Dependencies = {
        "Bass.Net.dll", "bass.dll", "CSteamworks.dll", "steam_api64.dll", "SlimDX.dll",
        "DXPhysicsNative.dll", "D3DCompiler_43.dll", "GalaxyCSharp.dll", "Ionic.Zip.dll", "SmartPropertyGrid.dll"
    };
    private readonly string root;
    private readonly string backup;
    private readonly string legacy;
    private string Executable => Path.Combine(root, Game);
    internal bool Installed => Directory.Exists(backup);
    internal bool LegacyInstalled => Directory.Exists(legacy) &&
        (File.GetAttributes(legacy) & FileAttributes.ReparsePoint) == 0 &&
        File.Exists(Path.Combine(legacy, Marker)) && File.ReadAllText(Path.Combine(legacy, Marker)) == LegacySignature;

    internal Installation(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory)) throw new ArgumentException("Choose the folder containing " + Game + ".");
        root = Path.GetFullPath(directory);
        backup = Path.Combine(root, BackupFolder);
        legacy = Path.Combine(root, "TAB-Coop");
    }

    private static string FileHash(string path)
    {
        using var sha = SHA256.Create();
        using var file = File.OpenRead(path);
        return BitConverter.ToString(sha.ComputeHash(file)).Replace("-", "");
    }

    private static InvalidDataException NeedsSteam() =>
        new("The local rebuild cannot be used for this update. Verify game files in Steam to restore the original 1.0.14.29 game, then run the patcher again.");

    private void CheckData(string name, string expected)
    {
        if (!string.Equals(FileHash(Path.Combine(root, name)), expected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(name + " does not match the supported Steam 1.0.14.29 data. Verify the game in Steam first.");
    }

    internal GameBuild CheckGame()
    {
        foreach (string name in new[] { "ZXGame.dxgal", "ZXStrings.dat", "ZXCampaign.dat" }.Concat(Dependencies))
            if (!File.Exists(Path.Combine(root, name))) throw new FileNotFoundException("Missing " + name + ". Select the original 64-bit Steam game folder.");
        foreach (string folder in new[] { "ZXGame_Data", "Fonts", "Cursors", "VLib" })
            if (!Directory.Exists(Path.Combine(root, folder))) throw new DirectoryNotFoundException("Missing game directory: " + folder);
        var build = CheckExecutable();
        CheckData("ZXGame.dxprj", "e77eda729e83aad47923e46614392d66fed69a2d78efd7f05a67bd498b1cd618");
        CheckData("ZXRules.dat", "e2f80bfb4910165737e346fa32334d28895ff3dc52e87f1bb3352ee73e5988e6");
        return build;
    }

    private GameBuild CheckExecutable()
    {
        if (Installed && !File.Exists(Executable)) return GameBuild.Missing;
        string hash = FileHash(Executable);
        if (hash == SteamHash) return GameBuild.Steam;
        if (hash == RebuildHash) return Installed ? GameBuild.Rebuild : throw NeedsSteam();
        if (FileVersionInfo.GetVersionInfo(Executable).FileDescription == "They Are Billions Co-op")
        {
            if (Installed) return GameBuild.Coop;
            throw new InvalidDataException("The co-op EXE has no original backup. Verify the game in Steam before reinstalling.");
        }
        throw new InvalidDataException($"Unrecognized {Game} (SHA-256 {hash.Substring(0, 12)}…). Verify the 1.0.14.29 game in Steam. No files replaced.");
    }

    private static void CheckOwned(string directory, IEnumerable<string> allowed)
    {
        if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Refusing to modify a linked directory: " + directory);
        var names = new HashSet<string>(allowed.Append(Marker), StringComparer.OrdinalIgnoreCase);
        foreach (string path in Directory.EnumerateFileSystemEntries(directory))
            if (!names.Contains(Path.GetFileName(path)) || (File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new IOException("Move this unrecognized file or directory to safety first: " + path);
    }

    private static void CheckClosed(string path)
    {
        if (Directory.Exists(path)) throw new IOException("A folder occupies the file path " + path);
        if (!File.Exists(path)) return;
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Refusing to replace a linked file: " + path);
        try { using var handle = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException ex) { throw new IOException("Close the game and any programs using " + Path.GetFileName(path) + " before continuing.", ex); }
    }

    private static string Fingerprint(string directory) => Fingerprint(name => Path.Combine(directory, name));

    private static string Fingerprint(Func<string, string> source)
    {
        // The file list comes from the embedded payload, never from a path in
        // the manifest. A dash means the file did not exist on this machine.
        return "TAB-Coop/2\n" + string.Join("\n", Payload.Select(name =>
        {
            string path = source(name);
            return name + " " + (File.Exists(path) ? FileHash(path) : "-");
        }));
    }

    private static string VerifyBackup(string directory)
    {
        if (!Directory.Exists(directory)) throw new InvalidDataException("No Steam co-op installation found.");
        CheckOwned(directory, Payload);
        string exe = Path.Combine(directory, Game);
        string marker = Path.Combine(directory, Marker);
        string hash = File.Exists(exe) ? FileHash(exe) : null;
        if ((hash != SteamHash && hash != RebuildHash) || !File.Exists(marker) ||
            File.ReadAllText(marker) != Fingerprint(directory))
            throw new InvalidDataException("The original files in " + BackupFolder + " are damaged. Verify the game files in Steam, then choose Update / repair or Uninstall here.");
        return hash;
    }

    private static bool IsLibrary(string name) => name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase);

    // A protected backup must not make the restored game read-only.
    private static void CopyWritable(string source, string target)
    {
        File.Copy(source, target);
        File.SetAttributes(target, FileAttributes.Normal);
    }

    private string StageBackup(string staging, GameBuild build, bool restore)
    {
        string source = root;
        if (Installed)
        {
            string saved = null;
            try { saved = VerifyBackup(backup); }
            catch (InvalidDataException) when (build == GameBuild.Steam)
            {
                // Steam has already restored the originals. Back those up instead.
            }
            if (saved == SteamHash)
            {
                if (!Payload.Any(name => IsLibrary(name) && File.Exists(Path.Combine(backup, name)))) return backup;
                source = backup;
            }
            else if (build != GameBuild.Steam)
            {
                if (restore) return backup;
                throw NeedsSteam();
            }
        }
        if (source == root) CheckData("DXPhysicsNative.cfg", "9ca59e9fb39702d1c0483f9658580f9d8cbd9d0e738ee97b618ed174cf6a04fa");

        // Steam ships none of these DLLs, and verifying the game leaves the
        // patcher's copies in place. Restoring one as an original would keep the
        // original game running on the co-op engine.
        string Original(string name) => IsLibrary(name) ? null : Path.Combine(source, name);
        string originals = Path.Combine(staging, "originals");
        Directory.CreateDirectory(originals);
        foreach (string name in Payload)
        {
            string path = Original(name);
            if (File.Exists(path)) CopyWritable(path, Path.Combine(originals, name));
        }
        File.WriteAllText(Path.Combine(originals, Marker), Fingerprint(Original));
        if (VerifyBackup(originals) != SteamHash) throw NeedsSteam();
        return originals;
    }

    private void PublishBackup(string originals)
    {
        if (originals == backup) return;
        // Keep the previous recovery set intact. Publish the verified Steam
        // set before replacing any live files, including during uninstall.
        string archive = null;
        if (Installed)
        {
            archive = backup + ".previous-" + Guid.NewGuid().ToString("N");
            Directory.Move(backup, archive);
        }
        try { Directory.Move(originals, backup); }
        catch
        {
            if (archive != null) Directory.Move(archive, backup);
            throw;
        }
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("msdelta.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool ApplyDeltaW(long flags, string source, string delta, string target);

    private static void StagePayload(string staging, string stock)
    {
        foreach (string name in Payload)
        {
            string target = Path.Combine(staging, name);
            using Stream delta = Package.GetManifestResourceStream("Delta." + name);
            if (delta == null)
            {
                using Stream source = Package.GetManifestResourceStream("Payload." + name);
                using var output = File.Create(target);
                source.CopyTo(output);
            }
            else
            {
                string patch = target + ".delta";
                using (var output = File.Create(patch)) delta.CopyTo(output);
                if (!ApplyDeltaW(0, stock, patch, target))
                {
                    var error = new Win32Exception(Marshal.GetLastWin32Error());
                    throw new InvalidDataException($"Could not reconstruct {name}: {error.Message} ({error.NativeErrorCode}). Download the patcher again.", error);
                }
            }
            if (FileHash(target) != TargetHashes[name])
                throw new InvalidDataException(name + " failed verification. Download the patcher again. No files replaced.");
        }
    }

    private void VerifyPayload()
    {
        foreach (string name in Payload)
            if (TargetHashes[name] != FileHash(Path.Combine(root, name)))
                throw new InvalidDataException(name + " differs from this build. Install again to update or repair.");
    }

    internal void VerifyInstalledFiles(GameBuild build)
    {
        string saved = VerifyBackup(backup);
        if (build == GameBuild.Missing)
            throw new InvalidDataException(Game + " is missing. Choose Update / repair to reinstall co-op, or Uninstall to restore the original game.");
        if (build == GameBuild.Steam)
            throw new InvalidDataException("Steam restored the original EXE, but co-op libraries remain. Choose Update / repair to reinstall co-op, or Uninstall to return to the original game.");
        if (saved != SteamHash) throw NeedsSteam();
        VerifyPayload();
    }

    internal void Verify() => VerifyInstalledFiles(CheckGame());

    private void ReplaceFiles(GameBuild build, bool restore)
    {
        bool retireLegacy = LegacyInstalled;
        if (retireLegacy)
        {
            CheckOwned(legacy, Payload.Concat(Dependencies));
            // A running v1 game uses only its private binaries. Leave that
            // directory alone until the next update instead of interrupting it.
            foreach (string path in Directory.EnumerateFiles(legacy))
            {
                try { CheckClosed(path); }
                catch (IOException ex) when (!restore && ex.InnerException is IOException io && (io.HResult & 0xffff) is 32 or 33)
                {
                    retireLegacy = false;
                    break;
                }
            }
        }
        foreach (string name in Payload) CheckClosed(Path.Combine(root, name));
        string staging = Path.Combine(root, "TAB-Coop.stage-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        var applied = new Stack<string>();
        try
        {
            string originals = StageBackup(staging, build, restore);
            if (restore)
            {
                foreach (string name in Payload)
                {
                    string original = Path.Combine(originals, name);
                    if (File.Exists(original)) CopyWritable(original, Path.Combine(staging, name));
                }
            }
            else StagePayload(staging, Path.Combine(originals, Game));
            PublishBackup(originals);

            try
            {
                // Same-volume replacements retain rollback files. Commit the
                // executable last, after the matching DLLs and physics config.
                foreach (string name in Payload)
                {
                    string current = Path.Combine(root, name);
                    string next = Path.Combine(staging, name);
                    string old = next + ".previous";
                    if (!File.Exists(current))
                    {
                        if (!File.Exists(next)) continue;
                        File.Move(next, current);
                    }
                    else if (!File.Exists(next)) File.Move(current, old);
                    else
                    {
                        if (FileHash(current) == (restore ? FileHash(next) : TargetHashes[name])) continue;
                        File.Replace(next, current, old);
                    }
                    applied.Push(name);
                }
                if (!restore) VerifyPayload();
                else if (Fingerprint(root) != File.ReadAllText(Path.Combine(backup, Marker)))
                    throw new InvalidDataException("Restoration failed verification. The backup was retained.");
                if (retireLegacy) Directory.Move(legacy, Path.Combine(staging, "legacy"));
                if (restore) Directory.Move(backup, Path.Combine(staging, "restored"));
            }
            catch
            {
                while (applied.Count > 0)
                {
                    string name = applied.Peek();
                    string current = Path.Combine(root, name);
                    string old = Path.Combine(staging, name + ".previous");
                    if (!File.Exists(old)) File.Delete(current);
                    else if (File.Exists(current)) File.Replace(old, current, null);
                    else File.Move(old, current);
                    applied.Pop();
                }
                if (Directory.Exists(Path.Combine(staging, "legacy")))
                    Directory.Move(Path.Combine(staging, "legacy"), legacy);
                throw;
            }
            applied.Clear();
        }
        finally
        {
            // Keep any remaining recovery files if rollback itself was blocked.
            if (applied.Count == 0)
            {
                foreach (string path in Directory.EnumerateFileSystemEntries(staging, "*", SearchOption.AllDirectories))
                    File.SetAttributes(path, FileAttributes.Normal);
                Directory.Delete(staging, true);
            }
        }
    }

    // The open handle is the lock, not the file. A power cut can leave the file behind.
    private FileStream LockInstallation() => new FileStream(Path.Combine(root, "TAB-Coop.lock"),
        FileMode.OpenOrCreate, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);

    internal void Install()
    {
        using var gate = LockInstallation();
        ReplaceFiles(CheckGame(), restore: false);
    }

    internal void Remove()
    {
        using var gate = LockInstallation();
        if (Installed)
        {
            ReplaceFiles(CheckExecutable(), restore: true);
        }
        else
        {
            if (!LegacyInstalled) throw new InvalidDataException("No co-op installation found.");
            CheckOwned(legacy, Payload.Concat(Dependencies));
            foreach (string path in Directory.EnumerateFiles(legacy)) CheckClosed(path);
            foreach (string name in Payload.Concat(Dependencies)) File.Delete(Path.Combine(legacy, name));
            File.Delete(Path.Combine(legacy, Marker));
            Directory.Delete(legacy);
        }
    }

    internal void Play()
    {
        Verify();
        Process.Start(new ProcessStartInfo(Executable) { WorkingDirectory = root, UseShellExecute = false });
    }
}
