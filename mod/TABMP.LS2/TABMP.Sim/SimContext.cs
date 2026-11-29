using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using DXVision;
using TABMP.Game;

namespace TABMP.Sim;

public static class SimContext
{
	[StructLayout(LayoutKind.Sequential, Size = 1)]
	public struct Scope : IDisposable
	{
		public void Dispose()
		{
			_depth--;
		}
	}

	private sealed class NativeState
	{
		public ulong Seed;

		public ulong Ctx;

		public ulong N;
	}

	[ThreadStatic]
	private static int _depth;

	[ThreadStatic]
	private static DXRandom _rng;

	[ThreadStatic]
	private static ulong _rngState;

	public static ulong SessionSeed;

	public static long Tick;

	public static long NextId = 1L;

	private static long _localId = 1L;

	public static bool Active;

	[ThreadStatic]
	private static int _visual;

	private static readonly FieldInfo _globalField = typeof(DXRandom).GetField("_Global", BindingFlags.Static | BindingFlags.NonPublic);

	private static FieldInfo _behaviourRandomField;

	private static bool _behaviourRandomBroken;

	private static int _behaviourInstalls;

	[ThreadStatic]
	private static bool _installed;

	public static bool FastReseed = true;

	private static DXRandom[] _shared = new DXRandom[0];

	[ThreadStatic]
	private static ulong _ctxKey;

	private static readonly ConditionalWeakTable<DXRandom, NativeState> _native = new ConditionalWeakTable<DXRandom, NativeState>();

	public const uint SimHi = 2147483646u;

	public const uint HostLocalHi = 2147483645u;

	public const uint ClientLocalHi = 2147483644u;

	public const uint LoadHi = 2147483643u;

	public static uint LocalHi = 2147483645u;

	private static readonly object _idLock = new object();

	private static bool _haveLow;

	private static int _pendingLow;

	private static long _loadId;

	public static long IdTraceUntil = -1L;

	private static int IdTraceLogged;

	public static long EffectIdsRebanded;

	public static long EffectIdsNotRolledBack;

	public static volatile bool DeterministicLoad;

	[ThreadStatic]
	private static int _deserializing;

	private static long _localAtReady = long.MaxValue;

	public static bool InSim => _depth > 0;

	public static bool InVisual => _visual > 0;

	public static long LoadIdsAllocated
	{
		get
		{
			lock (_idLock)
			{
				return _loadId;
			}
		}
	}

	public static void EnterVisual()
	{
		_visual++;
	}

	public static void ExitVisual()
	{
		if (_visual > 0)
		{
			_visual--;
		}
	}

	public static Scope Enter()
	{
		_depth++;
		EnsureRng();
		return default(Scope);
	}

