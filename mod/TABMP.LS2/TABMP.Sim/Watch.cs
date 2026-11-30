using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using HarmonyLib;
using TABMP.Game;

namespace TABMP.Sim;

/// <summary>
/// --watch: patches every game method that writes a simulation field (a list of method tokens for the GOG build) and
/// counts, per method, how often it ran outside a tick and from where. A method that writes game state from
/// outside a tick is a desync source. Written to watch.txt.
/// </summary>
public static class Watch
{
	private sealed class Info
	{
		public string Name;

		public string Kind;

		public string Fields;

		public long Count;

		public long First = -1L;

		public long Last = -1L;

		public long Sampled;

		public readonly Dictionary<string, long> Sites = new Dictionary<string, long>();
	}

	private static readonly Dictionary<int, Info> _byToken = new Dictionary<int, Info>();

	private static Module _module;

	public static int Patched;

	public static int Failed;

	public static int Missing;

	private static int _mainThread;

	public static long TotalCalls
	{
		get
		{
			lock (_byToken)
			{
				return _byToken.Values.Sum((Info i) => i.Count);
			}
		}
	}

	public static int MethodsHit
	{
		get
		{
			lock (_byToken)
			{
				return _byToken.Values.Count((Info i) => i.Count > 0);
			}
		}
	}

	/// <summary>Patches the watched methods (GOG build only: the list is in GOG metadata tokens).</summary>
	public static void Patch(Harmony h)
	{
		_module = G.Asm.ManifestModule;
		_mainThread = Thread.CurrentThread.ManagedThreadId;
		string[] array;
		using (Stream stream = typeof(Watch).Assembly.GetManifestResourceStream("TABMP.watch.tsv"))
		{
			using StreamReader streamReader = new StreamReader(stream);
			array = streamReader.ReadToEnd().Split(new char[1] { '\n' }, StringSplitOptions.RemoveEmptyEntries);
		}
		HarmonyMethod prefix = new HarmonyMethod(typeof(Watch), "Prefix");
		List<string> list = new List<string>();
		string[] array2 = array;
		for (int i = 0; i < array2.Length; i++)
		{
			string[] array3 = array2[i].TrimEnd('\r').Split('\t');
			if (array3.Length < 4)
			{
				continue;
			}
			int metadataToken = int.Parse(array3[0], NumberStyles.HexNumber);
			MethodBase methodBase;
			try
			{
				methodBase = _module.ResolveMethod(metadataToken);
			}
			catch
			{
				Missing++;
				continue;
			}
			if (methodBase == null || methodBase.IsAbstract || methodBase.ContainsGenericParameters || methodBase.GetMethodBody() == null)
			{
				Missing++;
				continue;
			}
			Info value = new Info
			{
				Name = array3[1],
				Kind = array3[2],
				Fields = array3[3]
			};
			lock (_byToken)
			{
				_byToken[methodBase.MetadataToken] = value;
			}
			try
			{
				h.Patch(methodBase, prefix);
				Patched++;
			}
			catch (Exception ex)
			{
				Failed++;
				if (list.Count < 10)
				{
					list.Add(array3[1] + ": " + ex.Message);
				}
			}
		}
		Log.Info($"Watch: {Patched} game methods watched for calls from outside the simulation ({Failed} couldn't be patched, {Missing} not found)" + ((list.Count > 0) ? (": " + string.Join(" | ", list)) : ""));
	}

	public static void Reset()
	{
		foreach (Info value in _byToken.Values)
		{
			lock (value)
			{
				value.Count = 0L;
				value.First = (value.Last = -1L);
				value.Sampled = 0L;
				value.Sites.Clear();
			}
		}
	}

	private static void Prefix(MethodBase __originalMethod)
	{
		if (!SimContext.Active || SimContext.InSim || SimContext.InVisual || !_byToken.TryGetValue(__originalMethod.MetadataToken, out var value))
		{
			return;
		}
		long num = Interlocked.Increment(ref value.Count);
		long tick = SimContext.Tick;
		if (num == 1)
		{
			value.First = tick;
		}
		value.Last = tick;
		if (num > 40 && num % 500 != 0L)
		{
			return;
		}
		string text = Trace.SiteOf(9);
		string key = ((Thread.CurrentThread.ManagedThreadId == _mainThread) ? "render thread" : ("thread " + Thread.CurrentThread.ManagedThreadId)) + ": " + text;
		lock (value)
		{
			value.Sampled++;
			value.Sites.TryGetValue(key, out var value2);
			if (value.Sites.Count < 30 || value2 > 0)
			{
				value.Sites[key] = value2 + 1;
			}
		}
	}

	/// <summary>The most frequent outside-the-tick writers.</summary>
	public static IEnumerable<string> Top(int n)
	{
		List<Info> source;
		lock (_byToken)
		{
			source = (from i in _byToken.Values
				where i.Count > 0
				orderby i.Count descending
				select i).Take(n).ToList();
		}
		return source.Select((Info i) => $"{i.Name} [{i.Kind}] x{i.Count} (ticks {i.First}..{i.Last})");
	}

	public static void Write(string dir)
	{
		if (dir == null)
		{
			return;
		}
		StringBuilder stringBuilder = new StringBuilder();
		List<Info> list;
		lock (_byToken)
		{
			list = (from i in _byToken.Values
				where i.Count > 0
				orderby i.Count descending
				select i).ToList();
		}
		stringBuilder.AppendLine(string.Format("TABMP {0} runtime watch: {1} game methods watched; {2} called from outside the simulation, {3} calls.", (TABMP.ModInfo.Version), Patched, list.Count, list.Sum((Info i) => i.Count)));
		stringBuilder.AppendLine("A call listed here ran while the lockstep session was live but outside any tick, command or visual scope. If it");
		stringBuilder.AppendLine("changes a field the simulation reads (listed), the recording has a change no replay or remote machine makes.");
		stringBuilder.AppendLine("[render] = only interface/render code can reach it per the static scan; [shared] = the tick calls it too.");
		stringBuilder.AppendLine();
		foreach (Info item in list)
		{
			stringBuilder.AppendLine($"{item.Name} [{item.Kind}]: {item.Count} calls, ticks {item.First}..{item.Last}");
			stringBuilder.AppendLine("  writes: " + item.Fields);
			foreach (KeyValuePair<string, long> item2 in item.Sites.OrderByDescending((KeyValuePair<string, long> k) => k.Value).Take(8))
			{
				stringBuilder.AppendLine($"  {item2.Value,6}x  {item2.Key}");
			}
			stringBuilder.AppendLine();
		}
		try
		{
			File.WriteAllText(Path.Combine(dir, "watch.txt"), stringBuilder.ToString());
		}
		catch (Exception ex)
		{
			Log.Warn("watch.txt: " + ex.Message);
		}
	}
}
