using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Reflection.Emit;
using DXVision;
using HarmonyLib;
using TABMP.Game;
using TABMP.MP;

namespace TABMP.Sim;

/// <summary>
/// Game logic reads a unit's animation progress (CSprite.float_0) to time things like an attack's hit. The game sets
/// it when drawing, so its value depends on the frame rate. Every read of that field outside CSprite is replaced by
/// <see cref="Progress"/>, which computes it from game time while the lockstep runs; when that covers every read, the
/// tick no longer sets the field at all (<see cref="SkipTickWrite"/>).
/// </summary>
public static class SpriteAnim
{
	private static FieldInfo _progress;

	private static FieldInfo _anim;

	private static MethodInfo _eval;

	private static MethodInfo _start;

	/// <summary>How many reads were replaced, and where (for the log).</summary>
	public static int Sites;

	/// <summary>Every reference to the field the transpilers saw, patched or not (a read through ldflda counts too).</summary>
	public static int FoundSites;

	private static int Refs;

	/// <summary>True when every game read of the field computes it on demand, so the tick needn't set it.</summary>
	public static bool CoversAllReads;

	public static string SiteNames = "";

	/// <summary>Reads so far (for the report). Counted per thread: one counter written by every worker made their cores
	/// pass its cache line back and forth on each read (before 0.25.14).</summary>
	public static long Reads
	{
		get
		{
			long n = 0L;
			lock (_readCounters)
			{
				foreach (long[] c in _readCounters)
				{
					n += c[0];
				}
			}
			return n;
		}
	}

	[ThreadStatic]
	private static long[] _reads;

	private static readonly List<long[]> _readCounters = new List<long[]>();

	private static readonly object _init = new object();

	private static volatile Func<object, int, float> _fastProgress;

	private static bool _fastBroken;

	/// <summary>The field no longer has to be set each tick: the lockstep runs and every read computes the value.</summary>
	public static bool SkipTickWrite => CoversAllReads && Session.LockstepRunning;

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

	/// <summary>
	/// Finds every game method that references CSprite.float_0 (IL scan for its token) and replaces its ldfld reads;
	/// any reference it can't replace keeps <see cref="CoversAllReads"/> false.
	/// </summary>
	public static void Patch(Harmony h)
	{
		_progress = G.F("ZX.Components.CSprite::float_0");
		_anim = G.F("ZX.Components.CSprite::spriteAnimation_0");
		_eval = G.M("ZX.Components.SpriteAnimation::method_0");
		_start = G.M("ZX.Components.CSprite::get_TimeAnimationStart");
		Sites = 0;
		FoundSites = 0;
		Refs = 0;
		List<MethodBase> list = new List<MethodBase>();
		int metadataToken = _progress.MetadataToken;
		Module module = _progress.Module;
		Type declaringType = _progress.DeclaringType;
		bool unknown = false;
		foreach (Type item in SafeTypes(G.Asm))
		{
			if (item == declaringType)
			{
				continue;
			}
			foreach (MethodBase method in item.GetMethods(BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic).Cast<MethodBase>().Concat(item.GetConstructors(BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)))
			{
				if (method.Module != module || method.IsAbstract)
				{
					continue;
				}
				byte[] array;
				try
				{
					array = method.GetMethodBody()?.GetILAsByteArray();
				}
				catch
				{
					// Can't see this body: assume it may read the field.
					unknown = true;
					continue;
				}
				if (array == null)
				{
					continue;
				}
				// Any reference to the field (ldfld, ldflda, ldtoken, ...), so a read we can't replace keeps the tick write.
				bool referenced = false;
				byte first = (byte)metadataToken;
				for (int i = Array.IndexOf(array, first); i >= 0 && i + 3 < array.Length; i = Array.IndexOf(array, first, i + 1))
				{
					if (BitConverter.ToInt32(array, i) == metadataToken)
					{
						referenced = true;
						break;
					}
				}
				if (!referenced)
				{
					continue;
				}
				if (method.ContainsGenericParameters)
				{
					unknown = true;
					continue;
				}
				list.Add(method);
			}
		}
		List<string> list2 = new List<string>();
		foreach (MethodBase item3 in list)
		{
			int sites = Sites;
			try
			{
				h.Patch(item3, null, null, new HarmonyMethod(typeof(SpriteAnim), "Transpiler"));
			}
			catch (Exception ex)
			{
				// The transpiler may have counted its reads before the patch failed: they stay unpatched, so don't count
				// them as replaced (CoversAllReads must stay false).
				Sites = sites;
				Log.Warn("Sprite animation progress: can't patch " + item3.DeclaringType?.Name + "." + item3.Name + ": " + ex.Message);
				continue;
			}
			if (Sites > sites)
			{
				list2.Add((G.ReadableTypeName(item3.DeclaringType) ?? item3.DeclaringType?.Name) + "." + G.ReadableMethodName(item3) + ((Sites - sites > 1) ? $" x{Sites - sites}" : ""));
			}
		}
		SiteNames = string.Join(", ", list2);
		FoundSites = Refs;
		CoversAllReads = !unknown && Sites == FoundSites;
		Log.Info($"Sprite animation progress: read sites replaced: {Sites} of {FoundSites} ({SiteNames})" + (CoversAllReads ? "" : "; the tick keeps setting the field"));
	}

