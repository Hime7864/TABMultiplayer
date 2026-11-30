using System.Runtime.CompilerServices;
using DXVision;

namespace TABMP.Sim;

/// <summary>
/// Connects the mod to an engine that has the DXSim hooks compiled in (the woven or rebuilt DXVision): installs
/// <see cref="SimHooks"/> as DXSim.Hooks, which replaces the Harmony engine patches. With the original engine
/// (no DXSim) the Harmony patches are used instead.
/// </summary>
public static class EngineHooks
{
	public static bool Active { get; private set; }

	/// <summary>The engine's hook API version (logged).</summary>
	public static int ApiVersion { get; private set; }

	public static bool EngineHasHooks => typeof(DXGame).Assembly.GetType("DXVision.DXSim", throwOnError: false) != null;

	/// <summary>Installs the hooks if the engine has them; false otherwise.</summary>
	public static bool TryInstall()
	{
		if (!EngineHasHooks)
		{
			return false;
		}
		Install();
		Active = true;
		return true;
	}

	[MethodImpl(MethodImplOptions.NoInlining)]
	// Separate and not inlined: DXSim only exists in the woven/rebuilt engine, so this method mustn't be compiled before the check.
	private static void Install()
	{
		ApiVersion = (int)typeof(DXSim).GetField("ApiVersion").GetValue(null);
		DXSim.Hooks = new SimHooks();
	}
}
