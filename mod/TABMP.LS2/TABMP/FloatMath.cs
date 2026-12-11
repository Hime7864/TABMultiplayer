using System;
using System.Runtime.InteropServices;

namespace TABMP;

/// <summary>
/// Floating-point results that depend on the PC rather than on the game (0.24.4).
/// <para>The C runtime's maths functions pick their code by processor: with FMA3 (AVX2 processors) they use fused
/// multiply-adds, without it plain SSE2, and the two give results that differ in the last bit for some inputs. Two
/// places in a game use such functions: .NET's Math (the CLR's own runtime, ucrtbase_clr0400.dll: Exp and Pow differ)
/// and the game's physics library (DXPhysicsNative.dll, with its own copy inside: powf in every physics step, sinf and
/// cosf for a body's angle). A lockstep needs the same bits on every PC.</para>
/// <para><see cref="Init"/> turns the FMA3 code off in the CLR's runtime, so .NET's Math gives the same results on
/// every processor, and takes a fingerprint: a hash of Math's results over fixed inputs (which also tells apart .NET
/// builds whose runtime computes differently) and whether the processor has AVX2 (what the physics library's own
/// copy goes by: it can't be switched). The players' fingerprints are compared when they connect
/// (<see cref="TABMP.MP.Session"/>, the engine tag); a difference is logged and shown, not refused.</para>
/// </summary>
internal static class FloatMath
{
	/// <summary>PF_AVX2_INSTRUCTIONS_AVAILABLE.</summary>
	private const uint Avx2 = 40u;

	[DllImport("ucrtbase_clr0400.dll", EntryPoint = "_set_FMA3_enable", CallingConvention = CallingConvention.Cdecl)]
	private static extern int SetFma3Ucrt(int enable);

	/// <summary>The CLR's runtime before .NET Framework 4.6.</summary>
	[DllImport("msvcr120_clr0400.dll", EntryPoint = "_set_FMA3_enable", CallingConvention = CallingConvention.Cdecl)]
	private static extern int SetFma3Msvcr(int enable);

	[DllImport("kernel32.dll")]
	private static extern bool IsProcessorFeaturePresent(uint feature);

	/// <summary>This PC's fingerprint: the hash of Math's results (8 hex digits), then "f" (AVX2: the physics library uses FMA3) or "n". Empty before <see cref="Init"/>.</summary>
	public static string Tag { get; private set; } = "";

	/// <summary>Called by Boot before the game's code runs.</summary>
	public static void Init()
	{
		string pinned;
		try
		{
			SetFma3Ucrt(0);
			pinned = "FMA3 off in ucrtbase_clr0400.dll";
		}
		catch (Exception)
		{
			try
			{
				SetFma3Msvcr(0);
				pinned = "FMA3 off in msvcr120_clr0400.dll";
			}
			catch (Exception ex)
			{
				pinned = "FMA3 NOT switched off in the CLR's runtime (" + ex.GetType().Name + "): Math.Exp and Math.Pow follow the processor";
			}
		}
		bool avx2 = false;
		try
		{
			avx2 = IsProcessorFeaturePresent(Avx2);
		}
		catch
		{
		}
		Tag = Fingerprint().ToString("X8") + (avx2 ? "f" : "n");
		Log.Info("Floating-point: " + pinned + "; fingerprint " + Tag + " (.NET's Math over fixed inputs, then f = AVX2 processor: the physics library uses FMA3, n = it doesn't). Players with different fingerprints can drift out of sync.");
	}

	/// <summary>What differs between two fingerprints, for the log and the players.</summary>
	public static string Difference(string mine, string theirs)
	{
		if (string.IsNullOrEmpty(mine) || string.IsNullOrEmpty(theirs))
		{
			return "one of them is unknown";
		}
		bool cpu = mine[mine.Length - 1] != theirs[theirs.Length - 1];
		bool math = mine.Substring(0, mine.Length - 1) != theirs.Substring(0, theirs.Length - 1);
		if (cpu && math)
		{
			return "one processor has AVX2/FMA3 and the other doesn't (the game's physics library computes differently), and .NET's maths differ too (another .NET Framework build)";
		}
		if (cpu)
		{
			return "one processor has AVX2/FMA3 and the other doesn't (the game's physics library computes differently)";
		}
		return ".NET's maths functions give different results (another .NET Framework build)";
	}

	/// <summary>A hash of the bits Math's functions return over a fixed pseudo-random set of inputs.</summary>
	private static uint Fingerprint()
	{
		ulong h = 1469598103934665603uL;
		ulong s = 0x9E3779B97F4A7C15uL;
		for (int i = 0; i < 20000; i++)
		{
			s ^= s << 13;
			s ^= s >> 7;
			s ^= s << 17;
			double x = (double)(s >> 11) / 9007199254740992.0 * 720.0 - 360.0;
			double y = (double)((s * 2654435761uL) >> 11) / 9007199254740992.0 * 200.0 - 100.0;
			double r = x * Math.PI / 180.0;
			h = Mix(h, Math.Sin(r));
			h = Mix(h, Math.Cos(r));
			h = Mix(h, Math.Tan(r));
			h = Mix(h, Math.Atan2(y, x));
			h = Mix(h, Math.Atan(y));
			h = Mix(h, Math.Asin(x / 360.0));
			h = Mix(h, Math.Acos(x / 360.0));
			h = Mix(h, Math.Exp(y / 20.0));
			h = Mix(h, Math.Log(Math.Abs(x) + 1E-09));
			h = Mix(h, Math.Log10(Math.Abs(y) + 1E-09));
			h = Mix(h, Math.Pow(Math.Abs(x) + 0.5, y / 40.0));
			h = Mix(h, Math.Sqrt(Math.Abs(x)));
			h = Mix(h, Math.Sinh(y / 30.0));
			h = Mix(h, Math.Cosh(y / 30.0));
			h = Mix(h, Math.Tanh(y / 30.0));
			// as the game uses them: through floats
			h = Mix(h, (float)Math.Sin((float)r));
			h = Mix(h, (float)Math.Cos((float)r));
			h = Mix(h, (float)Math.Pow((float)(Math.Abs(x) / 360.0), 2.2f));
		}
		return (uint)(h ^ (h >> 32));
	}

	private static ulong Mix(ulong h, double v)
	{
		return (h ^ (ulong)BitConverter.DoubleToInt64Bits(v)) * 1099511628211uL;
	}
}
