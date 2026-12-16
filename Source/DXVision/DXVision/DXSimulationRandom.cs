using System;
using System.Runtime.InteropServices;

namespace DXVision;

// Level construction and the fixed tick run serially, but on different threads.
// UI, loading animations and background work must never advance these streams.
public static class DXSimulationRandom
{
	[ThreadStatic] private static int depth;
	[ThreadStatic] private static uint previousMath;
	private static ulong nextId;

	// x64 Windows: round to nearest, preserve denormals. Leave exception
	// masks alone. The loader and render thread have independent FP state.
	private const uint MathMask = 0x00000300 | 0x03000000;

	[DllImport("msvcrt.dll", CallingConvention = CallingConvention.Cdecl)]
	private static extern uint _controlfp(uint value, uint mask);

	public static void SetSimulationMath() => _controlfp(0, MathMask);

	public static ulong LastId => nextId;
	internal static DXRandom Stream { get; private set; }
	public static bool Active => depth != 0;

	// Camera-dependent particles may also create pooled entities and deferred
	// callbacks. They belong to the local frame, not the synchronized world.
	public readonly struct PresentationScope : IDisposable
	{
		private readonly int savedDepth;
		private readonly uint savedMath;
		internal PresentationScope(int saved) { savedDepth = saved; savedMath = previousMath; depth = 0; }
		public void Dispose() { depth = savedDepth; previousMath = savedMath; }
	}

	public static PresentationScope Presentation() => new PresentationScope(depth);

	public static void Reset(int seed)
	{
		Stream = new DXRandom(seed);
		// Ordinary DXGuid values never set bit 63. Reserve that namespace for this world.
		nextId = 0x8000000000000000UL | ((ulong)(uint)seed << 32);
	}

	// Optional load-time objects must not offset the ID of the first build.
	// Keep runtime IDs disjoint and their signed low word positive for AI scheduling.
	public static void BeginGameplay(int seed)
	{
		const uint runtimeBase = 1u << 24;
		if ((uint)nextId >= runtimeBase) throw new InvalidOperationException("Map exhausted its entity IDs.");
		nextId = (nextId & 0xffffffff00000000UL) | runtimeBase;
		Stream.Initialize(~seed); // independent of map generation and the behaviour stream
	}

	internal static ulong NextId() => ++nextId;

	public static void Enter()
	{
		if (Stream == null) throw new InvalidOperationException("Simulation seed not set");
		if (depth++ == 0)
		{
			previousMath = _controlfp(0, 0) & MathMask;
			if (previousMath != 0) SetSimulationMath();
		}
	}

	public static void Exit()
	{
		if (depth == 0) throw new InvalidOperationException("Unbalanced simulation scope");
		if (--depth == 0) _controlfp(previousMath, MathMask);
	}
}
