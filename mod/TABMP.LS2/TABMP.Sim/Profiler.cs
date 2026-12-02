using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using DXVision;
using TABMP.Game;

namespace TABMP.Sim;

/// <summary>
/// --profile: times every part of every tick (physics, systems, local entities, shared entity updates per type, sprite
/// steps, paths, checksum, ...) and writes profile.txt at the end. Used to find what makes ticks slow on big maps.
/// </summary>
public static class Profiler
{
	private sealed class TStat
	{
		public long N;

		public long Total;

		public long Sprite;

		public long Own;

		public long OnUpd;

		public long Handlers;

		public long NHandlers;

		public int Shared;
	}

	public static bool On;

	/// <summary>The tick phases, as indexes into the per-phase time sums (see Driver.RunTickBody).</summary>
	public const int Physics = 0;

	public const int SysStart = 1;

	public const int LocalEnts = 2;

	public const int SharedEnts = 3;

	public const int Sort = 4;

	public const int SpritePull = 5;

	public const int OnUpdateEvt = 6;

	public const int SysFinish = 7;

	public const int PathsP = 8;

	public const int Interp = 9;

	public const int RenderCk = 10;

	public const int TraceP = 11;

	public const int ChecksumP = 12;

	public const int TickTotal = 13;

	public const int StepCommands = 14;

	public const int StepLevelStats = 15;

	public const int StepDeferred = 16;

	public const int StepBetween = 17;

	public const int N = 18;

	private static readonly string[] Names = new string[18]
	{
		"physics step", "systems OnStartUpdate", "local entities (scenery, effects)", "shared entities (units, buildings)", "sort shared by id", "sprite pull", "game EventOnUpdate", "systems OnFinishUpdate", "pathfinding (Paths.Process)", "interpolate positions",
		"render check", "draw trace / trace", "state checksum", "TICK TOTAL (logic task)", "render thread: commands", "render thread: colony stats (LevelStats)", "render thread: deferred work", "render thread: between-ticks events"
	};

	private static readonly long[] _phase = new long[18];

	public static long Ticks;

	public static long Physics_Steps;

	private static readonly Dictionary<Type, TStat> _types = new Dictionary<Type, TStat>();

	private static readonly Dictionary<string, long[]> _systems = new Dictionary<string, long[]>();

	private static readonly long[] _tickHist = new long[12];

	private static long _maxTick;

	public const int SampleEvery = 10;

	public static bool Sample;

	private static long _sampled;

	public static long T => Stopwatch.GetTimestamp();

	public static void BeginTick(long n)
	{
		Sample = On && n % 10 == 5;
		if (Sample)
		{
			_sampled++;
		}
	}

	/// <summary>Adds the time since <paramref name="since"/> (a Stopwatch timestamp) to a phase.</summary>
	public static void Add(int phase, long since)
	{
		if (!Sample || phase >= 14)
		{
			_phase[phase] += Stopwatch.GetTimestamp() - since;
		}
	}

	public static void TickDone(long since)
	{
		long num = Stopwatch.GetTimestamp() - since;
		if (!Sample)
		{
			_phase[13] += num;
			Ticks++;
			double num2 = (double)num * 1000.0 / (double)Stopwatch.Frequency;
			_tickHist[Math.Min(_tickHist.Length - 1, (int)(num2 / 5.0))]++;
			if (num > _maxTick)
			{
				_maxTick = num;
			}
		}
	}

	public static void System(string name, bool start, long since)
	{
		long num = Stopwatch.GetTimestamp() - since;
		if (!_systems.TryGetValue(name, out var value))
		{
			value = (_systems[name] = new long[2]);
		}
		value[(!start) ? 1u : 0u] += num;
	}

	/// <summary>Adds one entity update's times to its type's statistics.</summary>
	public static void Entity(DXEntity e, bool shared, long total, long sprite, long onUpd, long handlers, int nHandlers)
	{
		Type type = e.GetType();
		if (!_types.TryGetValue(type, out var value))
		{
			value = (_types[type] = new TStat());
		}
		value.N++;
		value.Total += total;
		value.Sprite += sprite;
		value.OnUpd += onUpd;
		value.Handlers += handlers;
		value.NHandlers += nHandlers;
		value.Own += total - sprite - onUpd - handlers;
		if (shared)
		{
			value.Shared = 1;
		}
	}

	public static void Reset()
	{
		Array.Clear(_phase, 0, _phase.Length);
		Array.Clear(_tickHist, 0, _tickHist.Length);
		_types.Clear();
		_systems.Clear();
		Ticks = 0L;
		_maxTick = 0L;
		Physics_Steps = 0L;
		_sampled = 0L;
		Sample = false;
	}

	private static double Ms(long t)
	{
		return (double)t * 1000.0 / (double)Stopwatch.Frequency;
	}

