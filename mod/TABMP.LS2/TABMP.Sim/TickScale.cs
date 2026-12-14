using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using DXVision;
using HarmonyLib;
using TABMP.Game;

namespace TABMP.Sim;

/// <summary>
/// 0.25.15: the tick rate (<see cref="Driver.TickRate"/>, the host's game rule, 12 to 120 ticks a second) at the game's
/// own pace. The game was written for 30 ticks a second and assumes it in two ways:
/// <list type="bullet">
/// <item>fixed steps per tick: 33.3 ms (building, training and upgrade progress, resource generators, ballista and
/// shocking tower charge, the engine's animations, the drawn position between ticks), speed / 30 (movement without
/// physics, explosions), 1/30 s (projectiles), 33 ms (burning, the inn), 18 degrees (a unit's turn, 0.25.17);</item>
/// <item>work done every N ticks (DXGame.IsIAIterationModule and IsFrameIAModule, DXEntity / DXComponent
/// IsIAFrameModule: AI behaviours, health regeneration, zombie generators, nests, colonists, resource checks, path
/// checks...).</item>
/// </list>
/// While the lockstep runs at another rate, every such step in the game's code becomes the tick's share of it, the AI
/// iteration counter counts the game's 30-a-second steps of game time instead of ticks (<see cref="AfterTick"/>), and
/// an every-N check is true on the one tick that reaches its step (below 30: the tick that passes it; work the game
/// does every step then runs once a tick). At 30, and outside the lockstep, every replacement returns exactly what the
/// game's own code does.
/// <para>The steps are replaced in the game's code (a Harmony transpiler). 0.25.17: the checks are answered by the
/// engine's own check methods, woven to ask <see cref="Every"/> (TABMP.Weaving.Weaver.AddEvery), so every caller counts
/// in steps - before, the checks were replaced at their call sites too, and the game methods Harmony can't patch (an
/// exception filter in them: the map watcher's fog of war, life regeneration, the minimap's colours) ran at the tick
/// rate's pace; below 30 a check staggered by the entity's hash never ran for many units.</para>
/// </summary>
public static class TickScale
{
	/// <summary>The game's own tick: 30 a second (DXGame.IAInterval, IAIntervalF, 1 / 30 s).</summary>
	private const double GameMs = 33.333333333333336;

	private const float GameMsF = 33.333332f;

	private const float GameSecondsF = 1f / 30f;

	/// <summary>The whole-ms step a few game parts take per tick (burning, the inn).</summary>
	private const int GameMsInt = 33;

	/// <summary>Steps only some types take as per-tick steps (elsewhere these numbers mean something else).</summary>
	[Flags]
	private enum Kind
	{
		None = 0,
		/// <summary>speed / 30f: a distance per tick.</summary>
		PerThirty = 1,
		/// <summary>1f / 30f: a tick in seconds.</summary>
		Seconds = 2,
		/// <summary>a value +/- 33: whole ms per tick.</summary>
		WholeMs = 4
	}

	/// <summary>The lockstep's rate isn't 30 (set with it, before a session's lockstep begins).</summary>
	private static bool _rescaled;

	private static double _ms = GameMs;

	private static float _msF = GameMsF;

	private static float _rateF = 30f;

	private static float _secondsF = GameSecondsF;

	/// <summary>The AI iteration before the last tick's: an every-N check looks at the steps after it, up to the current one.</summary>
	private static long _prevIteration = -1L;

	/// <summary>The woven engine's switch for its every-N checks (DXSim.EveryOn; null: an engine without it).</summary>
	private static FieldInfo _engineEveryOn;

	private static readonly Dictionary<Type, Kind> _kinds = new Dictionary<Type, Kind>();

	private static MethodInfo _msM, _msFM, _rateFM, _secondsFM, _wholeMsM;

	/// <summary>Replaced sites (fixed steps) and the methods they're in, for the log.</summary>
	public static int StepSites, Methods;

	/// <summary>0.25.17: the turn a unit takes a tick (CMovable.method_25: 18 degrees, 540 a second at 30 ticks) is the
	/// tick's share of 540 a second (<see cref="TurnStep"/>); false: the patch failed and it turns 18 degrees a tick.</summary>
	private static bool _turnScaled;

	/// <summary>The game's turn rate, degrees a second of game time (CMovable.method_25 at this session's tick rate).</summary>
	public static float TurnDegreesPerSecond => (_turnScaled || Driver.TickRate == GameRate) ? 18f * GameRate : 18f * Driver.TickRate;

	private const int GameRate = 30;

	/// <summary>True while the game's per-tick steps are rescaled: the lockstep runs at a rate other than 30.</summary>
	public static bool On => _rescaled && SimContext.Active;

