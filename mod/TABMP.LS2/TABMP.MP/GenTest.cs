using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using TABMP.Sim;

namespace TABMP.MP;

/// <summary>
/// 0.13.0 map test (runs when the launcher's "Test keys" are on, at every new hosted or recorded game): can a game start
/// without the host's reload?
///   A = the freshly made map, just before the start save;
///   B = the same game after the save is loaded again (what happens now);
///   C = B with A's state applied the way the joining player applies the host's (units, colony numbers, grid).
/// A vs B: what the save loses. A vs C (and their checksums): whether "the host keeps its new map, the joining player
/// loads the save and is corrected" would start both games equal (option 2). A is also kept per map (theme, length,
/// population, seed): a second run of the same map - here or on the other PC - is compared with it (option 3: both
/// games make the map themselves). The results go to map-test.txt in the recording folder and to the log.
/// </summary>
public sealed partial class Session
{
	private Dictionary<ulong, string> _gA;

	private byte[] _gStart, _gLevel, _gGrid;

	private Checksum.Snapshot _gSnapA;

	private string _gKey;

	private void GenTestBefore()
	{
		_gA = null;
		try
		{
			var sw = System.Diagnostics.Stopwatch.StartNew();
			SeedEntry map = CurrentMap();
			_gKey = map == null ? null : $"{map.ThemeName}-{map.Duration}-{map.Population}-{map.Seed}".Replace(' ', '_');
			_gSnapA = Checksum.Take(-1L);
			_gA = StateDump.Take();
			_gStart = StateSync.Capture();
			_gLevel = LevelBytes();
			_gGrid = GridSync.Capture();
			Log.Info($"Map test: the new map captured ({_gA.Count} entities, checksum {_gSnapA.Hash:X16}, {sw.ElapsedMilliseconds} ms); map {_gKey ?? "?"}");
		}
		catch (Exception e)
		{
			_gA = null;
			Log.Error("Map test: capturing the new map failed", e);
		}
	}

	private void GenTestAfter()
	{
		if (_gA == null)
		{
			return;
		}
		var a = _gA;
		_gA = null;
		try
		{
			var sb = new StringBuilder();
			sb.AppendLine($"TABMP {ModInfo.Version} map test ({ModInfo.Build.Name}), {DateTime.Now:yyyy-MM-dd HH:mm:ss}, map {_gKey ?? "?"}");
			sb.AppendLine("A = the new map before the start save; B = after loading the save; C = B corrected with A's state.");
			sb.AppendLine();
			Checksum.Snapshot snapB = Checksum.Take(-1L);
			var b = StateDump.Take();
			string ab = StateDump.Diff(a, b, 30);
			string s1 = StateSync.Apply(_gStart, complete: true, out int missing, out int extra);
			string s2 = ApplyLevel(_gLevel);
			string s3 = GridSync.CompareAndApply(_gGrid, apply: true);
			Checksum.Snapshot snapC = Checksum.Take(-1L);
			var c = StateDump.Take();
			string ac = StateDump.Diff(a, c, 30);
			string First(string d) => d.Split('\n').FirstOrDefault()?.Trim() ?? "";
			string Globals(Checksum.Snapshot x, Checksum.Snapshot y)
			{
				var names = Checksum.GlobalNames;
				var diffs = new List<string>();
				for (int i = 0; i < Math.Min(x.Globals.Length, y.Globals.Length); i++)
				{
					if (x.Globals[i] != y.Globals[i]) diffs.Add($"{(i < names.Length ? names[i] : "#" + i)} {x.Globals[i]}/{y.Globals[i]}");
				}
				return diffs.Count == 0 ? "all equal" : string.Join(", ", diffs.Take(20));
			}
			string verdictAC = snapC.Hash == _gSnapA.Hash ? "THE SAME" : "DIFFERENT";
			sb.AppendLine($"== A vs B (what the save loses): {First(ab)}; checksum A {_gSnapA.Hash:X16}, B {snapB.Hash:X16}");
			sb.AppendLine("   colony numbers A/B: " + Globals(_gSnapA, snapB));
			sb.Append(ab);
			sb.AppendLine();
			sb.AppendLine($"== Corrections applied to B: units: {s1}; level: {s2}; grid: {s3}");
			sb.AppendLine($"== A vs C (option 2 - the host keeps its new map): {First(ac)}; checksum A {_gSnapA.Hash:X16}, C {snapC.Hash:X16}: {verdictAC}");
			sb.AppendLine("   colony numbers A/C: " + Globals(_gSnapA, snapC));
			sb.Append(ac);
			string summary = $"Map test: save vs new map: {First(ab)}; after the corrections: {First(ac)} - checksum {verdictAC}";
			// option 3: the same map made again (an earlier run here, or the other PC's run copied over)
			if (_gKey != null)
			{
				string path = Path.Combine(RunsDir(), "map-test-" + string.Concat(_gKey.Select(ch => Path.GetInvalidFileNameChars().Contains(ch) ? '-' : ch)) + ".dump");
				sb.AppendLine();
				if (File.Exists(path))
				{
					var prev = StateDump.Unpack(File.ReadAllBytes(path));
					string pa = StateDump.Diff(prev, a, 30);
					sb.AppendLine($"== The same map made earlier ({File.GetLastWriteTime(path):yyyy-MM-dd HH:mm}) vs now (option 3 - both games make the map): {First(pa)}");
					sb.Append(pa);
					summary += $"; the same map made earlier vs now: {First(pa)}";
				}
				else
				{
					sb.AppendLine("== No earlier run of this map to compare with: start the same map (same seed) again for option 3.");
				}
				File.WriteAllBytes(path, StateDump.Pack(a));
			}
			if (_runDir != null)
			{
				File.WriteAllText(Path.Combine(_runDir, "map-test.txt"), sb.ToString());
			}
			Log.Info(summary);
			ShowNotice(summary.Replace("Map test: ", "MAP TEST: "), 12000);
		}
		catch (Exception e)
		{
			Log.Error("Map test failed", e);
		}
		finally
		{
			_gStart = _gLevel = _gGrid = null;
		}
	}
}