	private static void EnsureRng()
	{
		if (_rng == null)
		{
			_rng = new DXRandom(12345);
		}
		if (_globalField.GetValue(null) != _rng)
		{
			_globalField.SetValue(null, _rng);
		}
		if (_behaviourRandomBroken)
		{
			_installed = true;
			return;
		}
		try
		{
			if (_behaviourRandomField == null)
			{
				Type type = G.T("ZX.Behaviours.BData");
				_behaviourRandomField = typeof(DXBehaviour<>).MakeGenericType(type).GetField("_GlobalRandom", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
			}
			object value = _behaviourRandomField.GetValue(null);
			if (value != Patches.BehaviourRandom)
			{
				_behaviourRandomField.SetValue(null, Patches.BehaviourRandom);
				int num = Interlocked.Increment(ref _behaviourInstalls);
				if (num <= 8 || num % 100 == 0)
				{
					Log.Info(string.Format("Shared behaviour random installed on thread {0} (replaced {1}; {2} threads so far)", Thread.CurrentThread.ManagedThreadId, (value == null) ? "nothing" : "this thread's own generator", num));
				}
			}
		}
		catch (Exception e)
		{
			_behaviourRandomBroken = true;
			Log.Error("Installing the shared behaviour random failed", e);
		}
		_installed = true;
	}

	public static void Reseed(ulong a, ulong b = 0uL)
	{
		if (!FastReseed || !_installed)
		{
			EnsureRng();
		}
		Trace.Context(a, b);
		_ctxKey = Mix((a * 15485907386658061715uL) ^ (b * 11562461410679940143uL) ^ (ulong)(Tick * -1800455987208640293L) ^ 0x8EBC6AF09C88C6E3uL);
		_rngState = Mix(SessionSeed ^ (ulong)(Tick * -7046029254386353131L) ^ (a * 13787848793156543929uL) ^ (b * 10723151780598845931uL));
	}

	private static ulong Mix(ulong z)
	{
		z = (z ^ (z >> 30)) * 13787848793156543929uL;
		z = (z ^ (z >> 27)) * 10723151780598845931uL;
		return z ^ (z >> 31);
	}

	public static void SetShared(IEnumerable<DXRandom> rs)
	{
		List<DXRandom> list = new List<DXRandom>();
		foreach (DXRandom r in rs)
		{
			if (r != null && !list.Contains(r))
			{
				list.Add(r);
			}
		}
		_shared = list.ToArray();
	}

	private static bool IsShared(DXRandom inst)
	{
		DXRandom[] shared = _shared;
		for (int i = 0; i < shared.Length; i++)
		{
			if (shared[i] == inst)
			{
				return true;
			}
		}
		return false;
	}

	public static bool TryNext(DXRandom inst, out uint value)
	{
		if (_depth <= 0 || _visual > 0)
		{
			value = 0u;
			return false;
		}
		if (inst != _rng && !IsShared(inst) && _native.TryGetValue(inst, out var value2))
		{
			if (value2.Ctx != _ctxKey)
			{
				value2.Ctx = _ctxKey;
				value2.N = 0uL;
			}
			value = (uint)(Mix(value2.Seed ^ _ctxKey ^ (++value2.N * 11400714819323198485uL)) >> 32);
			if (Trace.Enabled)
			{
				Trace.NativeDraw();
			}
			return true;
		}
		_rngState += 11400714819323198485uL;
		value = (uint)(Mix(_rngState) >> 32);
		if (Trace.Enabled)
		{
			Trace.Draw(value);
		}
		return true;
	}

	public static void MarkNative(DXRandom r, int seed)
	{
		if (_depth > 0 && r != null && r != _rng)
		{
			NativeState value = _native.GetValue(r, (DXRandom _) => new NativeState());
			value.Seed = Mix((ulong)((uint)seed * -7046029254386353131L + 7146057691288625177L));
			value.Ctx = ulong.MaxValue;
		}
	}

	public static int NextSeed()
	{
		_rngState += 11400714819323198485uL;
		return (int)(Mix(_rngState) >> 33);
	}

	public static void SetRole(bool client)
	{
		LocalHi = (client ? 2147483644u : 2147483645u);
	}

	public static void ResetIdTrace()
	{
		IdTraceLogged = 0;
	}

	public static int NextGuidPart()
	{
		lock (_idLock)
		{
			if (_haveLow)
			{
				_haveLow = false;
				return _pendingLow;
			}
			uint result;
			long n;
			if (_depth > 0 && _visual == 0)
			{
				result = 2147483646u;
				if (!TilePhase.TryNextSimId(out n))
				{
					n = ++NextId;
				}
				if (IdTraceLogged < 3000)
				{
					Config current = Config.Current;
					if (current == null || current.Diagnostics)
					{
						IdTraceLogged++;
						Log.Info(string.Format("Sim id {0} (tick {1}{2}): {3}", n, Tick, Driver.InTick ? "" : ", between ticks", Trace.SiteOf(10)));
					}
				}
			}
			else if (_deserializing > 0)
			{
				result = 2147483643u;
				n = ++_loadId;
			}
			else
			{
				result = LocalHi;
				n = ++_localId;
			}
			_pendingLow = (int)(n & 0x7FFFFFFF);
			_haveLow = true;
			return (int)result;
		}
	}

	public static bool TryRebandEffectId(ulong id, out ulong local, out bool rolledBack)
	{
		local = 0uL;
		rolledBack = false;
		if ((int)(id >> 32) != 2147483646)
		{
			return false;
		}
		lock (_idLock)
		{
			if (_haveLow)
			{
				return false;
			}
			long num = (long)(id & 0xFFFFFFFFu);
			rolledBack = TilePhase.TryGiveBack(num, out var handled);
			if (!handled && num == NextId)
			{
				NextId--;
				rolledBack = true;
			}
			local = ((ulong)LocalHi << 32) | (ulong)(++_localId & 0x7FFFFFFF);
			return true;
		}
	}

	public static void BeginDeserialize()
	{
		if (DeterministicLoad)
		{
			_deserializing++;
		}
	}

	public static void EndDeserialize()
	{
		if (_deserializing > 0)
		{
			_deserializing--;
		}
	}

	public static void StartLoad()
	{
		lock (_idLock)
		{
			_loadId = 0L;
		}
		DeterministicLoad = true;
	}

	public static void MarkLoadReady()
	{
		lock (_idLock)
		{
			_localAtReady = _localId;
		}
	}

	public static bool IsLocalId(ulong id)
	{
		return (uint)(id >> 32) == LocalHi;
	}

	public static bool IsPrivate(ulong id)
	{
		if ((uint)(id >> 32) == LocalHi)
		{
			return (long)(id & 0xFFFFFFFFu) > _localAtReady;
		}
		return false;
	}

	public static bool IsAnyLocalBand(ulong id)
	{
		uint num = (uint)(id >> 32);
		if (num != 2147483645)
		{
			return num == 2147483644;
		}
		return true;
	}

	public static long NextIdAfter(IEnumerable<DXEntity> ents)
	{
		long num = 0L;
		foreach (DXEntity ent in ents)
		{
			if (ent != null && (int)(ent.ID >> 32) == 2147483646)
			{
				num = Math.Max(num, (long)(ent.ID & 0xFFFFFFFFu));
			}
		}
		return num + 1;
	}

	public static int RenderIterationFor(DXScene scene)
	{
		if (_depth <= 0 || !Active)
		{
			return scene.Render_Iteration;
		}
		return (int)(Tick * 2);
	}
}