	/// <summary>The tick rate changed (<see cref="Driver.SetTickRate"/>, between sessions).</summary>
	internal static void SetRate(int rate, double tickMs)
	{
		_ms = tickMs;
		_msF = (float)tickMs;
		_rateF = rate;
		_secondsF = 1f / (float)rate;
		_rescaled = rate != Config.DefaultTickRate;
		Sync();
	}

	/// <summary>The engine's every-N checks follow <see cref="On"/> (the rate changed, the lockstep started or stopped).</summary>
	internal static void Sync()
	{
		_engineEveryOn?.SetValue(null, On);
	}

	// ---------------------------------------------------------------- the replacements (called from the game's code)

	/// <summary>In place of 33.333333333333336 (a tick in ms).</summary>
	public static double Ms()
	{
		return On ? _ms : GameMs;
	}

	/// <summary>In place of 33.333332f (a tick in ms).</summary>
	public static float MsF()
	{
		return On ? _msF : GameMsF;
	}

	/// <summary>In place of the 30f a speed is divided by (ticks a second).</summary>
	public static float RateF()
	{
		return On ? _rateF : 30f;
	}

	/// <summary>In place of 1f / 30f (a tick in seconds).</summary>
	public static float SecondsF()
	{
		return On ? _secondsF : GameSecondsF;
	}

	/// <summary>In place of 33 (a tick in whole ms): this tick's share, so a second's ticks add up to what 30 steps did.</summary>
	public static int WholeMs()
	{
		if (!On)
		{
			return GameMsInt;
		}
		long i = SimContext.Tick;
		long r = Driver.TickRate;
		return (int)(GameMsInt * 30L * (i + 1) / r - GameMsInt * 30L * i / r);
	}

	/// <summary>In place of the 18 degrees CMovable.method_25 turns a unit a tick: this tick's share of 540 a second.</summary>
	public static int TurnStep()
	{
		if (!On)
		{
			return 18;
		}
		long i = SimContext.Tick;
		long r = Driver.TickRate;
		return (int)(18L * GameRate * (i + 1) / r - 18L * GameRate * i / r);
	}

	/// <summary>
	/// The engine's every-N checks while <see cref="On"/> (DXSim.EveryFunc; the woven DXGame.IsIAIterationModule,
	/// IsFrameIAModule and DXEntity.IsIAFrameModule pass their step count n and their offset: 0, or the entity's hash).
	/// </summary>
	private static bool Every(long offset, int n)
	{
		return Reached(DXGame.Current.IAIterationInt, offset, n);
	}

	/// <summary>Whether a step s after the previous tick's iteration, up to <paramref name="iteration"/>, has s + offset a
	/// multiple of n. At 30 a second that is (iteration + offset) % n == 0; faster, it holds on the first tick of that
	/// step only; slower, on the tick that passes it.</summary>
	private static bool Reached(long iteration, long offset, int n)
	{
		return FloorDiv(iteration + offset, n) != FloorDiv(_prevIteration + offset, n);
	}

	private static long FloorDiv(long a, long n)
	{
		long q = a / n;
		return (a % n != 0 && (a < 0) != (n < 0)) ? q - 1 : q;
	}

	// ---------------------------------------------------------------- the AI iteration

	/// <summary>A session's tick 0 (the driver has just set the AI iteration to 0).</summary>
	public static void Begin()
	{
		_prevIteration = -1L;
	}

	/// <summary>The end of tick <paramref name="n"/>, in place of the engine's IAIteration++: the AI iteration becomes the
	/// next tick's step of game time (n + 1 at 30 a second, (n + 1) x 30 / rate at another rate).</summary>
	public static void AfterTick(DXGame g, long n)
	{
		_prevIteration = g.IAIteration;
		long next = _rescaled ? (n + 1) * 30L / Driver.TickRate : g.IAIteration + 1;
		g.IAIteration = next;
		g.IAIterationInt = (int)next;
	}

	// ---------------------------------------------------------------- patching