	/// <summary>The profile: time per phase, per system and per entity type (slowest first).</summary>
	public static string Report()
	{
		StringBuilder stringBuilder = new StringBuilder();
		long num = Math.Max(1L, Ticks);
		stringBuilder.AppendLine(string.Format("TABMP {0} profile: {1} ticks, {2} physics steps; times are ms per tick (averages over the run)", (TABMP.ModInfo.Version), Ticks, Physics_Steps));
		stringBuilder.AppendLine($"tick total {Ms(_phase[13]) / (double)num:0.00} ms avg, max {Ms(_maxTick):0.0} ms; ticks by length (5 ms buckets): " + string.Join(" ", from x in _tickHist.Select((long c, int i) => (c != 0L) ? string.Format("{0}-{1}:{2}", i * 5, (i == _tickHist.Length - 1) ? "+" : ((i + 1) * 5).ToString(), c) : null)
			where x != null
			select x));
		stringBuilder.AppendLine();
		stringBuilder.AppendLine("Phases:");
		for (int j = 0; j < 18; j++)
		{
			if (j != 13)
			{
				stringBuilder.AppendLine($"  {Ms(_phase[j]) / (double)num,8:0.000} ms  {Names[j]}");
			}
		}
		stringBuilder.AppendLine($"  (phase times from the {Ticks} ticks without entity detail; render-thread parts from all ticks)");
		if (PhysicsStep.AsyncSteps > 0)
		{
			stringBuilder.AppendLine($"  physics native step on its own thread (overlapping the frame, not in the tick): {Ms(PhysicsStep.AsyncStepTicks) / (double)PhysicsStep.AsyncSteps:0.00} ms per step over {PhysicsStep.AsyncSteps} steps; frames waited for it {Ms(PhysicsStep.AsyncWaitTicks):0} ms in all");
		}
		stringBuilder.AppendLine(string.Format("  fast paths {0}: {1} plain scenery updates reduced to LastH, {2} handler lists built", Engine.Fast ? "on" : "off", Engine.PlainSkipped, Engine.HandlerListsBuilt));
		stringBuilder.AppendLine("  " + (Scenery.On ? Scenery.StatsText().TrimStart(';', ' ') : "dormant scenery off") + $"; tiles that needed an id sort {Driver.TilesSorted}");
		num = Math.Max(1L, _sampled);
		long t = _types.Values.Sum((TStat s) => s.Total);
		stringBuilder.AppendLine();
		stringBuilder.AppendLine($"Entity detail from {_sampled} sample ticks (1 in {10}; the timing itself inflates these numbers somewhat):");
		long num2 = _types.Values.Sum((TStat s) => s.N);
		stringBuilder.AppendLine($"Entity updates: {(double)num2 / (double)num:0} per tick, {Ms(t) / (double)num:0.000} ms per tick. Split: TABMP per-entity work " + $"{Ms(_types.Values.Sum((TStat s) => s.Own)) / (double)num:0.000} ms + sprite progress {Ms(_types.Values.Sum((TStat s) => s.Sprite)) / (double)num:0.000} ms, " + $"game OnUpdate {Ms(_types.Values.Sum((TStat s) => s.OnUpd)) / (double)num:0.000} ms, game update handlers {Ms(_types.Values.Sum((TStat s) => s.Handlers)) / (double)num:0.000} ms");
		stringBuilder.AppendLine("By type (ms per tick, sorted by total; count = entities updated per tick; us = microseconds per entity update):");
		stringBuilder.AppendLine("     total   own   sprite  OnUpdate handlers   count     us  handlers/ent  type");
		foreach (KeyValuePair<Type, TStat> item in _types.OrderByDescending((KeyValuePair<Type, TStat> k) => k.Value.Total).Take(60))
		{
			TStat value = item.Value;
			string text = G.ReadableTypeName(item.Key) ?? item.Key.FullName;
			stringBuilder.AppendLine(string.Format("  {0,8:0.000} {1,8:0.000} {2,8:0.000} {3,8:0.000} {4,8:0.000} {5,7:0} {6,6:0.00} {7,8:0.0}      {8}{9}", Ms(value.Total) / (double)num, Ms(value.Own) / (double)num, Ms(value.Sprite) / (double)num, Ms(value.OnUpd) / (double)num, Ms(value.Handlers) / (double)num, (double)value.N / (double)num, Ms(value.Total) * 1000.0 / (double)Math.Max(1L, value.N), (double)value.NHandlers / (double)Math.Max(1L, value.N), (value.Shared == 1) ? "" : "[local] ", text));
		}
		stringBuilder.AppendLine();
		num = Math.Max(1L, Ticks + _sampled);
		stringBuilder.AppendLine("Systems (ms per tick: OnStartUpdate / OnFinishUpdate):");
		foreach (KeyValuePair<string, long[]> item2 in _systems.OrderByDescending((KeyValuePair<string, long[]> k) => k.Value[0] + k.Value[1]).Take(30))
		{
			stringBuilder.AppendLine($"  {Ms(item2.Value[0]) / (double)num,8:0.000} {Ms(item2.Value[1]) / (double)num,8:0.000}  {item2.Key}");
		}
		return stringBuilder.ToString();
	}

	public static void Write(string dir)
	{
		if (!On || dir == null)
		{
			return;
		}
		string text = Report();
		try
		{
			File.WriteAllText(Path.Combine(dir, "profile.txt"), text);
		}
		catch
		{
		}
		foreach (string item in text.Split('\n').Take(30))
		{
			Log.Info("profile: " + item.TrimEnd('\r'));
		}
	}
}
