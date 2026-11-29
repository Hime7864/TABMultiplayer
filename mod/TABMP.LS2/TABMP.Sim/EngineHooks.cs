using System.Runtime.CompilerServices;
using DXVision;

namespace TABMP.Sim;

public static class EngineHooks
{
	public static bool Active { get; private set; }

	public static int ApiVersion { get; private set; }

	public static bool EngineHasHooks => typeof(DXGame).Assembly.GetType("DXVision.DXSim", throwOnError: false) != null;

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
	private static void Install()
	{
		ApiVersion = (int)typeof(DXSim).GetField("ApiVersion").GetValue(null);
		DXSim.Hooks = new SimHooks();
	}
}