	/// <summary>The same computation with compiled accessors (no reflection per read).</summary>
	private static void BuildFastProgress()
	{
		ParameterExpression s = Expression.Parameter(typeof(object), "s");
		ParameterExpression t = Expression.Parameter(typeof(int), "t");
		Type spriteType = _progress.DeclaringType;
		ParameterExpression sp = Expression.Variable(spriteType, "sp");
		ParameterExpression anim = Expression.Variable(_anim.FieldType, "anim");
		UnaryExpression start = Expression.Convert(Expression.Call(sp, _start), typeof(int));
		UnaryExpression arg = Expression.Convert(Expression.Subtract(t, start), _eval.GetParameters()[0].ParameterType);
		MethodCallExpression call = Expression.Call(anim, _eval, arg);
		BlockExpression body = Expression.Block(new ParameterExpression[2] { sp, anim }, Expression.Assign(sp, Expression.Convert(s, spriteType)), Expression.Assign(anim, Expression.Field(sp, _anim)), Expression.Convert(call, typeof(float)));
		_fastProgress = Expression.Lambda<Func<object, int, float>>(body, s, t).Compile();
		Log.Info("Sprite progress: compiled accessor");
	}

	private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
	{
		MethodInfo repl = AccessTools.Method(typeof(SpriteAnim), "Progress");
		foreach (CodeInstruction instruction in instructions)
		{
			if (object.Equals(instruction.operand, _progress))
			{
				Refs++;
				if (instruction.opcode == OpCodes.Ldfld)
				{
					instruction.opcode = OpCodes.Call;
					instruction.operand = repl;
					Sites++;
				}
			}
			yield return instruction;
		}
	}

	/// <summary>The animation progress at the current game time: SpriteAnimation.method_0(GameTimeInt - TimeAnimationStart).</summary>
	public static float Progress(object sprite)
	{
		if (sprite == null)
		{
			return 0f;
		}
		if (!Session.LockstepRunning)
		{
			return (float)_progress.GetValue(sprite);
		}
		long[] reads = _reads;
		if (reads == null)
		{
			reads = (_reads = new long[1]);
			lock (_readCounters)
			{
				_readCounters.Add(reads);
			}
		}
		reads[0]++;
		Func<object, int, float> fast = _fastProgress;
		if (fast == null && Engine.Fast && !_fastBroken)
		{
			lock (_init)
			{
				fast = _fastProgress;
				if (fast == null && !_fastBroken)
				{
					try
					{
						BuildFastProgress();
						fast = _fastProgress;
					}
					catch (Exception e)
					{
						_fastBroken = true;
						Log.Warn("Sprite progress: compiled accessor failed, using reflection: " + e.Message);
					}
				}
			}
		}
		if (fast != null && Engine.Fast)
		{
			return fast(sprite, DXGame.Current.GameTimeInt);
		}
		object value = _anim.GetValue(sprite);
		if (value == null)
		{
			return 0f;
		}
		int num = DXGame.Current.GameTimeInt - (int)_start.Invoke(sprite, null);
		return (float)_eval.Invoke(value, new object[1] { num });
	}
}
