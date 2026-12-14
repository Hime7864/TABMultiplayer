using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Text;
using System.Threading;
using DXVision;
using DXVision.GUI;
using DXVision.Serialization;
using HarmonyLib;
using TABMP.Game;
using TABMP.MP;
using TABMP.Net;
using TABMP.Sim;

namespace TABMP;

/// <summary>
/// The Harmony patches that make the game deterministic and multiplayer-aware. Two kinds:
/// <list type="bullet">
/// <item>Engine fixes (installed with E): DXVision's frame loop, random numbers, ids, parallel loops, deferred work and
/// path finding. With the woven or rebuilt engine these are compiled-in hooks instead (<see cref="EngineHooks"/>), so
/// E skips them; with the original engine they are Harmony patches.</item>
/// <item>Game patches (installed with P): the game's own code (TheyAreBillions.exe, obfuscated - names go through
/// <see cref="G"/>): player input becomes lockstep commands, HUD and sound side effects stay local, presentation
/// code that reads simulation state (or vice versa) is separated.</item>
/// </list>
/// A recurring idea: code that only draws or plays sounds runs in "visual scope" (<see cref="SimContext.EnterVisual"/>),
/// where ids and random numbers come from local sources that don't touch the shared game state.
/// </summary>
public static class Patches
{
	private static Harmony _h;

	/// <summary>The mod's Harmony instance (the hint sync installs its patches on it when a game first needs them).</summary>
	internal static Harmony Harmony => _h;

	/// <summary>Fixed-seed replacements for the engine's thread-static / global randoms used by AI behaviours and helpers.</summary>
	public static readonly DXRandom BehaviourRandom = new DXRandom(24301);

	public static readonly DXRandom HelperRandom = new DXRandom(24302);

	[ThreadStatic]
	/// <summary>Stops <see cref="EntityId_Postfix"/> from handling the id it sets itself.</summary>
	private static bool _inIdPostfix;

	private static FieldInfo _idField;

	private static object _guidRandom;

	private static readonly FieldInfo _selectorField = null;

	/// <summary>The last captured HUD command and when: a held mouse button repeats the same command every frame (see <see cref="HudExecute_Prefix"/>).</summary>
	private static byte[] _lastCapture;

	private static double _lastCaptureAt;

	/// <summary>Counters for the log: how often each separation patch took effect.</summary>
	public static long BuildModeReadsInSim;

	public static long PausedEnergyChecksSkipped;

	/// <summary>
	/// Shared-state setup outside a tick (ColonyPower.Begin rechecking every building's power) on this thread: build mode
	/// reads as "not in build mode" as in a tick. A player holding a building placement at that moment changed which
	/// buildings counted as connected on that PC only.
	/// </summary>
	[ThreadStatic]
	public static int SimSetupScope;

	public static long EnergyWalks;

	private static FieldInfo _visibleCells;

	private static int _gateSites;

	public static readonly List<string> GateMethods = new List<string>();

	public static long GatesOpened;

	[ThreadStatic]
	/// <summary>
	/// The visible-cells gate (see <see cref="VisibleGate"/>): nesting depth of gated methods on this thread, and one bit
	/// per depth for "this method opened visual scope".
	/// </summary>
	private static int _gateDepth;

	[ThreadStatic]
	private static ulong _gateOpen;

	private static FieldInfo _hudCommand;

	private static MethodInfo _buildCommand;

	private static object _buildCommandObj;

	private static int _placementSites;

	public static long PlacementHudReads;

	public static long PlacementHudReadsInBuild;

	public static long LocalSceneryIgnored;

	private static readonly MethodInfo _entitiesAtCell = AccessTools.Method(typeof(DXWorldGrid), "EntitiesAtCell", new Type[3]
	{
		typeof(int),
		typeof(int),
		typeof(uint)
	});

	public static long SupplyRecomputesSkipped;

	private static readonly MethodInfo _renderIter = AccessTools.PropertyGetter(typeof(DXScene), "Render_Iteration");

	/// <summary>True when the multiplayer harness is installed (record, replay or co-op).</summary>
	internal static bool MP => Session.Instance != null;

