using System;
using System.Collections.Generic;
using System.Drawing;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using DXVision;
using HarmonyLib;
using TABMP.Game;

namespace TABMP.Sim;

public static class OrderFree
{
	public sealed class Fresh
	{
		public object Life;

		public int Pending;

		public int Second;
	}

	public static bool On;

	[ThreadStatic]
	public static DXEntity Current;

	private static readonly Dictionary<DXEntity, Fresh> _fresh = new Dictionary<DXEntity, Fresh>();

	private static volatile int _freshCount;

	public static long Hidden;

	public static long Recorded;

	private static AccessTools.FieldRef<object, int> _pending;

	private static AccessTools.FieldRef<object, int> _second;

	private static int[,] _noiseSnap;

	private static volatile bool _noisePhase;

	public static long NoiseReads;

	private static MethodInfo _read1;

	private static MethodInfo _read2;

	private static int _noiseSites;

	private static int _tField;

	private static int _tCount;

	public static void Patch(Harmony h)
	{
		On = Config.Current.OrderFree;
		if (!On)
		{
			return;
		}
		_pending = AccessTools.FieldRefAccess<object, int>(G.F("ZX.Components.CLife::int_1"));
		_second = AccessTools.FieldRefAccess<object, int>(G.F("ZX.Components.CLife::int_3"));
		(string, int)[] array = new(string, int)[3]
		{
			("method_6", 1),
			("method_8", 1),
			("method_7", 3)
		};
		for (int i = 0; i < array.Length; i++)
		{
			(string, int) tuple = array[i];
			string item = tuple.Item1;
			_tField = tuple.Item2;
			_tCount = 0;
			h.Patch(G.M("ZX.Components.CLife::" + item), null, null, new HarmonyMethod(typeof(OrderFree), "AddTranspiler"));
			if (_tCount == 0)
			{
				throw new InvalidOperationException("CLife::" + item + ": no Interlocked.Add found");
			}
		}
		PatchNoise(h);
		Log.Info("ORDER-FREE updates (test): damage and healing from other entities reach a unit's own update on the next tick");
	}

	private static void PatchNoise(Harmony h)
	{
		G.T("ZX.ZXLevelState");
		_read1 = G.M("ZX.ZXLevelState::method_78");
		_read2 = G.M("ZX.ZXLevelState::method_79");
		string[] array = new string[4] { "ZX.Entities.ZXEntity::method_30", "ZX.Entities.ZXEntity::method_32", "ZX.Entities.ZXEntity::method_33", "ZX.Behaviours.ZXBehaviour+<>c::method_110" };
		foreach (string text in array)
		{
			int noiseSites = _noiseSites;
			try
			{
				h.Patch(G.M(text), null, null, new HarmonyMethod(typeof(OrderFree), "NoiseTranspiler"));
			}
			catch (Exception e)
			{
				Log.Error("Order-free noise: " + text + " not patched", e);
				continue;
			}
			if (_noiseSites == noiseSites)
			{
				Log.Warn("Order-free noise: no read found in " + text);
			}
		}
		Log.Info($"Order-free noise: {_noiseSites} reads of the noise layer answered from the copy taken before the tick's updates");
	}

	public static IEnumerable<CodeInstruction> NoiseTranspiler(IEnumerable<CodeInstruction> instructions)
	{
		foreach (CodeInstruction instruction in instructions)
		{
			if ((instruction.opcode == OpCodes.Callvirt || instruction.opcode == OpCodes.Call) && instruction.operand is MethodInfo methodInfo && (methodInfo == _read1 || methodInfo == _read2))
			{
				_noiseSites++;
				ParameterInfo[] parameters = methodInfo.GetParameters();
				instruction.opcode = OpCodes.Call;
				instruction.operand = typeof(OrderFree).GetMethod((parameters.Length == 1) ? "NoiseAtPoint" : "NoiseAt");
			}
			yield return instruction;
		}
	}

	public static int NoiseAtPoint(object levelState, Point cell)
	{
		return NoiseAt(levelState, cell.X, cell.Y);
	}