	/// <summary>
	/// Finds the game's per-tick steps (an IL walk of the game and the engine) and puts the replacements in their place:
	/// 33.3 ms anywhere (only the engine's video player is left out: its 33.3 ms is a video frame), and speed / 30, 1 / 30
	/// s and 33 ms only in the types that take them per tick. The every-N checks are the woven engine's (<see cref="Every"/>).
	/// </summary>
	public static void Patch(Harmony h)
	{
		StepSites = (Methods = 0);
		_msM = AccessTools.Method(typeof(TickScale), "Ms");
		_msFM = AccessTools.Method(typeof(TickScale), "MsF");
		_rateFM = AccessTools.Method(typeof(TickScale), "RateF");
		_secondsFM = AccessTools.Method(typeof(TickScale), "SecondsF");
		_wholeMsM = AccessTools.Method(typeof(TickScale), "WholeMs");
		// the engine's every-N checks ask Every while On (the woven engine; another engine's checks keep the tick's pace)
		Type sim = typeof(DXGame).Assembly.GetType("DXVision.DXSim");
		FieldInfo everyFunc = sim?.GetField("EveryFunc", BindingFlags.Public | BindingFlags.Static);
		_engineEveryOn = sim?.GetField("EveryOn", BindingFlags.Public | BindingFlags.Static);
		if (everyFunc != null && _engineEveryOn != null)
		{
			everyFunc.SetValue(null, new Func<long, int, bool>(Every));
			Sync();
		}
		else
		{
			_engineEveryOn = null;
			Log.Warn("Tick rate: this engine has no DXSim.Every - at a tick rate other than 30 the game's every-N-ticks work runs at the tick rate's pace");
		}
		_kinds.Clear();
		KindOf("ZX.Components.CMovable", Kind.PerThirty);
		KindOf("ZX.ZXExplosion", Kind.PerThirty);
		KindOf("ZX.Entities.Proyectile", Kind.Seconds);
		KindOf("ZX.Components.CInflamable", Kind.WholeMs);
		KindOf("ZX.Entities.TheInn", Kind.WholeMs);
		OpCodeTable();
		List<MethodBase> targets = new List<MethodBase>();
		int generic = 0;
		Assembly engine = typeof(DXGame).Assembly;
		foreach (Assembly a in new[] { G.Asm, engine })
		{
			foreach (Type t in SafeTypes(a))
			{
				if (a == engine && t.Name == "DXVideoZipObject")
				{
					continue;
				}
				Kind kind = KindFor(t);
				foreach (MethodInfo m in t.GetMethods(BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
				{
					if (m.IsAbstract || !Uses(m, kind))
					{
						continue;
					}
					if (m.ContainsGenericParameters)
					{
						generic++;
						continue;
					}
					targets.Add(m);
				}
			}
		}
		List<string> failed = new List<string>();
		foreach (MethodBase m in targets)
		{
			int steps = StepSites;
			try
			{
				h.Patch(m, null, null, new HarmonyMethod(typeof(TickScale), "Transpiler"));
				Methods++;
			}
			catch (Exception ex)
			{
				StepSites = steps;
				failed.Add((G.ReadableTypeName(m.DeclaringType) ?? m.DeclaringType?.Name) + "." + m.Name + ": " + ex.Message);
			}
		}
		// the 18 degrees a unit turns a tick
		_turnScaled = false;
		try
		{
			h.Patch(G.M("ZX.Components.CMovable::method_25"), null, null, new HarmonyMethod(typeof(TickScale), "Turn_Transpiler"));
			_turnScaled = _turnSites == 3;
			if (!_turnScaled)
			{
				Log.Warn($"Tick rate: the unit turn has {_turnSites} steps of 18 degrees, not 3 - left as it is");
			}
		}
		catch (Exception ex)
		{
			Log.Warn("Tick rate: can't patch the unit turn (at a tick rate other than 30 units turn at that rate's pace): " + ex.Message);
		}
		Log.Info($"Tick rate: the game's per-tick steps replaced at {StepSites} sites in {Methods} methods" + (generic > 0 ? $" ({generic} generic methods left as they are)" : "")
			+ (_turnScaled ? ", the unit turn too" : "") + (_engineEveryOn != null ? "; its every-N-ticks checks are the engine's, counted in the game's steps" : ""));
		foreach (string f in failed)
		{
			Log.Warn("Tick rate: can't patch " + f + " (at a tick rate other than 30 it runs at that rate's pace)");
		}
	}

	private static void KindOf(string typeName, Kind kind)
	{
		try
		{
			_kinds[G.T(typeName)] = kind;
		}
		catch (Exception ex)
		{
			Log.Warn("Tick rate: " + typeName + ": " + ex.Message);
		}
	}

	/// <summary>The steps a type takes per tick besides 33.3 ms (its nested types, such as lambdas, with it).</summary>
	private static Kind KindFor(Type t)
	{
		for (; t != null; t = t.DeclaringType)
		{
			if (_kinds.TryGetValue(t, out Kind k))
			{
				return k;
			}
		}
		return Kind.None;
	}

	private static IEnumerable<Type> SafeTypes(Assembly a)
	{
		try
		{
			return a.GetTypes();
		}
		catch (ReflectionTypeLoadException ex)
		{
			return ex.Types.Where((Type x) => x != null);
		}
	}

	private static readonly OpCode[] _one = new OpCode[256];

	private static readonly OpCode[] _two = new OpCode[256];

	private static void OpCodeTable()
	{
		foreach (FieldInfo f in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
		{
			if (f.GetValue(null) is OpCode op)
			{
				ushort v = (ushort)op.Value;
				if (op.Size == 1)
				{
					_one[v] = op;
				}
				else
				{
					_two[v & 0xFF] = op;
				}
			}
		}
	}

	/// <summary>Whether a method's IL has a step: a walk of its instructions.</summary>
	private static bool Uses(MethodInfo m, Kind kind)
	{
		byte[] il;
		try
		{
			il = m.GetMethodBody()?.GetILAsByteArray();
		}
		catch
		{
			return false;
		}
		if (il == null)
		{
			return false;
		}
		int pos = 0;
		while (pos < il.Length)
		{
			OpCode op = il[pos] == 0xFE && pos + 1 < il.Length ? _two[il[++pos]] : _one[il[pos]];
			pos++;
			if (op.Size == 0)
			{
				return false;
			}
			switch (op.OperandType)
			{
				case OperandType.InlineNone:
					break;
				case OperandType.ShortInlineBrTarget:
				case OperandType.ShortInlineVar:
					pos++;
					break;
				case OperandType.ShortInlineI:
					if ((kind & Kind.WholeMs) != 0 && op == OpCodes.Ldc_I4_S && pos < il.Length && (sbyte)il[pos] == GameMsInt)
					{
						return true;
					}
					pos++;
					break;
				case OperandType.InlineVar:
					pos += 2;
					break;
				case OperandType.InlineR:
					if (pos + 8 <= il.Length && BitConverter.ToDouble(il, pos) == GameMs)
					{
						return true;
					}
					pos += 8;
					break;
				case OperandType.InlineI8:
					pos += 8;
					break;
				case OperandType.ShortInlineR:
					if (pos + 4 <= il.Length)
					{
						float f = BitConverter.ToSingle(il, pos);
						if (f == GameMsF || ((kind & Kind.PerThirty) != 0 && f == 30f) || ((kind & Kind.Seconds) != 0 && f == GameSecondsF))
						{
							return true;
						}
					}
					pos += 4;
					break;
				case OperandType.InlineSwitch:
					if (pos + 4 > il.Length)
					{
						return false;
					}
					pos += 4 + 4 * BitConverter.ToInt32(il, pos);
					break;
				case OperandType.InlineI:
					if ((kind & Kind.WholeMs) != 0 && op == OpCodes.Ldc_I4 && pos + 4 <= il.Length && BitConverter.ToInt32(il, pos) == GameMsInt)
					{
						return true;
					}
					pos += 4;
					break;
				default:
					pos += 4;
					break;
			}
		}
		return false;
	}

	private static int _turnSites;

	/// <summary>CMovable.method_25 (a unit turns towards its target angle, 18 degrees a tick): <see cref="TurnStep"/> in
	/// place of each 18 (the step, and the "within a step: there" test). Left as it is unless all three are there.</summary>
	private static IEnumerable<CodeInstruction> Turn_Transpiler(IEnumerable<CodeInstruction> instructions)
	{
		List<CodeInstruction> list = instructions.ToList();
		List<CodeInstruction> sites = list.Where((CodeInstruction ci) => (ci.opcode == OpCodes.Ldc_I4_S || ci.opcode == OpCodes.Ldc_I4) && Convert.ToInt32(ci.operand) == 18).ToList();
		_turnSites = sites.Count;
		if (sites.Count == 3)
		{
			MethodInfo step = AccessTools.Method(typeof(TickScale), "TurnStep");
			foreach (CodeInstruction ci in sites)
			{
				ci.opcode = OpCodes.Call;
				ci.operand = step;
			}
		}
		return list;
	}

	private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase original)
	{
		Kind kind = KindFor(original.DeclaringType);
		List<CodeInstruction> list = instructions.ToList();
		for (int i = 0; i < list.Count; i++)
		{
			CodeInstruction ins = list[i];
			OpCode next = i + 1 < list.Count ? list[i + 1].opcode : OpCodes.Nop;
			MethodInfo repl = null;
			if (ins.opcode == OpCodes.Ldc_R8 && ins.operand is double d && d == GameMs)
			{
				repl = _msM;
			}
			else if (ins.opcode == OpCodes.Ldc_R4 && ins.operand is float f)
			{
				if (f == GameMsF)
				{
					repl = _msFM;
				}
				else if ((kind & Kind.PerThirty) != 0 && f == 30f && next == OpCodes.Div)
				{
					repl = _rateFM;
				}
				else if ((kind & Kind.Seconds) != 0 && f == GameSecondsF)
				{
					repl = _secondsFM;
				}
			}
			else if ((kind & Kind.WholeMs) != 0 && (ins.opcode == OpCodes.Ldc_I4_S || ins.opcode == OpCodes.Ldc_I4) && Convert.ToInt32(ins.operand) == GameMsInt && (next == OpCodes.Add || next == OpCodes.Sub))
			{
				repl = _wholeMsM;
			}
			if (repl != null)
			{
				ins.opcode = OpCodes.Call;
				ins.operand = repl;
				StepSites++;
			}
		}
		return list;
	}
}