	/// <summary>Installs every patch; each one is tried on its own so one that fails (logged) doesn't stop the rest.</summary>
	public static void Install()
	{
		_h = new Harmony("tabmp.coop");
		int ok = 0;
		int fail = 0;
		Config current = Config.Current;
		bool hooks = (current == null || !current.HarmonyEngine) && EngineHooks.TryInstall();
		int skipped = 0;
		Log.Info(hooks ? $"Engine fixes: DXSim hooks (engine hook API v{EngineHooks.ApiVersion})" : (EngineHooks.EngineHasHooks ? "Engine fixes: Harmony patches (harmony_engine=1 - the engine's DXSim hooks are left unused)" : "Engine fixes: Harmony patches (this engine has no DXSim hooks)"));
		// The frame's game logic is replaced by the lockstep driver; physics runs inside the ticks, not on its own thread.
		E("UpdateGameLogic", delegate
		{
			_h.Patch(AccessTools.Method(typeof(DXGame), "UpdateGameLogic"), Pre("UpdateGameLogic_Prefix"));
		});
		E("LoadPhysics", delegate
		{
			_h.Patch(AccessTools.Method(typeof(DXGame), "LoadPhysics"), Pre("LoadPhysics_Prefix"));
		});
		P("Run (window override)", delegate
		{
			_h.Patch(AccessTools.Method(typeof(DXGame), "Run"), Pre("Run_Prefix"));
		});
		P("SetScreenParameters (window override)", delegate
		{
			_h.Patch(AccessTools.Method(typeof(DXGame), "SetScreenParameters"), Pre("SetScreenParameters_Prefix"));
		});
		E("Paused", delegate
		{
			_h.Patch(AccessTools.PropertySetter(typeof(DXGame), "Paused"), null, Pre("Paused_Postfix"));
		});
		// Random numbers: every draw inside a tick comes from the session's seeded stream (SimContext.TryNext).
		E("genrand_uint32", delegate
		{
			_h.Patch(AccessTools.Method(typeof(DXRandom), "genrand_uint32"), Pre("Genrand_Prefix"));
		});
		E("DXRandom()", delegate
		{
			_h.Patch(AccessTools.Constructor(typeof(DXRandom), Type.EmptyTypes), null, Pre("RandomCtor_Postfix"));
		});
		// Game logic that polls the keyboard during a tick sees the recorded keys, not the real ones.
		E("Keyboard in simulation", delegate
		{
			_h.Patch(AccessTools.Method(typeof(DXHelper_Keyboard), "IsKeyPressed", new Type[2]
			{
				typeof(DXKeys),
				typeof(bool)
			}), Pre("KeyPressed_Prefix"));
		});
		// CSprite "pull" (the animation step the game ran per frame) changes simulation state: only inside a tick.
		P("CSprite pull (moved into the tick)", delegate
		{
			_h.Patch(SpritePull.PullMethod, Pre("SpritePull_Prefix"));
		});
		// Every Class51 (sound manager) method in visual scope: sounds pick random variants and make objects.
		P("Sound manager in visual scope", delegate
		{
			Type type5 = G.T("Class51");
			int num7 = 0;
			int num8 = 0;
			MethodInfo[] methods3 = type5.GetMethods(BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
			foreach (MethodInfo methodInfo4 in methods3)
			{
				if (!methodInfo4.IsAbstract && !methodInfo4.ContainsGenericParameters && methodInfo4.GetMethodBody() != null)
				{
					try
					{
						_h.Patch(methodInfo4, Pre("Visual_Prefix"), null, null, Pre("Visual_Finalizer"));
						num7++;
					}
					catch
					{
						num8++;
					}
				}
			}
			Log.Info($"Sound manager: {num7} methods run in visual scope ({num8} couldn't be patched)");
		});
		// DXImage takes a DXGuid id; images are made by drawing code at any time, so their ids must not use the shared counter.
		E("DXImage ids are local", delegate
		{
			_h.Patch(AccessTools.Constructor(typeof(DXImage), Type.EmptyTypes), Pre("Visual_Prefix"), null, null, Pre("Visual_Finalizer"));
		});
		// Map event markers (Class55.method_6, ZXMapEvent, the message queue) are UI: visual scope.
		P("Map events are visual", delegate
		{
			_h.Patch(G.M("Class55::method_6"), Pre("Visual_Prefix"), null, null, Pre("Visual_Finalizer"));
			Type type4 = G.T("ZX.Systems.ZXMapEvent");
			foreach (ConstructorInfo declaredConstructor in AccessTools.GetDeclaredConstructors(type4))
			{
				_h.Patch(declaredConstructor, Pre("Visual_Prefix"), null, null, Pre("Visual_Finalizer"));
			}
			_h.Patch(AccessTools.Method(type4, "OnPoolNew"), Pre("Visual_Prefix"), null, null, Pre("Visual_Finalizer"));
			foreach (ConstructorInfo declaredConstructor2 in AccessTools.GetDeclaredConstructors(G.T("ZX.GUI.OMessageQueue")))
			{
				_h.Patch(declaredConstructor2, Pre("Visual_Prefix"), null, null, Pre("Visual_Finalizer"));
			}
		});
		// Non-ZXEntity entities made in a tick (effects) get local ids, so drawing-dependent effects don't shift unit ids.
		E("Effect ids out of the sim band", delegate
		{
			_h.Patch(AccessTools.PropertySetter(typeof(DXEntity), "ID"), null, Pre("EntityId_Postfix"));
		});
		E("DXHelper_Random.Random (thread-static)", delegate
		{
			_h.Patch(AccessTools.PropertyGetter(typeof(DXHelper_Random), "Random"), Pre("HelperRandom_Prefix"));
		});
		E("DXRandom(int)", delegate
		{
			_h.Patch(AccessTools.Constructor(typeof(DXRandom), new Type[1] { typeof(int) }), null, Pre("RandomSeededCtor_Postfix"));
		});
		E("DXRandom(int[])", delegate
		{
			_h.Patch(AccessTools.Constructor(typeof(DXRandom), new Type[1] { typeof(int[]) }), null, Pre("RandomSeededCtor_Postfix"));
		});
		// DXGuid.New draws from a private System.Random: its Next() is redirected to the session's id counter.
		E("DXGuid random", delegate
		{
			_guidRandom = AccessTools.Field(typeof(DXGuid), "_WindowsRandom").GetValue(null);
			_h.Patch(AccessTools.Method(typeof(Random), "Next", Type.EmptyTypes), Pre("RandomNext_Prefix"));
		});
		// The engine's parallel loops run in order inside a tick (the multi-core simulation has its own, deterministic, tiles).
		E("Task.For1", delegate
		{
			_h.Patch(AccessTools.Method(typeof(DXHelper_Task), "For", new Type[5]
			{
				typeof(int),
				typeof(int),
				typeof(Action<int>),
				typeof(int),
				typeof(int)
			}), Pre("For1_Prefix"));
		});
		E("Task.For2", delegate
		{
			_h.Patch(AccessTools.Method(typeof(DXHelper_Task), "For", new Type[5]
			{
				typeof(int),
				typeof(int),
				typeof(Action<int, int>),
				typeof(int),
				typeof(int)
			}), Pre("For2_Prefix"));
		});
		E("Task.For3", delegate
		{
			_h.Patch(AccessTools.Method(typeof(DXHelper_Task), "For", new Type[5]
			{
				typeof(int),
				typeof(int),
				typeof(Action<int, int, int>),
				typeof(int),
				typeof(int)
			}), Pre("For3_Prefix"));
		});
		// Work the engine defers to "the next frame" runs at the next tick instead (frames differ between PCs; ticks don't).
		E("InvokeOnStartFrame", delegate
		{
			_h.Patch(AccessTools.Method(typeof(DXGame), "InvokeOnStartFrame"), Pre("Defer_Prefix"));
		});
		E("InvokeOnFinishFrame", delegate
		{
			_h.Patch(AccessTools.Method(typeof(DXGame), "InvokeOnFinishFrame"), Pre("Defer_Prefix"));
		});
		E("InvokeOnSafeLogicAndDrawing", delegate
		{
			_h.Patch(AccessTools.Method(typeof(DXGame), "InvokeOnSafeLogicAndDrawing"), Pre("Defer_Prefix"));
		});
		E("PostMethodManager.Invoke", delegate
		{
			_h.Patch(AccessTools.Method(typeof(DXPostMethodManager), "Invoke"), Pre("PostInvoke_Prefix"));
		});
		// Path finding requests made in a tick are solved in the tick, in order (Paths), instead of on background threads.
		E("FindPathConcurrent", delegate
		{
			_h.Patch(AccessTools.Method(typeof(DXWorldGrid), "FindPathConcurrent"), Pre("FindPathConcurrent_Prefix"));
		});
		E("FindPathConcurrentHigh", delegate
		{
			_h.Patch(AccessTools.Method(typeof(DXWorldGrid), "FindPathConcurrentWithHighPriority"), Pre("FindPathConcurrentHigh_Prefix"));
		});
		// Delayed actions (ms) become deferred actions at a tick (ms rounded up to whole 33.3 ms ticks).
		E("ExecuteWithDelay", delegate
		{
			_h.Patch(AccessTools.Method(typeof(DXHelper_Task), "ExecuteWithDelay", new Type[2]
			{
				typeof(int),
				typeof(Action)
			}), Pre("Delay_Prefix"));
		});
		E("ExecuteWithDelayId", delegate
		{
			_h.Patch(AccessTools.Method(typeof(DXHelper_Task), "ExecuteWithDelay", new Type[3]
			{
				typeof(string),
				typeof(int),
				typeof(Action)
			}), Pre("DelayId_Prefix"));
		});
		// The mod's own path cache follows the game's cache resets.
		E("ResetPathsCached", delegate
		{
			_h.Patch(AccessTools.Method(typeof(DXWorldGrid), "ResetPathsCached"), null, Pre("PathCacheResetAll_Postfix"));
		});
		E("ResetPathsCachedWithMask", delegate
		{
			_h.Patch(AccessTools.Method(typeof(DXWorldGrid), "ResetPathsCachedWithMask"), null, Pre("PathCacheResetMask_Postfix"));
		});
		E("CancelPathFindingFor", delegate
		{
			_h.Patch(AccessTools.Method(typeof(DXWorldGrid), "CancelPathFindingFor"), null, Pre("CancelPath_Postfix"));
		});
		// Class54 is the in-level game system (the HUD); Class49 the main menu; Class39 the game itself.
		P("ShowScene", delegate
		{
			_h.Patch(G.M("Class54::vmethod_0"), null, Pre("ShowScene_Postfix"));
		});
		P("MenuShown", delegate
		{
			_h.Patch(G.M("Class49::vmethod_0"), null, Pre("MenuShown_Postfix"));
		});
		// Class39.method_41: back to the main menu (Save and exit, Exit) - the host's goodbye says it left the game
		P("ReturnToMenu", delegate
		{
			_h.Patch(G.M("Class39::method_41"), Pre("ReturnToMenu_Prefix"));
		});
		Config current2 = Config.Current;
		if (current2 == null || current2.SeamlessReload)
		{
			P("Seamless reload", delegate
			{
				SeamlessReload.Patch(_h);
			});
		}
		Config current3 = Config.Current;
		if (current3 == null || current3.SaveFilter)
		{
			P("Save filter", delegate
			{
				SaveFilter.Patch(_h);
			});
		}
		// The player's clicks, keys, selections, buttons and windows, for freeze reports (the black box).
		P("Breadcrumbs", delegate
		{
			Breadcrumbs.Patch(_h);
		});
		// Shift + middle button is the ping; the HUD mustn't also treat it as its own middle-button action.
		P("Ping keeps flat mode", delegate
		{
			_h.Patch(G.M("Class54::OnMouseDown"), Pre("HudMouseDown_Prefix"));
		});
		// Ctrl+Shift+key combinations are the mod's (overlay, test keys, resync): the HUD doesn't get them.
		P("TABMP keys only", delegate
		{
			_h.Patch(G.M("Class54::OnKeyDown"), Pre("HudKeyDown_Prefix"));
		});
		// Co-op: only a player pauses (the pause key, the pause button); the game's windows don't pause everyone.
		P("Co-op: only a player's own pause", delegate
		{
			PauseGate.Patch(_h);
		});
		// The loading screen stays steady: the game's scene fades don't dim it.
		P("Loading screen: no scene fades under it", delegate
		{
			LoadScreen.Patch(_h);
		});
		// Only survival and custom maps are supported.
		P("Main menu: no campaign / challenge", delegate
		{
			_h.Patch(G.M("Class49::OnLoad"), null, Pre("MenuLoad_Postfix"));
		});
		// A co-op player's main menu is covered by the loading screen: it gets no keys either.
		P("Main menu: no keys under the loading screen", delegate
		{
			_h.Patch(G.M("Class49::OnKeyUp"), Pre("MenuKeyUp_Prefix"));
		});
		// LevelSetupDone tells the session when the game has finished setting a level up (it waits for it before loading).
		P("LevelSetup", delegate
		{
			_h.Patch(G.M("Class54::method_5"), Pre("LevelSetup_Prefix"), Pre("LevelSetup_Postfix"));
		});
		// 0.20.0 (issue #3): a level's saved units keep their ids while the level is set up (see SimContext.ReserveSavedIds).
		// (The check of the saved units after the load runs either way: with --no-reserve-load-ids it shows what goes wrong.)
		P("Saved ids reserved", delegate
		{
			_h.Patch(G.M("Class54::method_5"), Pre("ReserveSavedIds_Prefix"), Pre("SavedUnits_Postfix"));
		});
		if (Config.Current != null && !Config.Current.ReserveLoadIds)
		{
			_reidInLoadBand = false;
			SavedUnits.Reserve = false;
			Log.Info("Saved ids: not reserved before a level is set up, and a unit whose id is taken gets one of this PC's band (--no-reserve-load-ids)");
		}
		// 0.20.0 (issue #3): the game gives an entity a new id when its id is already taken. During a deterministic load that id
		// comes from the load band (the same on both PCs: SimContext.BeginReid); every case is counted and the first ones logged.
		P("Save diagnostics", delegate
		{
			_h.Patch(G.M("ZX.ZXLevelState::vmethod_0"), null, Pre("SaveGather_Postfix"));
		});
		P("Id clash log", delegate
		{
			_h.Patch(AccessTools.Method(typeof(DXGame), "AddEntityToList"), Pre("AddEntity_Prefix"), Pre("AddEntity_Postfix"), null, Pre("AddEntity_Finalizer"));
		});
		P("ChangeScene", delegate
		{
			_h.Patch(G.M("Class39::method_33"), Pre("LevelSetup_Prefix"));
		});
		// Entities read from a save get ids from the load's own counter (deterministic on every PC).
		E("ZipSerializer.Read", delegate
		{
			_h.Patch(AccessTools.Method(typeof(ZipSerializer), "Read"), Pre("Deserialize_Prefix"), null, null, Pre("Deserialize_Finalizer"));
		});
		// Player input: the HUD's execute (a command button / target click), repair-all and right click (move/attack) are
		// captured as lockstep commands instead of running at once.
		P("HUD.method_60", delegate
		{
			_h.Patch(Hud.ExecuteCommand, Pre("HudExecute_Prefix"));
		});
		P("HUD.method_12 (repair all)", delegate
		{
			_h.Patch(Hud.RepairAll, Pre("RepairAll_Prefix"));
		});
		P("HUD.method_40", delegate
		{
			_h.Patch(Hud.RightClick, Pre("HudRightClick_Prefix"));
		});
		// A right click on the minimap sends the selected units there. The game runs it on the spot, past the HUD's own
		// right click, so it used to reach this PC's game only (the units walked on one PC: a desync). It is captured as
		// the lockstep command a right click on the ground at that point makes. The game's handler
		// (OMiniMap.OnMouseRightDown) has a "catch when" filter, which Harmony can't patch: the click is taken where
		// the engine hands it to the handler (DXObject.OnMouseDown).
		P("Minimap right click", delegate
		{
			_miniMapType = G.T("ZX.GUI.OMiniMap");
			_miniMapArea = G.F("ZX.GUI.OMiniMap::rectangle_0") ?? throw new MissingFieldException("OMiniMap.rectangle_0 (the map's area) not found");
			_unitType = G.T("ZX.Entities.Unit");
			_h.Patch(AccessTools.Method(typeof(DXObject), "OnMouseDown"), Pre("MiniMapRightClick_Prefix"));
		});
		// The net under the captures: an order that runs outside the simulation came from an input path nobody captured.
		P("Orders outside the simulation are logged", delegate
		{
			_h.Patch(G.M("ZX.Commands.ZXCommand::method_19"), Pre("OrderOutsideSim_Prefix"));
		});
		// HUD effects of a command (cancel targeting and the like) that a replay or a remote command must not do again.
		string[] array = new string[3] { "method_56", "method_59", "method_66" };
		foreach (string k in array)
		{
			P("HUD." + k, delegate
			{
				_h.Patch(G.M("Class54::" + k), Pre("SuppressInReplay_Prefix"));
			});
		}
		// The order confirmation (marker) and unit voice: only for this player's own commands.
		P("HUD.method_63", delegate
		{
			_h.Patch(G.M("Class54::method_63"), Pre("SuppressForRemote_Prefix"));
		});
		P("Sound.method_14", delegate
		{
			_h.Patch(G.M("Class51::method_14"), Pre("VoiceForRemote_Prefix"));
		});
		P("Sound.method_12", delegate
		{
			_h.Patch(G.M("Class51::method_12"), Pre("VoiceForRemote_Prefix"));
		});
		// Other players' sounds and notifications (their unit deaths, building alerts, actions) don't play on this PC.
		P("Sound isolation", delegate
		{
			SoundIsolation.Patch(_h);
		});
		P("Mayors", delegate
		{
			Mayors.Patch(_h);
			Telescope.Patch(_h);
			Fallen.Patch(_h);
			ColonySaves.Patch(_h);
		});
		// Co-op saves: a picture of each player's base beside the save, for the launcher (presentation only).
		P("Save pictures", delegate
		{
			SaveShots.Patch(_h);
		});
		// Multi-colony: every wave's zombies are shared between the standing colonies.
		P("Wave split", delegate
		{
			WaveSplit.Patch(_h);
		});
		// Co-op team panel: losses counted from the game's entity deaths (counters only, never game state).
		P("Team panel", delegate
		{
			TeamHud.Patch(_h);
		});
		// Multi-colony: buildings on the minimap in their owner's colour (presentation only).
		P("Minimap owner colours", delegate
		{
			Cursors.Patch(_h);
		});
		P("End of the game", delegate
		{
			EndGame.Patch(_h);
		});
		P("Queue cancels", delegate
		{
			Queue.Patch(_h);
		});
		P("Builds", delegate
		{
			Builds.Patch(_h);
		});
		P("LevelStats", delegate
		{
			LevelStats.Patch(_h);
		});
		P("SpriteAnim", delegate
		{
			SpriteAnim.Patch(_h);
		});
		P("Enhancers", delegate
		{
			Enhancers.Patch(_h);
		});
		P("Terrain resource map synced and frozen", delegate
		{
			GridSync.Patch(_h);
		});
		P("Order-free updates", delegate
		{
			OrderFree.Patch(_h);
		});
		P("Tile updates: physics actions in tile order", delegate
		{
			TilePhase.Patch(_h);
		});
		// 0.20.1: a farm's dropped crops leave the world grid in the tick, not when their fade-out ends (see Crops).
		if (Config.Current == null || Config.Current.CropFix)
		{
			P("Crops", delegate
			{
				TABMP.Sim.Crops.Install(_h);
			});
		}
		else
		{
			Log.Info("Crops: not patched (--no-crop-fix)");
		}
		// Class53.method_2 counts resources around a building site; local-only scenery entities mustn't count.
		P("Resource cells ignore local scenery", delegate
		{
			_h.Patch(G.M("Class53::method_2"), null, null, Pre("SimCells_Transpiler"));
		});
		// Whether this player is in build mode is local UI state: game logic in a tick always sees "not in build mode".
		P("Build mode not seen by the simulation", delegate
		{
			_h.Patch(G.M("Class54::get_IsInBuildingMode"), Pre("BuildModeInSim_Prefix"));
			_h.Patch(G.M("Class54::get_InBuildingModeExtraEnergyEnabled"), Pre("BuildModeInSim_Prefix"));
		});
		// ZXEntity.vmethod_8 (and overrides) checks placement and reads the HUD's current command - local state. In a tick it
		// gets the Build command only while a build command is running (Builds.InPlace).
		P("Placement check doesn't read the HUD's command", delegate
		{
			_hudCommand = G.F("Class54::zxcommand_0");
			Type type3 = G.T("ZX.Commands.Build");
			_buildCommand = G.M("ZX.Commands.ZXCommand::smethod_2").MakeGenericMethod(type3);
			List<string> list = new List<string>();
			foreach (MethodInfo item in new MethodInfo[1] { G.M("ZX.Entities.ZXEntity::vmethod_8") }.Concat(Overrides(G.M("ZX.Entities.ZXEntity::vmethod_8"))))
			{
				// Harmony can't transpile methods with exception filters (catch ... when): those are left as they are.
				if (item.GetMethodBody().ExceptionHandlingClauses.Any((ExceptionHandlingClause c) => c.Flags == ExceptionHandlingClauseOptions.Filter))
				{
					list.Add((G.ReadableTypeName(item.DeclaringType) ?? item.DeclaringType.Name) + "." + G.ReadableMethodName(item));
				}
				else
				{
					_h.Patch(item, null, null, Pre("PlacementHud_Transpiler"));
				}
			}
			if (list.Count > 0)
			{
				Log.Info("Placement check: skipped (exception filters): " + string.Join(", ", list));
			}
			Log.Info($"Placement check: {_placementSites} reads of the HUD's command replaced");
		});
		// SystemForBuildings' start-of-frame energy check runs only from the driver (in a tick), not every frame.
		P("Paused energy check only in the tick", delegate
		{
			_h.Patch(G.M("ZX.Entities.SystemForBuildings::DXVision.IDXSystem.System_OnStartFrame"), Pre("PausedEnergyCheck_Prefix"));
		});
		// SystemForBuildings.method_0 (the "not enough energy" walk): ties by id, and once per colony.
		P("Energy walk in a fixed order, per colony", delegate
		{
			_h.Patch(G.M("ZX.Entities.SystemForBuildings::method_0"), Pre("BuildingEnergy_Prefix"));
		});
		// Class47 (on-screen effects) in visual scope. Elsewhere, code that checks DXWorldGrid.VisibleCells (what this player
		// sees) is gated: the branch taken for a visible cell runs in visual scope, see VisibleGate_Transpiler.
		P("On-screen effects in visual scope", delegate
		{
			int num2 = 0;
			MethodInfo[] methods2 = G.T("Class47").GetMethods(BindingFlags.DeclaredOnly | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
			foreach (MethodInfo methodInfo2 in methods2)
			{
				if (!methodInfo2.IsAbstract && !methodInfo2.ContainsGenericParameters && methodInfo2.GetMethodBody() != null)
				{
					try
					{
						_h.Patch(methodInfo2, Pre("Visual_Prefix"), null, null, Pre("Visual_Finalizer"));
						num2++;
					}
					catch
					{
					}
				}
			}
			_visibleCells = AccessTools.Field(typeof(DXWorldGrid), "VisibleCells");
			int num3 = 0;
			Type[] array2;
			try
			{
				array2 = G.Asm.GetTypes();
			}
			catch (ReflectionTypeLoadException ex)
			{
				array2 = ex.Types.Where((Type t) => t != null).ToArray();
			}
			int metadataToken = _visibleCells.MetadataToken;
			Type[] array3 = array2;
			foreach (Type type2 in array3)
			{
				string text = G.ReadableTypeName(type2) ?? "";
				if (!(text == "Class47") && !(text == "Class54") && !text.StartsWith("ZX.GUI"))
				{
					methods2 = type2.GetMethods(BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
					foreach (MethodInfo methodInfo3 in methods2)
					{
						byte[] array4;
						try
						{
							if (!methodInfo3.IsAbstract && !methodInfo3.ContainsGenericParameters)
							{
								array4 = methodInfo3.GetMethodBody()?.GetILAsByteArray();
								goto IL_0180;
							}
						}
						catch
						{
						}
						continue;
						IL_0180:
						if (array4 != null)
						{
							bool flag = false;
							for (int num5 = 0; num5 + 4 < array4.Length; num5++)
							{
								if (flag)
								{
									break;
								}
								// 126 = ldsfld: the method reads a static field; is it VisibleCells?
								if (array4[num5] == 126)
								{
									int num6 = BitConverter.ToInt32(array4, num5 + 1);
									try
									{
										flag = num6 == metadataToken || methodInfo3.Module.ResolveField(num6) == _visibleCells;
									}
									catch
									{
									}
								}
							}
							if (flag)
							{
								try
								{
									if (methodInfo3.GetMethodBody().ExceptionHandlingClauses.Any((ExceptionHandlingClause c) => c.Flags == ExceptionHandlingClauseOptions.Filter))
									{
										GateMethods.Add(text + "." + G.ReadableMethodName(methodInfo3) + " (filter: skipped)");
										continue;
									}
								}
								catch
								{
								}
								int gateSites = _gateSites;
								try
								{
									_h.Patch(methodInfo3, Pre("Gate_Prefix"), null, Pre("VisibleGate_Transpiler"), Pre("Gate_Finalizer"));
								}
								catch (Exception ex2)
								{
									Log.Warn("Visible-cells gate: can't patch " + text + "." + G.ReadableMethodName(methodInfo3) + ": " + ex2.Message);
									continue;
								}
								if (_gateSites > gateSites)
								{
									num3++;
									GateMethods.Add(text + "." + G.ReadableMethodName(methodInfo3));
								}
							}
						}
					}
				}
			}
			Log.Info(string.Format("On-screen effects: {0} Class47 methods in visual scope; visible-cells checks gated in {1} methods ({2} sites): {3}", num2, num3, _gateSites, string.Join(", ", GateMethods)));
		});
		P("Hit effects without the camera", delegate
		{
			HitEffects.Patch(_h);
		});
		if (Config.Current.Watch && ModInfo.Build.IsSteam)
		{
			Log.Warn("--watch works with the GOG build only (its method list is in GOG tokens)");
		}
		else if (Config.Current.Watch)
		{
			P("Runtime watch", delegate
			{
				Watch.Patch(_h);
			});
		}
		// Logs mayor bonus creation (it once failed silently).
		P("Bonus creation log", delegate
		{
			_h.Patch(G.M("ZX.Commands.EntityBonusCreation::vmethod_13"), Pre("BonusExecute_Prefix"), null, null, Pre("BonusExecute_Finalizer"));
		});
		// Building.method_47 recomputes a building's supply; the HUD calls it from tooltips - only the simulation may.
		// It also adds the colony state's command center extras, so it runs as the building's owner (finalizer restores).
		P("Building supply only from the simulation", delegate
		{
			_h.Patch(G.M("ZX.Entities.Building::method_47"), Pre("SupplyRecompute_Prefix"), null, null, Pre("SupplyRecompute_Finalizer"));
		});
		// A modal screen open on one PC (e.g. the mayor window) must not change what the game logic does in a tick.
		array = new string[2] { "Class54::OnStartUpdate", "Class39::method_31" };
		foreach (string j in array)
		{
			P("IsInModal " + j, delegate
			{
				_h.Patch(G.M(j), null, null, Pre("IsInModal_Transpiler"));
			});
		}
		// 0.14.4: a structure that finishes building while off this PC's screen ends its placement fade-in (see the postfix).
		P("Finished structures end their placement animation", delegate
		{
			_structureType = G.T("ZX.Entities.Structure");
			_buildableType = G.T("ZX.Components.CBuildable");
			_isBeingBuilt = G.P("ZX.Entities.Structure", "IsBeingBuilt");
			_animate = AccessTools.Method(typeof(DXObject), "Animate");
			_h.Patch(G.P("ZX.Entities.ZXEntity", "Enabled").GetSetMethod(nonPublic: true), null, Pre("StructureEnabled_Postfix"));
		});
		// Building methods that use the render frame counter (animation timing) get a per-tick value in the simulation.
		P("Render_Iteration in Building", delegate
		{
			Type type = G.T("ZX.Entities.Building");
			int num = 0;
			MethodInfo[] methods = type.GetMethods(BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
			foreach (MethodInfo methodInfo in methods)
			{
				if (!methodInfo.IsAbstract && methodInfo.GetMethodBody() != null && PatchProcessor.GetOriginalInstructions(methodInfo).Any((CodeInstruction i) => i.Calls(_renderIter)))
				{
					_h.Patch(methodInfo, null, null, Pre("RenderIteration_Transpiler"));
					num++;
				}
			}
			Log.Info("Render_Iteration transpiled in " + num + " Building methods");
		});
		Log.Info($"Patches installed: {ok} ok, {fail} failed" + (hooks ? $", {skipped} engine patches replaced by DXSim hooks" : ""));
		// An engine fix: skipped (counted) when the engine has the hooks.
		void E(string what, Action a)
		{
			if (hooks)
			{
				skipped++;
			}
			else
			{
				P(what, a);
			}
		}
		void P(string what, Action a)
		{
			try
			{
				a();
				ok++;
			}
			catch (Exception e)
			{
				fail++;
				Log.Error("Patch failed: " + what, e);
			}
		}
		static HarmonyMethod Pre(string name)
		{
			return new HarmonyMethod(typeof(Patches).GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic));
		}
	}

	private static Type _structureType;

	private static Type _buildableType;

	private static PropertyInfo _isBeingBuilt;

	private static MethodInfo _animate;

	/// <summary>Structures whose placement animation was ended when they finished building (for the log).</summary>
	public static int PlacementAnimationsEnded;

	/// <summary>
	/// 0.14.4: walls, gates and towers built off this PC's screen stayed half-transparent. A placed structure fades in
	/// (the Build command's 200 ms clip, to the opacity it had then: 0.5 while under construction), but the engine only
	/// advances an object's animation while it is on screen, unless the object opts out of that (buildings do; walls
	/// don't). On the PC that didn't see the wall, its fade-in was still waiting when the wall was finished and made
	/// opaque, and played later, when the wall came into view, leaving it at 0.5. When a structure is enabled at the end
	/// of its construction (it still has its CBuildable then) with that animation still pending, the animation is run to
	/// its end now (in visual scope, so its callbacks stay out of the simulation) and the structure made opaque again.
	/// </summary>
	private static void StructureEnabled_Postfix(object __instance, bool __0)   // __0: the parameter name is obfuscated
	{
		if (!MP || !__0 || _structureType == null || !_structureType.IsInstanceOfType(__instance))
		{
			return;
		}
		try
		{
			DXEntity e = (DXEntity)__instance;
			DXObject so = e.SceneObject;
			if (so == null || !so.IsAnimating || (bool)_isBeingBuilt.GetValue(e))
			{
				return;
			}
			bool buildable = false;
			List<DXComponent> components = e.Components;
			if (components != null)
			{
				foreach (DXComponent c in components)
				{
					if (c != null && _buildableType.IsInstanceOfType(c))
					{
						buildable = true;
						break;
					}
				}
			}
			if (!buildable)
			{
				return;
			}
			SimContext.EnterVisual();
			try
			{
				for (int i = 0; i < 4 && so.IsAnimating; i++)
				{
					_animate.Invoke(so, new object[1] { 600000.0 });
				}
			}
			finally
			{
				SimContext.ExitVisual();
			}
			so.Opacity = 1f;
			int n = ++PlacementAnimationsEnded;
			if (n <= 5 || n % 100 == 0)
			{
				Log.Info($"Placement animation ended for a structure finished off screen: {G.ReadableTypeName(e.GetType()) ?? e.GetType().Name}#{e.ID:X} ({n} so far)");
			}
		}
		catch (Exception ex)
		{
			Log.Warn("Structure placement animation: " + ex.Message);
		}
	}

	/// <summary>Replaces the engine's per-frame game logic with the lockstep driver (it runs the ticks that are due).</summary>
	internal static bool UpdateGameLogic_Prefix(DXGame __instance)
	{
		if (!MP)
		{
			return true;
		}
		// the save pictures' offscreen frames (SaveShots): no ticks, the sim never sees their camera
		if (SaveShots.Capturing)
		{
			return false;
		}
		long hook = Perf.T;
		Perf.FrameStart(hook);
		try
		{
			Driver.OnFrame(__instance);
			long t = Perf.T;
			Overlay.Update(__instance);
			Perf.Add(Perf.F.Info, t);
			t = Perf.T;
			LoadScreen.Frame(__instance);
			Perf.Add(Perf.F.LoadScreen, t);
			t = Perf.T;
			InviteCard.Frame(__instance);
			Perf.Add(Perf.F.Invite, t);
			t = Perf.T;
			SyncHintView.Frame(__instance);
			Perf.Add(Perf.F.SyncHint, t);
			t = Perf.T;
			NetPanel.Frame(__instance);
			Perf.Add(Perf.F.NetPanel, t);
			t = Perf.T;
			PerfPanel.Frame(__instance);
			Perf.Add(Perf.F.Panel, t);
		}
		catch (Exception e)
		{
			Log.Error("Driver.OnFrame", e);
		}
		Perf.Add(Perf.F.Hook, hook);
		return false;
	}

	/// <summary>Stops the engine from starting its physics thread: physics is stepped inside the ticks.</summary>
	internal static bool LoadPhysics_Prefix(DXGame __instance)
	{
		if (!MP)
		{
			return true;
		}
		Log.Info("Physics thread disabled (lockstep drives physics)");
		return false;
	}

	/// <summary>Keeps the launcher's window size and position when the game applies its own screen settings.</summary>
	private static void SetScreenParameters_Prefix(ref DXScreenParameters parameters)
	{
		Config current = Config.Current;
		if (current == null || string.IsNullOrEmpty(current.Window))
		{
			return;
		}
		try
		{
			parameters = new DXScreenParameters_Window(WindowRect(current))
			{
				NScreen = Math.Max(0, current.Monitor)
			};
			Log.Info("Kept window override on SetScreenParameters");
		}
		catch
		{
		}
	}

	/// <summary>The window rectangle from "WxH" and "X,Y".</summary>
	private static Rectangle WindowRect(Config c)
	{
		string[] array = c.Window.ToLowerInvariant().Split('x');
		int result = 0;
		int result2 = 0;
		if (!string.IsNullOrEmpty(c.WindowPos))
		{
			string[] array2 = c.WindowPos.Split(',');
			if (array2.Length == 2)
			{
				int.TryParse(array2[0].Trim(), out result);
				int.TryParse(array2[1].Trim(), out result2);
			}
		}
		return new Rectangle(result, result2, int.Parse(array[0]), int.Parse(array[1]));
	}

	/// <summary>The launcher's window size at start-up.</summary>
	private static void Run_Prefix(ref DXScreenParameters screenParametes)
	{
		Config current = Config.Current;
		if (current == null || string.IsNullOrEmpty(current.Window))
		{
			return;
		}
		try
		{
			screenParametes = new DXScreenParameters_Window(WindowRect(current))
			{
				NScreen = Math.Max(0, current.Monitor)
			};
			Log.Info(string.Format("Window override: {0}{1} on monitor {2}", current.Window, string.IsNullOrEmpty(current.WindowPos) ? "" : (" at " + current.WindowPos), Math.Max(0, current.Monitor)));
		}
		catch (Exception ex)
		{
			Log.Warn("Window override failed: " + ex.Message);
		}
	}

	/// <summary>
	/// Pausing is shared: when this player pauses or unpauses, the session tells the others. Not for the remote pause
	/// being applied here, the mayor window's own pause, or after the game has ended.
	/// </summary>
	internal static void Paused_Postfix(bool value)
	{
		Session instance = Session.Instance;
		if (Session.LockstepRunning)
		{
			Log.Info(string.Format("Pause {0} at tick {1}{2}", value ? "on" : "off", SimContext.Tick, Driver.InTick ? " (a tick was running)" : ""));
		}
		if (instance != null && !instance.ApplyingRemotePause && Session.LockstepRunning)
		{
			if (Mayors.SuppressPauseBroadcast)
			{
				Log.Info("  (the mayor window's own pause: not sent to the other player)");
			}
			else if (EndGame.Active)
			{
				Log.Info("  (after the end of the game: not sent to the other player)");
			}
			else
			{
				instance.OnLocalPauseChanged(value);
			}
		}
	}

	/// <summary>Every random draw in a tick comes from the session's deterministic stream.</summary>
	private static bool Genrand_Prefix(DXRandom __instance, ref uint __result)
	{
		return !SimContext.TryNext(__instance, out __result);
	}

	/// <summary>A DXRandom made in a tick without a seed (it would seed from the clock) gets the next session seed.</summary>
	internal static void RandomCtor_Postfix(DXRandom __instance)
	{
		if (SimContext.InSim && SimContext.Active && SimContext.Free)
		{
			// 0.26.0: a generator made without a seed in the free simulation: seeded from the maker's stream (the same on
			// every PC), then it runs as it is
			if (!SimContext.InVisual && !SimContext.FreeLocalDraws)
			{
				__instance.Initialize(SimContext.FreeSeed());
			}
			return;
		}
		if (SimContext.InSim && SimContext.Active)
		{
			int seed = SimContext.NextSeed();
			__instance.Initialize(seed);
			SimContext.MarkNative(__instance, seed);
		}
	}

	/// <summary>In a tick, the game's keyboard polls see the recorded keys (<see cref="Replay.SimKey"/>).</summary>
	internal static bool KeyPressed_Prefix(DXKeys key, ref bool __result)
	{
		if (!SimContext.InSim || !SimContext.Active || Replay.ReadingRealKeys)
		{
			return true;
		}
		__result = Replay.SimKey(key);
		return false;
	}

	/// <summary>The sprite pull only runs in a tick (it moved there from the frame).</summary>
	private static bool SpritePull_Prefix()
	{
		if (MP)
		{
			return SimContext.InSim;
		}
		return true;
	}

	/// <summary>A DXRandom made in a tick with a seed keeps its own stream; it is marked so its draws are traced.</summary>
	private static void RandomSeededCtor_Postfix(DXRandom __instance, object[] __args)
	{
		if (!SimContext.InSim || !SimContext.Active)
		{
			return;
		}
		int num = 0;
		if (__args.Length != 0 && __args[0] is int num2)
		{
			num = num2;
		}
		else if (__args.Length != 0 && __args[0] is int[] array)
		{
			int[] array2 = array;
			foreach (int num3 in array2)
			{
				num = num * 31 + num3;
			}
		}
		SimContext.MarkNative(__instance, num);
	}

	/// <summary>DXHelper_Random.Random is thread-static (a different stream per thread): one fixed-seed random instead.</summary>
	private static bool HelperRandom_Prefix(ref DXRandom __result)
	{
		__result = HelperRandom;
		return false;
	}

	/// <summary>
	/// A non-unit entity (an effect) that took an id from the simulation band in a tick is moved to the local band and the
	/// sim id is given back when possible, so effects that depend on the camera don't shift the ids of later units.
	/// </summary>
	internal static void EntityId_Postfix(DXEntity __instance, ulong value)
	{
		// 0.26.0, the free simulation: an effect (not a unit) gives its stream id back, so the camera that decides which
		// effects are made can't shift the ids of the units made after it
		if (!_inIdPostfix && SimContext.Free && SimContext.InSim && !SimContext.InVisual && !Hud.ZXEntityType.IsInstanceOfType(__instance) && SimContext.FreeGiveBack(value, out var freeLocal))
		{
			_inIdPostfix = true;
			try
			{
				__instance.ID = freeLocal;
			}
			finally
			{
				_inIdPostfix = false;
			}
			return;
		}
		// 0.26.0: a unit a joining PC's own simulation made is provisional until the host's hint confirms it
		if (SimContext.Follower && !_inIdPostfix)
		{
			HintSync.OnIdAssigned(__instance, value);
		}
		if (_freeIdTrace && !_inIdPostfix && SimContext.Free && SimContext.InSim && !SimContext.InVisual && Hud.ZXEntityType.IsInstanceOfType(__instance) && Interlocked.Increment(ref _freeIdTraced) <= 20000)
		{
			Log.Info($"free id {value:X} {__instance.GetType().Name} tick {SimContext.Tick}{(HintSync.Applying ? " (from a hint)" : "")} by {SimContext.FreeTraceSite()}");
		}
		if (!_inIdPostfix && SimContext.InSim && SimContext.Active && !SimContext.Free && !Hud.ZXEntityType.IsInstanceOfType(__instance) && SimContext.TryRebandEffectId(value, out var local, out var rolledBack))
		{
			_inIdPostfix = true;
			try
			{
				__instance.ID = local;
			}
			finally
			{
				_inIdPostfix = false;
			}
			long num = Interlocked.Increment(ref SimContext.EffectIdsRebanded);
			if (!rolledBack)
			{
				Interlocked.Increment(ref SimContext.EffectIdsNotRolledBack);
			}
			if (num <= 5 || num % 1000 == 0L)
			{
				Log.Info($"Effect id moved out of the sim band: {__instance.GetType().Name} {value:X} -> {local:X} ({num} so far, {SimContext.EffectIdsNotRolledBack} without rollback)");
			}
		}
	}

	/// <summary>Enters visual scope (local ids and randoms); the finalizer leaves it, also when the method throws.</summary>
	private static void Visual_Prefix()
	{
		SimContext.EnterVisual();
	}

	private static Exception Visual_Finalizer(Exception __exception)
	{
		SimContext.ExitVisual();
		return __exception;
	}

	/// <summary>DXGuid's private System.Random: ids come from the session's counter instead (System.Random.Next is patched for all callers, hence the check).</summary>
	private static bool RandomNext_Prefix(object __instance, ref int __result)
	{
		if (__instance != _guidRandom || !MP)
		{
			return true;
		}
		__result = SimContext.NextGuidPart();
		return false;
	}

	/// <summary>Work deferred to the next frame from a tick runs at the start of the next tick instead.</summary>
	internal static bool Defer_Prefix(Action a)
	{
		if (!SimContext.InSim || !SimContext.Active)
		{
			return true;
		}
		Deferred.Add(a, SimContext.Tick + 1);
		return false;
	}

	/// <summary>The same for the frame post-method queues.</summary>
	private static bool PostInvoke_Prefix(DXPostMethodManager __instance, Action method)
	{
		if (!SimContext.InSim || !SimContext.Active)
		{
			return true;
		}
		DXGame current = DXGame.Current;
		if (current == null)
		{
			return true;
		}
		if (__instance == current.PostMethods_OnStartFrame || __instance == current.PostMethods_OnFinishFrame || __instance == current.PostMethods_OnSafeLogicAndDrawing)
		{
			Deferred.Add(method, SimContext.Tick + 1);
			return false;
		}
		return true;
	}

	/// <summary>A path request made in a tick is queued and solved in order at the tick's path step, not on a worker thread.</summary>
	internal static bool FindPathConcurrent_Prefix(out DXWorldGrid.PathFindingRequest pfr, int cellSize, Point p1, Point p2, uint mask, bool nearPath, DXWorldGrid.PathFindingRequest.OnPathFoundDelegate onPathFound, object userData, int? maxNodes, bool useCache)
	{
		pfr = null;
		if (!SimContext.InSim || !SimContext.Active || (SimContext.Free && !Paths.FreeInTick))
		{
			Interlocked.Increment(ref Paths.OutsideRequests);
			return true;
		}
		pfr = new DXWorldGrid.PathFindingRequest(cellSize, p1, p2, mask, nearPath, onPathFound, userData, maxNodes, useCache);
		Paths.Enqueue(pfr, high: false);
		return false;
	}

	private static bool FindPathConcurrentHigh_Prefix(out DXWorldGrid.PathFindingRequest pfr, int cellSize, Point p1, Point p2, uint mask, bool nearPath, DXWorldGrid.PathFindingRequest.OnPathFoundDelegate onPathFound, object userData, int? maxNodes, bool useCache)
	{
		pfr = null;
		if (!SimContext.InSim || !SimContext.Active || (SimContext.Free && !Paths.FreeInTick))
		{
			Interlocked.Increment(ref Paths.OutsideRequests);
			return true;
		}
		pfr = new DXWorldGrid.PathFindingRequest(cellSize, p1, p2, mask, nearPath, onPathFound, userData, maxNodes, useCache);
		Paths.Enqueue(pfr, high: true);
		return false;
	}

	/// <summary>DXHelper_Task.For overloads: in a tick the loop runs in order on this thread.</summary>
	private static bool For1_Prefix(int startInclusive, int endExlusive, Action<int> action)
	{
		if (!SimContext.InSim)
		{
			return true;
		}
		for (int i = startInclusive; i < endExlusive; i++)
		{
			action(i);
		}
		return false;
	}

	private static bool For2_Prefix(int startInclusive, int endExlusive, Action<int, int> action)
	{
		if (!SimContext.InSim)
		{
			return true;
		}
		action(startInclusive, endExlusive);
		return false;
	}

	private static bool For3_Prefix(int startInclusive, int endExlusive, Action<int, int, int> action)
	{
		if (!SimContext.InSim)
		{
			return true;
		}
		action(startInclusive, endExlusive, 0);
		return false;
	}

	/// <summary>A delayed action from a tick runs at a tick (the delay rounded up to whole ticks), except after the game ended.</summary>
	internal static bool Delay_Prefix(int delayMs, Action action)
	{
		if (!SimContext.InSim || !SimContext.Active || EndGame.Active)
		{
			return true;
		}
		Deferred.Add(action, SimContext.Tick + Math.Max(1L, (long)Math.Ceiling((double)delayMs / 33.333333333333336)));
		return false;
	}

	private static bool DelayId_Prefix(string id, int delayMs, Action action)
	{
		if (!SimContext.InSim || !SimContext.Active || EndGame.Active)
		{
			return true;
		}
		Deferred.Add(action, SimContext.Tick + Math.Max(1L, (long)Math.Ceiling((double)delayMs / 33.333333333333336)));
		return false;
	}

	/// <summary>The game's path cancel and cache resets, applied to the mod's queue and cache too.</summary>
	private static void CancelPath_Postfix(object userData)
	{
		Paths.Cancel(userData);
	}

	private static void PathCacheResetAll_Postfix()
	{
		Paths.OnCacheReset(0u, all: true);
	}

	private static void PathCacheResetMask_Postfix(uint mask)
	{
		Paths.OnCacheReset(mask, all: false);
	}

	/// <summary>Greys out the main menu's Campaign and Challenge of the week (not supported in multiplayer).</summary>
	private static void MenuLoad_Postfix(object __instance)
	{
		(string, string)[] array = new(string, string)[2]
		{
			("Class49::zxbuttonLink_4", "Campaign"),
			("Class49::zxbuttonLink_1", "Challenge of the week")
		};
		for (int i = 0; i < array.Length; i++)
		{
			var (spec, text) = array[i];
			try
			{
				object value = G.F(spec).GetValue(__instance);
				if (value != null)
				{
					PropertyInfo propertyInfo = null;
					Type type = value.GetType();
					while (type != null && propertyInfo == null)
					{
						propertyInfo = type.GetProperty("Enabled", BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
						type = type.BaseType;
					}
					if (propertyInfo == null)
					{
						throw new MissingMemberException("no Enabled property");
					}
					propertyInfo.SetValue(value, false);
					Log.Info("Main menu: \"" + text + "\" disabled (not supported by TABMP)");
				}
			}
			catch (Exception ex)
			{
				Log.Warn("Main menu: couldn't disable \"" + text + "\": " + ex.Message);
			}
		}
	}

	/// <summary>Shift + middle button is a ping: the HUD doesn't get it.</summary>
	private static bool HudMouseDown_Prefix(DXMouseState.TButton __0, ref bool __result)
	{
		if (__0 == DXMouseState.TButton.Middle && Replay.IsRealKeyDown(DXKeys.ShiftKey))
		{
			__result = false;
			return false;
		}
		return true;
	}

	/// <summary>Ctrl+Shift+key is the mod's: the HUD doesn't get it; nor any key while the supplies keys are on or the
	/// loading screen covers the game.</summary>
	private static bool HudKeyDown_Prefix(ref bool __result)
	{
		if (Supplies.Open || LoadScreen.Active || (Replay.IsRealKeyDown(DXKeys.ControlKey) && Replay.IsRealKeyDown(DXKeys.ShiftKey)))
		{
			__result = true;
			return false;
		}
		return true;
	}

	/// <summary>The main menu gets no keys while the loading screen covers it.</summary>
	private static bool MenuKeyUp_Prefix(ref bool __result)
	{
		if (LoadScreen.Active)
		{
			__result = true;
			return false;
		}
		return true;
	}

	private static void MenuShown_Postfix()
	{
		Session.MenuShown = true;
		Log.Info("Main menu shown");
		TABMP.Sim.BehaviourTable.Prepare("at the main menu");
	}

	/// <summary>The game goes back to the main menu (Class39.method_41): after a co-op game's end the launcher opens
	/// in the party instead (<see cref="EndGame.ContinueToLauncher"/>); otherwise the session notes it (<see cref="Session.OnReturnToMenu"/>).</summary>
	private static bool ReturnToMenu_Prefix()
	{
		try
		{
			if (EndGame.ContinueToLauncher())
			{
				return false;
			}
			Session.Instance?.OnReturnToMenu();
		}
		catch (Exception e)
		{
			Log.Error("OnReturnToMenu", e);
		}
		return true;
	}

	private static void LevelSetup_Prefix()
	{
		Session.LevelSetupDone = false;
	}

	private static void ReserveSavedIds_Prefix(DXLevel __0)
	{
		try
		{
			SavedUnits.BeforeSetup(__0);
		}
		catch (Exception ex)
		{
			Log.Warn("Level load: reserving the saved ids failed: " + ex.Message);
		}
	}

	private static void SaveGather_Postfix(object __instance)
	{
		SavedUnits.AfterSaveGather(__instance);
	}

	private static void SavedUnits_Postfix(DXLevel __0)
	{
		try
		{
			// Checked when the level is ready (Session.OnLevelReady): the game adds the units over the next frames.
			SavedUnits.AfterSetup(__0);
		}
		catch (Exception ex)
		{
			Log.Warn("Level load: checking the saved units failed: " + ex.Message);
		}
	}

	/// <summary>Entities the game gave a new id because theirs was taken (DXGame.AddEntityToList), since the start.</summary>
	public static int IdClashes;

	/// <summary>A new id the game gives during a deterministic load comes from the load band (off with --no-reserve-load-ids).</summary>
	private static bool _reidInLoadBand = true;

	/// <summary>Test (--free-id-trace): every unit's new id in the free simulation goes to the log, with its maker.</summary>
	internal static bool _freeIdTrace;

	private static int _freeIdTraced;

	private static void AddEntity_Prefix(DXEntity entity, out ulong __state)
	{
		// 0.26.0: a joining PC's own unit with the id of a copy made from the host's hint takes over from it
		if (SimContext.Follower && HintSync.On)
		{
			HintSync.BeforeAdd(entity);
		}
		__state = entity?.ID ?? 0uL;
		if (_reidInLoadBand)
		{
			SimContext.BeginReid();
		}
	}

	private static Exception AddEntity_Finalizer(Exception __exception)
	{
		SimContext.EndReid();
		return __exception;
	}

	private static void AddEntity_Postfix(DXEntity entity, ulong __state)
	{
		// 0.26.0: the hint sync's host looks at every entity added to the game (its units made)
		if (HintSync.On)
		{
			HintSync.OnAdded(entity);
		}
		if (entity == null || __state == 0L || entity.ID == __state)
		{
			return;
		}
		int num = Interlocked.Increment(ref IdClashes);
		if (num > 20)
		{
			return;
		}
		try
		{
			DXEntity dXEntity = DXGame.Current?.GetEntityByID(__state);
			bool flag = Hud.ZXEntityType.IsInstanceOfType(entity);
			if (SimContext.Free)
			{
				// the hint sync: nothing is checksummed; the host's hints settle which unit has the id
				Log.Info(string.Format("Id clash #{0} (hint sync): {1} #{2:X} was already taken by {3} - the game gave it #{4:X}", num, G.ReadableTypeName(entity.GetType()) ?? entity.GetType().Name, __state, (dXEntity == null) ? "?" : (G.ReadableTypeName(dXEntity.GetType()) ?? dXEntity.GetType().Name), entity.ID));
				return;
			}
			Log.Warn(string.Format("Id clash #{0}: {1} #{2:X} was already taken by {3} - the game gave it #{4:X}{5}", num, G.ReadableTypeName(entity.GetType()) ?? entity.GetType().Name, __state, (dXEntity == null) ? "?" : ((G.ReadableTypeName(dXEntity.GetType()) ?? dXEntity.GetType().Name) + (Hud.ZXEntityType.IsInstanceOfType(dXEntity) ? " (a unit)" : "")), entity.ID, (!flag) ? "" : (((uint)(entity.ID >> 32) == SimContext.LoadHi) ? " (a unit; the new id is from the load band, the same on both PCs)" : " (a unit: a desync if it was shared)")));
		}
		catch
		{
		}
	}

	private static void LevelSetup_Postfix()
	{
		Session.LevelSetupDone = true;
		Log.Info("Level setup finished");
	}

	private static void Deserialize_Prefix()
	{
		SimContext.BeginDeserialize();
	}

	private static Exception Deserialize_Finalizer(Exception __exception)
	{
		SimContext.EndDeserialize();
		return __exception;
	}

	/// <summary>A level has been shown: the session starts waiting for it to settle.</summary>
	private static void ShowScene_Postfix()
	{
		try
		{
			Session.Instance?.OnLevelShown();
		}
		catch (Exception e)
		{
			Log.Error("OnLevelShown", e);
		}
	}

	/// <summary>
	/// The player executed a command (a button, then a target). Instead of running it, the HUD's state (command, selection,
	/// target) is captured as a <see cref="HudSnapshot"/> and queued as a lockstep command; every PC runs it at the same
	/// tick. Commands that ask for confirmation run as usual first (the game then calls this again).
	/// </summary>
	/// <param name="__0">True on the first call (the game may still ask for confirmation).</param>
	private static bool HudExecute_Prefix(object __instance, bool __0)
	{
		if (!Replay.Active)
		{
			try
			{
				object cmd = Hud.F_Command.GetValue(__instance);
				Blackbox.Crumb("command " + cmd?.GetType().Name, "HUD command " + ((cmd == null) ? "(none)" : (cmd.GetType().Name + SlotText(cmd))));
			}
			catch
			{
			}
		}
		if (Session.OrdersOnHold)
		{
			Session.OrderHeld("command");
			return false;
		}
		if (!Session.LockstepRunning || Replay.Active)
		{
			return true;
		}
		try
		{
			object value = Hud.F_Command.GetValue(__instance);
			List<DXEntity> list = Hud.SelectedEntities();
			if (value == null || list.Count == 0)
			{
				if (value != null)
				{
					Log.Info("HudExecute not captured: " + value.GetType().Name + SlotText(value) + " with nothing selected");
				}
				return true;
			}
			if (__0 && NeedsConfirmation(value, list))
			{
				Log.Info("HudExecute: " + value.GetType().Name + " asks for confirmation first");
				return true;
			}
			if (__0 && AskDestroy(__instance, value, list))
			{
				return false;
			}
			HudSnapshot hudSnapshot = HudSnapshot.Capture(__instance);
			hudSnapshot.Flag = false;
			byte[] array = hudSnapshot.Serialize();
			double now = Session.Instance.Now;
			bool flag = Hud.IsPlacement(value);
			byte[] array2 = (flag ? Encoding.ASCII.GetBytes(string.Format("B|{0}|{1}|{2}|{3}", hudSnapshot.CommandId, hudSnapshot.Target.Pos, hudSnapshot.Target.Entity, string.Join(",", hudSnapshot.Selection))) : array);
			bool flag2 = MouseHeld();
			// The same placement (or a command with the mouse held) again within 1 s: the game calls execute every frame
			// while the button is held - only the first is sent.
			if (_lastCapture != null && now - _lastCaptureAt < 1000.0 && array2.SequenceEqual(_lastCapture) && (flag || flag2))
			{
				if (!flag)
				{
					_lastCaptureAt = now;
				}
				LocalCommandUiTail(__instance, value);
				return false;
			}
			_lastCapture = array2;
			_lastCaptureAt = now;
			// The order's marker and voice played here already (instant feedback): flag 256 tells the replay not to repeat them.
			if (Feedback.OnCommand(__instance, value, hudSnapshot))
			{
				hudSnapshot.Extra |= 256;
				array = hudSnapshot.Serialize();
			}
			Session.Instance.QueueCommand(CmdKind.HudExecute, array);
			Blackbox.Crumb($"captured {value.GetType().Name}{SlotText(value)} for {list.Count} ({Breadcrumbs.Describe(list[0])}{((list.Count > 1) ? ", ..." : "")}) -> {hudSnapshot.Target.Pos}");
			Log.Debug("Captured HudExecute " + hudSnapshot);
			if (Colonies.On)
			{
				Colonies.LogBuild("captured", value, list);
			}
			if (Hud.SlotOf(value) >= 0)
			{
				Log.Info($"Captured {value.GetType().Name}{SlotText(value)} on {list[0].GetType().Name} -> {hudSnapshot.Target.Pos}");
			}
			LocalCommandUiTail(__instance, value);
		}
		catch (Exception e)
		{
			Log.Error("HudExecute capture failed", e);
			return true;
		}
		return false;
	}

	/// <summary>The left button was down this frame and the last.</summary>
	private static bool MouseHeld()
	{
		try
		{
			DXMouseState current = DXMouseState.Current;
			DXMouseState last = DXMouseState.Last;
			return current != null && last != null && current.Buttons.Contains(DXMouseState.TButton.Left) && last.Buttons.Contains(DXMouseState.TButton.Left);
		}
		catch
		{
			return false;
		}
	}

	/// <summary>The HUD's "repair all" becomes a lockstep command.</summary>
	private static bool RepairAll_Prefix()
	{
		if (Session.OrdersOnHold)
		{
			Session.OrderHeld("repair all");
			return false;
		}
		if (!Session.LockstepRunning || Replay.Active)
		{
			return true;
		}
		try
		{
			Session.Instance.QueueCommand(CmdKind.RepairAll, new byte[0]);
			Log.Info("Captured RepairAll");
		}
		catch (Exception e)
		{
			Log.Error("RepairAll capture failed", e);
			return true;
		}
		return false;
	}

	/// <summary>" (slot N name)" for a build/train command, for the log.</summary>
	private static string SlotText(object cmd)
	{
		int num = Hud.SlotOf(cmd);
		if (num < 0)
		{
			return "";
		}
		string arg = "";
		try
		{
			object obj = cmd.GetType().GetProperty("EntityTemplate")?.GetValue(cmd);
			if (obj != null)
			{
				arg = " " + obj.GetType().GetProperty("Name")?.GetValue(obj);
			}
		}
		catch
		{
		}
		return $" (slot {num}{arg})";
	}

	private static void BonusExecute_Prefix(object __instance, object __0)
	{
		Log.Info($"Bonus creation executing{SlotText(__instance)} by {__0?.GetType().Name}; in simulation: {SimContext.InSim && SimContext.Active}, replay: {Replay.Active}");
	}

	private static Exception BonusExecute_Finalizer(Exception __exception)
	{
		if (__exception != null)
		{
			Log.Error("Bonus creation failed", __exception);
		}
		return __exception;
	}

	/// <summary>Mirrors the game's rule for when a command asks "are you sure" (many targets, or a unique entity).</summary>
	private static bool NeedsConfirmation(object cmd, List<DXEntity> sel)
	{
		if (!(bool)AccessTools.Property(cmd.GetType(), "AlertWhenExecutedWithManyTargets").GetValue(cmd))
		{
			return false;
		}
		DXEntity dXEntity = sel[0];
		int num = DXGame.Current.EntitiesOfType(dXEntity.GetType()).Count();
		object obj = AccessTools.Method(Hud.ZXEntityType, G.OrigMethodName("ZX.Entities.ZXEntity", "method_22")).Invoke(dXEntity, null);
		int num2 = (int)AccessTools.Property(obj.GetType(), "MaxInstances").GetValue(obj);
		if (sel.Count <= 1 || sel.Count != num)
		{
			return num2 == 1;
		}
		return true;
	}

	/// <summary>
	/// Destroying structures always asks first (the game asks only when every building of the type or a unique one is
	/// selected): the game's own yes/no window (Class58.smethod_6, as its confirmation uses), Yes executes the command
	/// again without asking (captured as usual), No leaves the targeting. True if the question is shown.
	/// </summary>
	private static bool AskDestroy(object hud, object cmd, List<DXEntity> sel)
	{
		if (cmd.GetType().FullName != "ZX.Commands.Destroy")
		{
			return false;
		}
		Type structure = G.T("ZX.Entities.Structure");
		if (!sel.Any((DXEntity e) => structure.IsInstanceOfType(e)))
		{
			return false;
		}
		string text = (sel.Count == 1) ? ("Destroy this " + sel[0].Name + "?") : $"Destroy the {sel.Count} selected?";
		Action yes = delegate
		{
			Hud.ExecuteCommand.Invoke(hud, new object[1] { false });
		};
		Action no = delegate
		{
			G.M("Class54::method_59").Invoke(hud, null);
			G.M("Class54::method_56").Invoke(hud, null);
		};
		G.M("Class58::smethod_6").Invoke(null, new object[4] { "Destroy", text, yes, no });
		Blackbox.Crumb("asked to confirm destroying " + Breadcrumbs.Describe(sel[0]) + ((sel.Count > 1) ? $" and {sel.Count - 1} more" : ""));
		return true;
	}

	/// <summary>The HUD's own tail of executing a command, which stays local: leave targeting unless the command is reusable or Shift is held.</summary>
	private static void LocalCommandUiTail(object hud, object cmd)
	{
		Type type = cmd.GetType();
		bool flag = (bool)AccessTools.Property(type, "MultipleUses").GetValue(cmd);
		bool flag2 = (bool)AccessTools.Property(type, "KeepTargetingWhileKeyPressed").GetValue(cmd);
		object value = AccessTools.Property(type, "KeyboardCommand").GetValue(cmd);
		bool flag3 = (bool)G.M("Class36::smethod_11").Invoke(null, new object[1] { value });
		Hud.F_Bool4.SetValue(hud, true);
		if (!flag && (!flag2 || (!flag3 && !DXInputState.Current.IsKeyPressed(DXKeys.Shift))))
		{
			G.M("Class54::method_59").Invoke(hud, null);
			G.M("Class54::method_56").Invoke(hud, null);
		}
	}

	/// <summary>A right click with units selected (move / attack) becomes a lockstep command.</summary>
	private static bool HudRightClick_Prefix(object __instance)
	{
		if (Session.OrdersOnHold)
		{
			Session.OrderHeld("right click");
			return false;
		}
		if (!Session.LockstepRunning || Replay.Active)
		{
			return true;
		}
		try
		{
			if (Hud.F_Command.GetValue(__instance) != null)
			{
				return true;
			}
			if (Hud.SelectedEntities().Count == 0)
			{
				return true;
			}
			HudSnapshot hudSnapshot = HudSnapshot.Capture(__instance);
			if (Feedback.OnRightClick(__instance, hudSnapshot))
			{
				hudSnapshot.Extra |= 256;
			}
			Session.Instance.QueueCommand(CmdKind.HudRightClick, hudSnapshot.Serialize());
			Blackbox.Crumb($"captured an order (right click) -> {hudSnapshot.Target.Pos}, target {hudSnapshot.Target.Entity:X}, for {hudSnapshot.Selection.Length} selected");
			Log.Debug("Captured HudRightClick " + hudSnapshot);
			(AccessTools.Field(Hud.HudType, G.OrigFieldName("Class54", "dxselectorByArea_0")).GetValue(__instance) as DXSelectorByArea)?.Hide();
		}
		catch (Exception e)
		{
			Log.Error("HudRightClick capture failed", e);
			return true;
		}
		return false;
	}

	private static Type _miniMapType;

	/// <summary>OMiniMap.rectangle_0: the level's playable area, which the minimap shows.</summary>
	private static FieldInfo _miniMapArea;

	private static Type _unitType;

	/// <summary>
	/// A right click on the minimap with a unit selected (DXObject.OnMouseDown, which calls OMiniMap.OnMouseRightDown):
	/// the game sends every selected unit to the point the minimap shows - the same Travel order as the HUD's right click
	/// on empty ground (Class54.method_40), but run on the spot. It becomes that lockstep command: a right click with
	/// nothing under the mouse, at that point. The handler returns false (the click goes no further): so does this.
	/// </summary>
	private static bool MiniMapRightClick_Prefix(DXObject __instance, DXMouseState.TButton button, ref bool __result)
	{
		if (button != DXMouseState.TButton.Right || !_miniMapType.IsInstanceOfType(__instance))
		{
			return true;
		}
		if (Session.OrdersOnHold)
		{
			Session.OrderHeld("minimap right click");
			__result = false;
			return false;
		}
		if (!Session.LockstepRunning || Replay.Active)
		{
			return true;
		}
		try
		{
			object hud = Hud.Current();
			List<DXEntity> sel = Hud.SelectedEntities();
			// the game's own rule: only with a unit selected (it does nothing otherwise)
			if (hud == null || sel.Count == 0 || !_unitType.IsInstanceOfType(sel[0]))
			{
				return true;
			}
			// the point as the game takes it
			PointF p = __instance.PixelPointToObjectPoint((PointF)DXMouseState.Current.WindowPosition);
			p = DXHelper_Point.ChangeCoordinates(p, __instance.InnerArea, (RectangleF)(Rectangle)_miniMapArea.GetValue(__instance));
			p = DXWorldGrid.WorldPointFromScenePoint(p);
			HudSnapshot hudSnapshot = HudSnapshot.Capture(hud);
			// the minimap's right click moves the units whatever the HUD is targeting, and never onto an entity
			hudSnapshot.CommandId = -1;
			hudSnapshot.MouseEntity = 0uL;
			hudSnapshot.MousePoint = p;
			hudSnapshot.MouseCell = DXWorldGrid.CellFromPoint(p);
			if (Feedback.OnRightClick(hud, hudSnapshot))
			{
				hudSnapshot.Extra |= 256;
			}
			Session.Instance.QueueCommand(CmdKind.HudRightClick, hudSnapshot.Serialize());
			Blackbox.Crumb($"captured an order (minimap right click) -> {p}, for {hudSnapshot.Selection.Length} selected");
			Log.Debug("Captured a minimap right click " + hudSnapshot);
		}
		catch (Exception e)
		{
			// not run here either: an order on this PC only is a desync
			Log.Error("Minimap right click capture failed - the order is dropped", e);
		}
		__result = false;
		return false;
	}

	/// <summary>Orders that ran outside the simulation in this run (the first ones are logged).</summary>
	private static int _ordersOutside;

	/// <summary>
	/// ZXCommand.method_19 (a command executed on an entity) outside the simulation while the lockstep runs: an input
	/// path that isn't captured - the order runs on this PC only and the games differ from here. Logged with where it
	/// came from (and kept in the black box), so the path can be captured; the order itself is left to run.
	/// </summary>
	private static void OrderOutsideSim_Prefix(object __instance, object __0)
	{
		if (!Session.LockstepRunning || SimContext.InSim || Replay.Active || EndGame.Active)
		{
			return;
		}
		int n = Interlocked.Increment(ref _ordersOutside);
		if (n > 20)
		{
			return;
		}
		string what = __instance.GetType().Name + " on " + Breadcrumbs.Describe(__0);
		Log.Warn($"ORDER OUTSIDE THE LOCKSTEP ({n}): {what} ran on this PC only (an input path that isn't captured) - the games will differ. From: {Trace.SiteOf(14)}");
		Blackbox.Crumb("order outside the lockstep: " + what);
		Session.Instance?.CoopNote("order outside the lockstep: " + what + " (this PC only)");
	}

	/// <summary>HUD side effects that only make sense for the player's own live input are skipped when a command is replayed.</summary>
	private static bool SuppressInReplay_Prefix()
	{
		return !Replay.Active;
	}

	/// <summary>Entering a gated method: one level deeper, gate closed at this level.</summary>
	private static void Gate_Prefix()
	{
		_gateDepth++;
		if (_gateDepth <= 64)
		{
			_gateOpen &= (ulong)(~(1L << _gateDepth - 1));
		}
	}

	/// <summary>Leaving a gated method: leave visual scope if this level opened it.</summary>
	private static Exception Gate_Finalizer(Exception __exception)
	{
		if (_gateDepth > 0)
		{
			if (_gateDepth <= 64)
			{
				ulong num = (ulong)(1L << _gateDepth - 1);
				if ((_gateOpen & num) != 0L)
				{
					SimContext.ExitVisual();
					_gateOpen &= ~num;
				}
			}
			_gateDepth--;
		}
		return __exception;
	}

	/// <summary>
	/// Called by gated methods right after they read VisibleCells[x, y] (inserted by the transpiler). When the cell is
	/// visible to this player, the code that follows (effects, sounds) is presentation: it runs in visual scope until
	/// <see cref="VisibleGateEnd"/>. Returns the value unchanged.
	/// </summary>
	public static bool VisibleGate(bool visible)
	{
		if (!visible || !MP || !SimContext.InSim || _gateDepth <= 0 || _gateDepth > 64)
		{
			return visible;
		}
		ulong num = (ulong)(1L << _gateDepth - 1);
		if ((_gateOpen & num) != 0L)
		{
			return visible;
		}
		SimContext.EnterVisual();
		_gateOpen |= num;
		GatesOpened++;
		return visible;
	}

	/// <summary>Where the "visible" branch ends: leaves visual scope if this level opened it.</summary>
	public static void VisibleGateEnd()
	{
		if (_gateDepth > 0 && _gateDepth <= 64)
		{
			ulong num = (ulong)(1L << _gateDepth - 1);
			if ((_gateOpen & num) != 0L)
			{
				SimContext.ExitVisual();
				_gateOpen &= ~num;
			}
		}
	}

	/// <summary>
	/// Finds "ldsfld VisibleCells ... call bool[,]::Get; brfalse L" and inserts a call to VisibleGate after the read and
	/// a call to VisibleGateEnd at L (the end of the visible branch).
	/// </summary>
	private static IEnumerable<CodeInstruction> VisibleGate_Transpiler(IEnumerable<CodeInstruction> instructions)
	{
		List<CodeInstruction> list = instructions.ToList();
		MethodInfo operand = AccessTools.Method(typeof(Patches), "VisibleGate");
		MethodInfo operand2 = AccessTools.Method(typeof(Patches), "VisibleGateEnd");
		for (int i = 0; i < list.Count; i++)
		{
			if (!(list[i].opcode == OpCodes.Ldsfld) || !object.Equals(list[i].operand, _visibleCells))
			{
				continue;
			}
			int num = -1;
			for (int j = i + 1; j < Math.Min(list.Count, i + 12); j++)
			{
				if ((list[j].opcode == OpCodes.Call || list[j].opcode == OpCodes.Callvirt) && list[j].operand is MethodInfo { Name: "Get" } methodInfo && methodInfo.DeclaringType == typeof(bool[,]))
				{
					num = j;
					break;
				}
			}
			if (num < 0 || num + 1 >= list.Count)
			{
				continue;
			}
			CodeInstruction codeInstruction = list[num + 1];
			if (!(codeInstruction.opcode == OpCodes.Brfalse) && !(codeInstruction.opcode == OpCodes.Brfalse_S))
			{
				continue;
			}
			object operand3 = codeInstruction.operand;
			if (!(operand3 is Label))
			{
				continue;
			}
			Label target = (Label)operand3;
			int num2 = list.FindIndex((CodeInstruction x) => x.labels.Contains(target));
			if (num2 >= 0)
			{
				list.Insert(num + 1, new CodeInstruction(OpCodes.Call, operand));
				if (num2 > num)
				{
					num2++;
				}
				CodeInstruction codeInstruction2 = new CodeInstruction(OpCodes.Call, operand2);
				list[num2].MoveLabelsTo(codeInstruction2);
				list[num2].MoveBlocksTo(codeInstruction2);
				list.Insert(num2, codeInstruction2);
				_gateSites++;
				i = num + 1;
			}
		}
		return list;
	}

	/// <summary>The energy check the game runs every frame while paused is skipped in multiplayer (the driver runs it in ticks).</summary>
	private static bool PausedEnergyCheck_Prefix()
	{
		if (!MP || !SimContext.Active)
		{
			return true;
		}
		PausedEnergyChecksSkipped++;
		return false;
	}

	/// <summary>Every override of a virtual method in the game's types.</summary>
	private static IEnumerable<MethodInfo> Overrides(MethodInfo baseMethod)
	{
		Type[] array;
		try
		{
			array = G.Asm.GetTypes();
		}
		catch (ReflectionTypeLoadException ex)
		{
			array = ex.Types.Where((Type t) => t != null).ToArray();
		}
		Type[] array2 = array;
		foreach (Type type in array2)
		{
			if (type == baseMethod.DeclaringType || !baseMethod.DeclaringType.IsAssignableFrom(type))
			{
				continue;
			}
			MethodInfo[] methods = type.GetMethods(BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
			foreach (MethodInfo methodInfo in methods)
			{
				if (methodInfo.GetBaseDefinition() == baseMethod.GetBaseDefinition() && methodInfo.GetMethodBody() != null)
				{
					yield return methodInfo;
				}
			}
		}
	}

	/// <summary>Replaces reads of the HUD's current command field with <see cref="HudCommandForPlacement"/>.</summary>
	private static IEnumerable<CodeInstruction> PlacementHud_Transpiler(IEnumerable<CodeInstruction> instructions)
	{
		MethodInfo repl = AccessTools.Method(typeof(Patches), "HudCommandForPlacement");
		foreach (CodeInstruction instruction in instructions)
		{
			if (instruction.opcode == OpCodes.Ldfld && object.Equals(instruction.operand, _hudCommand))
			{
				instruction.opcode = OpCodes.Call;
				instruction.operand = repl;
				_placementSites++;
			}
			yield return instruction;
		}
	}

	/// <summary>
	/// What a placement check sees as "the HUD's command": outside a tick (drawing the build preview) the real one; in a
	/// tick the Build command while a build command is running, otherwise none - the same on every PC.
	/// </summary>
	public static object HudCommandForPlacement(object hud)
	{
		if (!MP || !SimContext.InSim || SimContext.InVisual)
		{
			if (hud != null)
			{
				return _hudCommand.GetValue(hud);
			}
			return null;
		}
		PlacementHudReads++;
		if (!Builds.InPlace)
		{
			return null;
		}
		PlacementHudReadsInBuild++;
		return _buildCommandObj ?? (_buildCommandObj = _buildCommand.Invoke(null, null));
	}

	/// <summary>In a tick (or shared-state setup, <see cref="SimSetupScope"/>), "is the player in build mode" is always false.</summary>
	private static bool BuildModeInSim_Prefix(ref bool __result)
	{
		if (!MP || ((!SimContext.InSim || SimContext.InVisual) && SimSetupScope == 0))
		{
			return true;
		}
		__result = false;
		Interlocked.Increment(ref BuildModeReadsInSim);
		return false;
	}

	private static MethodInfo _bParams, _lsEnergyBalance, _bEnableCheck;

	private static PropertyInfo _bNoEnergy;

	private static Type _buildingType;

	private static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, (PropertyInfo disable, PropertyInfo need)> _paramProps = new System.Collections.Concurrent.ConcurrentDictionary<Type, (PropertyInfo, PropertyInfo)>();

	private static int _energyWalkErrors;

	/// <summary>
	/// SystemForBuildings.method_0, the "not enough energy" walk: buildings that need energy, most first, are disabled
	/// while the colony's energy balance is negative. In a session it is redone here:
	/// <list type="bullet">
	/// <item>ties (equal energy needed) go by id - the game's stable sort kept the entity set's order, which depends on
	/// the order entities came and went;</item>
	/// <item>with colonies on, once per colony with that colony's balance and buildings (the game's single walk used
	/// player 0's balance for every colony's buildings).</item>
	/// </list>
	/// </summary>
	private static bool BuildingEnergy_Prefix()
	{
		if (!MP || !Session.LockstepRunning)
		{
			return true;
		}
		try
		{
			if (_bParams == null)
			{
				_buildingType = G.T("ZX.Entities.Building");
				_bParams = G.M("ZX.Entities.ZXEntity::method_22");
				_lsEnergyBalance = G.M("ZX.ZXLevelState::method_30");
				_bEnableCheck = G.M("ZX.Entities.Building::vmethod_17");
				_bNoEnergy = _buildingType.GetProperty("DisabledByNoEnoughEnergy", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
			}
			if (Hud.LevelState() == null)
			{
				return false;
			}
			var all = new List<(DXEntity b, int need, int owner)>();
			foreach (DXEntity e in DXGame.Current.EntitiesOfType(_buildingType))
			{
				if (e == null)
				{
					continue;
				}
				int owner = Colonies.On ? Math.Max(0, Ownership.Of(e)) : 0;
				// the building's parameters are its owner's (mayor and research mods per colony)
				int savedP = Colonies.On ? Ownership.Enter(owner) : 0;
				try
				{
					object prm = _bParams.Invoke(e, null);
					if (prm == null)
					{
						continue;
					}
					var (disable, need) = _paramProps.GetOrAdd(prm.GetType(), t => (t.GetProperty("DisableWithoutEnergy"), t.GetProperty("EnergyNeeded")));
					if ((bool)disable.GetValue(prm))
					{
						all.Add((e, (int)need.GetValue(prm), owner));
					}
				}
				finally
				{
					if (Colonies.On)
					{
						Ownership.Restore(savedP);
					}
				}
			}
			all.Sort((x, y) => x.need != y.need ? y.need.CompareTo(x.need) : x.b.ID.CompareTo(y.b.ID));
			int players = Colonies.On ? Colonies.Players : 1;
			for (int p = 0; p < players; p++)
			{
				int saved = Colonies.On ? Ownership.Enter(p) : 0;
				try
				{
					object ls = Colonies.On ? Colonies.StateOf(p) : Hud.LevelState();
					if (ls == null)
					{
						continue;
					}
					int balance = (int)_lsEnergyBalance.Invoke(ls, null);
					foreach (var (b, need, owner) in all)
					{
						if (owner != p)
						{
							continue;
						}
						if (balance < 0)
						{
							_bNoEnergy.SetValue(b, true);
							balance += need;
						}
						else
						{
							_bNoEnergy.SetValue(b, false);
						}
						_bEnableCheck.Invoke(b, null);
					}
				}
				finally
				{
					if (Colonies.On)
					{
						Ownership.Restore(saved);
					}
				}
			}
			Interlocked.Increment(ref EnergyWalks);
		}
		catch (Exception ex)
		{
			// the game's own walk swallows everything too; logged a few times
			if (Interlocked.Increment(ref _energyWalkErrors) <= 3)
			{
				Log.Warn("Building energy walk: " + (ex.InnerException ?? ex).Message);
			}
		}
		return false;
	}

	/// <summary>Replaces DXWorldGrid.EntitiesAtCell calls with <see cref="SimEntitiesAtCell"/>.</summary>
	private static IEnumerable<CodeInstruction> SimCells_Transpiler(IEnumerable<CodeInstruction> instructions)
	{
		MethodInfo repl = AccessTools.Method(typeof(Patches), "SimEntitiesAtCell");
		int i = 0;
		foreach (CodeInstruction instruction in instructions)
		{
			if (instruction.Calls(_entitiesAtCell))
			{
				instruction.opcode = OpCodes.Call;
				instruction.operand = repl;
				i++;
			}
			yield return instruction;
		}
		Log.Info("Resource cells: EntitiesAtCell call sites replaced: " + i);
	}

	/// <summary>EntitiesAtCell without this PC's private entities (local scenery), while the lockstep runs.</summary>
	public static List<DXEntity> SimEntitiesAtCell(int x, int y, uint mask)
	{
		List<DXEntity> list = DXWorldGrid.EntitiesAtCell(x, y, mask);
		if (list == null || list.Count == 0 || !Session.LockstepRunning)
		{
			return list;
		}
		bool flag = false;
		foreach (DXEntity item in list)
		{
			if (item != null && SimContext.IsPrivate(item.ID))
			{
				flag = true;
				break;
			}
		}
		if (!flag)
		{
			return list;
		}
		List<DXEntity> list2 = new List<DXEntity>(list.Count);
		foreach (DXEntity item2 in list)
		{
			if (item2 != null && !SimContext.IsPrivate(item2.ID))
			{
				list2.Add(item2);
			}
		}
		Interlocked.Increment(ref LocalSceneryIgnored);
		return list2;
	}

	/// <summary>
	/// A building's supply is only recomputed by the simulation (the HUD's tooltips called it at any time). For a command
	/// center it adds the colony state's extra food, energy and workers, and the colony state accessor answers with
	/// this PC's player outside the simulation: a recompute at a session start or a mayor/parameter mod applied there
	/// gave player 1's command center the host's extras on the host and its own on the client (tick-0 desync, food +80 /
	/// energy +20, after every resync). It now always runs as the building's owner.
	/// </summary>
	private static bool SupplyRecompute_Prefix(object __instance, out int __state)
	{
		__state = int.MinValue;
		if (Session.LockstepRunning && !(SimContext.InSim && SimContext.Active))
		{
			SupplyRecomputesSkipped++;
			return false;
		}
		if (Colonies.On && __instance is DXEntity e)
		{
			__state = Ownership.Enter(Math.Max(0, Ownership.Of(e)));
		}
		return true;
	}

	private static void SupplyRecompute_Finalizer(int __state)
	{
		if (__state != int.MinValue)
		{
			Ownership.Restore(__state);
		}
	}

	/// <summary>The order confirmation effect: only for this player's own commands, and not again if instant feedback played it.</summary>
	private static bool SuppressForRemote_Prefix()
	{
		if (Replay.Active)
		{
			if (Replay.IsOwn)
			{
				return !Feedback.Quiet;
			}
			return false;
		}
		return true;
	}

	/// <summary>Unit voices for commands: only for this player's own commands (-1 = no sound).</summary>
	private static bool VoiceForRemote_Prefix(ref int __result)
	{
		if (Replay.Active && (!Replay.IsOwn || Feedback.Quiet))
		{
			__result = -1;
			return false;
		}
		return true;
	}

	/// <summary>DXScene.Render_Iteration (the frame count) becomes <see cref="SimContext.RenderIterationFor"/> in Building methods.</summary>
	private static IEnumerable<CodeInstruction> RenderIteration_Transpiler(IEnumerable<CodeInstruction> instructions)
	{
		MethodInfo repl = AccessTools.Method(typeof(SimContext), "RenderIterationFor");
		foreach (CodeInstruction instruction in instructions)
		{
			if (instruction.Calls(_renderIter))
			{
				instruction.opcode = OpCodes.Call;
				instruction.operand = repl;
			}
			yield return instruction;
		}
	}

	/// <summary>In a tick, "a modal screen is open" is always false (it is one player's UI).</summary>
	public static bool IsInModalForSim()
	{
		if (!SimContext.InSim || !SimContext.Active)
		{
			return DXModalScreen.IsInModal;
		}
		return false;
	}

	private static IEnumerable<CodeInstruction> IsInModal_Transpiler(IEnumerable<CodeInstruction> instructions)
	{
		MethodInfo getter = AccessTools.PropertyGetter(typeof(DXModalScreen), "IsInModal");
		MethodInfo repl = AccessTools.Method(typeof(Patches), "IsInModalForSim");
		int i = 0;
		foreach (CodeInstruction instruction in instructions)
		{
			if (instruction.Calls(getter))
			{
				instruction.operand = repl;
				i++;
			}
			yield return instruction;
		}
		if (i == 0)
		{
			Log.Warn("IsInModal transpiler: no call sites found");
		}
	}
}