	public static int NoiseAt(object levelState, int x, int y)
	{
		try
		{
			int[,] obj = ((_noisePhase && Current != null) ? _noiseSnap : Checksum.Activity(levelState));
			if (_noisePhase)
			{
				NoiseReads++;
			}
			return obj[x >> 2, y >> 2];
		}
		catch
		{
			return 0;
		}
	}

	public static void BeginPhase()
	{
		int[,] array = Checksum.Activity(Hud.LevelState());
		if (array == null)
		{
			_noisePhase = false;
			return;
		}
		if (_noiseSnap == null || _noiseSnap.GetLength(0) != array.GetLength(0) || _noiseSnap.GetLength(1) != array.GetLength(1))
		{
			_noiseSnap = new int[array.GetLength(0), array.GetLength(1)];
		}
		Buffer.BlockCopy(array, 0, _noiseSnap, 0, array.Length * 4);
		_noisePhase = true;
	}

	public static IEnumerable<CodeInstruction> AddTranspiler(IEnumerable<CodeInstruction> instructions)
	{
		MethodInfo add = typeof(Interlocked).GetMethod("Add", new Type[2]
		{
			typeof(int).MakeByRefType(),
			typeof(int)
		});
		MethodInfo mine = typeof(OrderFree).GetMethod((_tField == 1) ? "AddPending" : "AddSecond");
		foreach (CodeInstruction ins in instructions)
		{
			if (ins.opcode == OpCodes.Call && ins.operand is MethodInfo methodInfo && methodInfo == add)
			{
				_tCount++;
				yield return new CodeInstruction(OpCodes.Ldarg_0);
				yield return new CodeInstruction(OpCodes.Call, mine)
				{
					labels = ins.labels,
					blocks = ins.blocks
				};
			}
			else
			{
				yield return ins;
			}
		}
	}

	public static int AddPending(ref int location, int value, object life)
	{
		Note(life, value, second: false);
		return Interlocked.Add(ref location, value);
	}

	public static int AddSecond(ref int location, int value, object life)
	{
		Note(life, value, second: true);
		return Interlocked.Add(ref location, value);
	}

	private static void Note(object life, int value, bool second)
	{
		DXEntity current = Current;
		if (current == null || value == 0)
		{
			return;
		}
		DXEntity dXEntity = (life as DXComponent)?.Entity;
		if (dXEntity == null || dXEntity == current)
		{
			return;
		}
		lock (_fresh)
		{
			if (!_fresh.TryGetValue(dXEntity, out var value2))
			{
				Dictionary<DXEntity, Fresh> fresh = _fresh;
				Fresh obj = new Fresh
				{
					Life = life
				};
				value2 = obj;
				fresh[dXEntity] = obj;
				_freshCount = _fresh.Count;
			}
			if (second)
			{
				value2.Second += value;
			}
			else
			{
				value2.Pending += value;
			}
			Recorded++;
		}
	}

	public static Fresh BeginEntity(DXEntity e)
	{
		Current = e;
		if (_freshCount == 0)
		{
			return null;
		}
		Fresh value;
		lock (_fresh)
		{
			if (!_fresh.TryGetValue(e, out value))
			{
				return null;
			}
		}
		if (value.Pending != 0)
		{
			Interlocked.Add(ref _pending(value.Life), -value.Pending);
		}
		if (value.Second != 0)
		{
			Interlocked.Add(ref _second(value.Life), -value.Second);
		}
		Hidden++;
		return new Fresh
		{
			Life = value.Life,
			Pending = value.Pending,
			Second = value.Second
		};
	}

	public static void EndEntity(Fresh f)
	{
		if (f != null)
		{
			if (f.Pending != 0)
			{
				Interlocked.Add(ref _pending(f.Life), f.Pending);
			}
			if (f.Second != 0)
			{
				Interlocked.Add(ref _second(f.Life), f.Second);
			}
		}
	}

	public static void EndPhase()
	{
		Current = null;
		_noisePhase = false;
		if (_freshCount == 0)
		{
			return;
		}
		lock (_fresh)
		{
			_fresh.Clear();
			_freshCount = 0;
		}
	}
}
