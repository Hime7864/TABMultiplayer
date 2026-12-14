using System;
using System.Globalization;
using System.IO;
using System.Text;
using TABMP.Game;

namespace TABMP;

[Serializable]
/// <summary>
/// Every option of a run. The launcher builds it (from its window, TABMP.ini and the command line, see
/// COMMAND-LINE.txt), passes it to the game process as "key=value" text (<see cref="Serialize"/> /
/// <see cref="Deserialize"/>) and the mod reads <see cref="Current"/>. A recording's header notes the options that
/// change the simulation, so a replay or a joining player can follow them.
/// </summary>
public sealed class Config
{
	/// <summary>The options of this game process.</summary>
	public static Config Current;

	/// <summary>"rebuilt", "woven" or "original" (see <see cref="Embedded"/>). Every co-op player must use the same.</summary>
	public string Engine = "rebuilt";

	public Mode Mode;

	/// <summary>Replay: the recording's folder.</summary>
	public string Recording = "";

	/// <summary>A tag in the log and run folder names, so two copies on one PC don't share files.</summary>
	public string Instance = "";

	/// <summary>--verbose: also hash positions, angles, animation and random draws per tick (trace hashes).</summary>
	public bool Verbose;

	/// <summary>--fields: dump every field of every unit each tick (fields.bin; very slow on big maps).</summary>
	public bool Fields;

	/// <summary>--fields-player: field dump of the player's own units and buildings only.</summary>
	public bool FieldsPlayer;

	/// <summary>--fields-active: like FieldsPlayer plus every entity that moved since the last tick.</summary>
	public bool FieldsActive;

	/// <summary>--detail-window A B: the detail and field dumps only for ticks A to B (-1 = no limit).</summary>
	public long DetailFrom = -1L;

	public long DetailTo = -1L;

	/// <summary>A fast replay runs this many ticks per drawn frame.</summary>
	public int TicksPerFrame = 1;

	/// <summary>--quick-start (testing): 20000 gold, all technologies, 999 of everything else and an early first wave (<see cref="TABMP.Sim.Cheat"/>).</summary>
	public bool QuickStart;

	/// <summary>mc16: the quick start also researches every technology (--no-quick-techs: resources and speed only, to test research).</summary>
	public bool QuickTechs = true;

	/// <summary>Retired A/B: the engine fixes as Harmony patches instead of the engine's hooks.</summary>
	public bool HarmonyEngine;

	/// <summary>--fields-every N: the detail and field dumps only every Nth tick.</summary>
	public int FieldsEvery = 1;

	/// <summary>A replay draws this many frames per tick.</summary>
	public int FramesPerTick = 1;

	/// <summary>A lighter field dump: with --fields-active, entities other than the player's own are dumped one level deep only (set by --fields-every).</summary>
	public bool Lean;

	/// <summary>The most players a game can have (and so the most colonies, <see cref="SeedBook.MaxColonies"/>).</summary>
	public const int MaxPlayers = 8;

	/// <summary>Host: the number of players (2 = the 2-player mode, 3 to <see cref="MaxPlayers"/> = the 3+ player mode, <see cref="TABMP.MP.LockstepHub"/>).</summary>
	public int Players = 2;

	/// <summary>
	/// Host: how many of <see cref="Players"/> the 3+ player game waits for before it starts (0 = all of them): the
	/// launcher's force start sets it to the players who are ready, so the others can join the running game.
	/// </summary>
	public int PartyWaitFor;

	/// <summary>Full diagnostic logging (the launcher's Play turns it off; command-line runs keep it on).</summary>
	public bool Diagnostics = true;

	/// <summary>The name shown to the other players.</summary>
	public string PlayerName = "";

	/// <summary>Teams by colour: this player's colour, an index into <see cref="TABMP.Pings.Colors"/> (0..7), or -1 =
	/// automatic (the host gives the lowest colour nobody picked). Players with the same colour share one colony.</summary>
	public int Color = -1;

	/// <summary>Game options (this player only, presentation): the other players' move markers, building markers, pings, ping sound, build ghosts and the info line.</summary>
	public bool ShowMoveMarkers = true;

	public bool ShowBuildMarkers = true;

	public bool ShowPings = true;

	public bool PingSound = true;

	public bool ShowGhosts = true;

	/// <summary>Show the other co-op players' mouse cursors (in their colour, with their name) on the map and minimap.</summary>
	public bool ShowCursors = true;

	/// <summary>Show the co-op team panel (each player's colonists, army, losses and score); Ctrl+Shift+S toggles it in the game.</summary>
	public bool ShowTeamHud = true;

	/// <summary>Reload the start save or a resync straight from the level instead of through the main menu (<see cref="TABMP.SeamlessReload"/>).</summary>
	public bool SeamlessReload = true;

	/// <summary>A co-op client loads the host's save with a type allow-list (<see cref="TABMP.Net.SaveFilter"/>), so a save can't make it create arbitrary types.</summary>
	public bool SaveFilter = true;

	/// <summary>The game password: the host lets in only players who know it; a joiner proves it (<see cref="TABMP.Net.Secure"/>).</summary>
	public string Password = "";

	/// <summary>Host: ask the router to forward the port while hosting.</summary>
	public bool Upnp;

	/// <summary>Host: what it starts by itself once the game is up: "new" (a new survival game with the New* settings) or "load" (the save HostSave).</summary>
	public string HostGame = "new";

	/// <summary>A game started from the launcher: once a co-op game has ended and the main menu is back, the game closes and the launcher opens again.</summary>
	public bool LauncherAfterGame;

	/// <summary>A new game made by the host: its save name, seed ("" = random), theme, duration and zombie population.</summary>
	public string NewGameName = "";

	public string NewSeed = "";

	/// <summary>Host: the save to load (its name in the game's save folder).</summary>
	public string HostSave = "";

	public int NewTheme = 1;

	public float NewDuration = 1f;

	public float NewPopulation = 1f;

	/// <summary>0.16.0: the new survival map's area, x1 to x2 the vanilla map (--map-scale; see SeedBook.CellsForScale).</summary>
	public double MapScale = 1.0;

	/// <summary>0.19.1: zombies on maps above x1 (ZombieScale): 0 = vanilla density near the colony, thinner further out;
	/// 1 = vanilla's total, spread evenly; 2 = vanilla density everywhere (the game's own behaviour).</summary>
	public int ZombieSpread = 0;

	/// <summary>0.19.1: 0 = the medium/strong/powerful distances stretch with the map's width; 1 = vanilla's distances.</summary>
	public int ZombieTypes = 0;

	/// <summary>0.19.1: 0 = doom villages, giants, mutants and ravens scale with the map's area; 1 = vanilla's counts.</summary>
	public int ZombieExtras = 0;

	/// <summary>0.19.2: test - close the game as soon as the new map is made and its map report written (--quit-after-map; tools\zombie-test.ps1).</summary>
	public bool QuitAfterMap;

	/// <summary>The launcher's map preview: make the new map from the host settings, write its picture to this PNG and
	/// close (--map-preview; no network, see <see cref="TABMP.MP.MapPreview"/>). "" = off.</summary>
	public string MapPreview = "";

	/// <summary>0.19.5: test - no fog of war, the whole map shown (--no-fog; for looking at a map alone, not for co-op).</summary>
	public bool NoFog;

	/// <summary>0.19.6: test - the level's "show the full map" flag, zombies included (--show-full-map; not for co-op).</summary>
	public bool ShowFullMap;

	/// <summary>Multi-colony (branch multicolony, stage 1): the number of colonies on a new map (--colonies; 1 = the game's
	/// own; 2 to SeedBook.MaxColonies (8), one per colour team - the launcher sets the lobby's colour groups: a command
	/// center with its starting units each (MultiColony); 0.22.0: with 3 or more the map grows by colonies / 2, SeedBook.CellsFor).</summary>
	public int Colonies = 1;

	/// <summary>Multi-colony (mc6): even starts - a clearing, forest, stone and iron guaranteed around every colony
	/// (--even-starts).</summary>
	public bool EvenStarts;

	/// <summary>Multi-colony (mc12): the band of zombies between the colonies at this many times its normal density
	/// (--band-density; 0 = none).</summary>
	public double BandDensity = 1.0;

	/// <summary>Multi-colony (mc44), test (A/B): the quiet zones shrink when the colonies are close, as before mc44
	/// (--small-quiet-zones); by default every colony has the game's own.</summary>
	public bool SmallQuietZones;

	/// <summary>Multi-colony (mc13): doom villages, giants, mutants and ravens as the game makes them (scaled on larger
	/// maps), moved away from the colonies; off (--no-colony-extras): none, as before mc13.</summary>
	public bool ColonyExtras = true;

	/// <summary>How long a ping stays on the map (1-30 s).</summary>
	public int PingSeconds = 5;

	/// <summary>The detailed network log (--net-log): every co-op message and command also goes to logs\rpc_&lt;role&gt;.log
	/// (TABMP.Net.NetLog). The last few thousand are kept in memory and dumped on a desync, a crash or a freeze either way.</summary>
	public bool NetLogVerbose;

	/// <summary>Host: saves the co-op game every this many minutes of play (1-30; 0 = off, --autosave), into two save
	/// slots in turn ("&lt;game&gt; (autosave 1)" and "(autosave 2)").</summary>
	public int AutoSaveMinutes = 5;

	/// <summary>Send this player's order markers to the others (--no-order-markers turns it off).</summary>
	public bool OrderMarkers = true;

	/// <summary>Resync by itself after a desync (otherwise only Ctrl+Shift+R does).</summary>
	public bool AutoResync = true;

	/// <summary>The "Test keys": Ctrl+Shift+F11/F12 win/lose, Ctrl+Shift+D/G/O force a desync, and the 0.13.0 map test.</summary>
	public bool EndTest;

	/// <summary>--profile: time each part of every tick (profile.txt).</summary>
	public bool Profile;

	/// <summary>Compiled fast paths instead of reflection for hot engine calls (A/B for --profile).</summary>
	public bool FastPaths = true;

	/// <summary>--watch: runtime watch of the methods that write simulation state (watch.txt).</summary>
	public bool Watch;

	/// <summary>--draw-trace: write every random draw per tick (draws.bin), for the hunt.</summary>
	public bool DrawTrace;

	/// <summary>The drawing waits for each tick to finish (A/B; by default ticks and drawing overlap).</summary>
	public bool SerializeTicks;

	/// <summary>Replay: compare against this other replay instead of the recording.</summary>
	public string Reference = "";

	/// <summary>Replay: run on after the first difference.</summary>
	public bool NoStop;

	/// <summary>Autotest: synthetic mouse activity during the replay, as if a player were there.</summary>
	public bool LiveInput;

	/// <summary>Replay: stop after this many ticks (0 = the whole recording).</summary>
	public long MaxTicks;

	/// <summary>Autotest: how many replays.</summary>
	public int AutoRuns = 3;

	/// <summary>A recording reloads its start state in a new game process (A/B).</summary>
	public bool TwoProcess;

	/// <summary>Internal: the second process of a two-process recording - the run folder to continue.</summary>
	public string Continue = "";

	/// <summary>Load and leave the start state this many times before the real load (A/B).</summary>
	public int Preload;

	/// <summary>The order units are updated in within a tick: "" (the game's), "tiles" (by map tiles, needed for the multi-core simulation) or a test order.</summary>
	public string UpdateOrder = "";

	/// <summary>Test: the order-independent updates (work in progress, <see cref="TABMP.Sim.OrderFree"/>).</summary>
	public bool OrderFree;

	/// <summary>Worker threads for the tile updates (0 = <see cref="AutoThreads"/>).</summary>
	public int Parallel;

	/// <summary>Tile layout: tile size in cells and the K of the K x K colouring (0 = the defaults 16 and 3).</summary>
	public int TileCells;

	public int TileColours;

	/// <summary>Host / record: the multi-core simulation (tiles updated in parallel). Clients and replays follow the recording.</summary>
	public bool MultiCore;

	/// <summary>An order's marker and voice play at the click, not when the order runs a few ticks later. Presentation only.</summary>
	public bool InstantFeedback = true;

	/// <summary>Empty the game's object pools at the start (pooled objects keep state from before). *Forced = given on the command line, so a replay doesn't take the recording's choice.</summary>
	public bool ClearPools = true;

	public bool ClearPoolsForced;

	/// <summary>Compare checksums every N ticks: 10 in a co-op game, 1 in a recording or replay. The host's (or the
	/// recording's) value travels in the start state's header, so every PC hashes the same ticks; a checksuminterval=
	/// option sets this PC's own value instead (<see cref="ChecksumIntervalForced"/>). 0.25.1: every tick before; a
	/// full checksum of a big map costs 2.5-4.5 ms of the 33.3 ms tick.</summary>
	public int ChecksumInterval = 10;

	/// <summary>ChecksumInterval was given in the options: a recording keeps it instead of hashing every tick (a client
	/// and a replay still follow the host's / the recording's value).</summary>
	public bool ChecksumIntervalForced;

	/// <summary>--test-desync N: the joining player's game moves a zombie after tick N (tests the desync report).</summary>
	public int TestDesync = -1;

	/// <summary>0.11.2: after a resync the game resumes by itself 3 s after both players are in.</summary>
	public bool ResyncResume = true;

	/// <summary>0.11.2: the start state's entity capture uses several cores (--serial-capture = one, as before).</summary>
	public bool ParallelCapture = true;

	/// <summary>0.12.0: a desync is repaired in place (only the differing units are sent); the full resync if that fails.</summary>
	public bool Repair = true;

	/// <summary>0.12.4: the physics rebuild makes new bodies for the ones it can't read (they froze in the old space).</summary>
	public bool BodyFix = true;

	/// <summary>0.13.0: a new map's 6 s intro is skipped when the game is hosted or recorded (--no-intro-skip).</summary>
	public bool SkipIntro = true;

	/// <summary>0.13.6: a repair also sends the moving units within 3 tiles of each unit that differs (--no-repair-neighbours).</summary>
	public bool RepairNeighbours = true;

	/// <summary>0.20.0 (issue #3): before the game sets a level up, this PC's id counter moves past the ids the level's saved units carry in this PC's band, so nothing made while loading takes one of them (--no-reserve-load-ids).</summary>
	public bool ReserveLoadIds = true;

	/// <summary>0.20.0 (issue #3): the host puts back a save's lost horde generators (N, S, E, W) when it loads it (--no-restore-generators).</summary>
	public bool RestoreGenerators = true;

	/// <summary>0.20.1 (issue #2, farms): a farm's dropped crops leave the world grid in the tick, and the farms' crop lists
	/// aren't compared or copied between PCs (--no-crop-fix).</summary>
	public bool CropFix = true;

	/// <summary>0.20.1 (issue #2, 3-player game): the game's whole behaviour-node table is made when the mod starts, so
	/// every PC numbers the nodes alike whatever it played before (--no-behaviour-table).</summary>
	public bool BehaviourTable = true;

	/// <summary>0.13.10, Steam build: the physics DLL's integrity check is shown the real TheyAreBillions.exe instead of the launcher (<see cref="SteamPhysicsPath"/>; --no-steam-physics-path).</summary>
	public bool SteamPhysicsPath = true;

	/// <summary>A GOG game and a Steam game may play together (0.14.0; on by default since 0.14.6). --no-crossplay
	/// turns it off for testing: a different game build is then refused, as before 0.14.0.</summary>
	public bool CrossPlay = true;

	/// <summary>0.15.1: the test bot plays this game by itself (--bot; see TABMP.MP.Bot).</summary>
	public bool Bot;

	/// <summary>0.17.0: the physics step's native part runs on a worker thread while the frame draws (--no-async-physics: in place).
	/// The simulation is the same either way.</summary>
	public bool AsyncPhysics = true;

	/// <summary>The bot's average seconds between actions (--bot-interval).</summary>
	public double BotInterval = 3.0;

	/// <summary>The bot only moves soldiers (--bot-moves; the network load test), instead of its mix of actions.</summary>
	public bool BotMoves;

	/// <summary>Use the redesigned TABMP.NetNext lockstep/watermark core for 3+ player games (--netnext).</summary>
	public bool NetNext;

	/// <summary>
	/// 0.26.0: how a co-op game stays together (--sync hints|lockstep, --lockstep). "hints" (the default): every PC runs the
	/// game's own fast, multi-core simulation; the players send only their commands and inputs, and the host sends
	/// movement hints (positions, life, units made and lost) that keep the other games on its course
	/// (<see cref="TABMP.MP.HintSync"/>). "lockstep": the deterministic lockstep (every PC computes the same ticks; about
	/// three times the CPU per tick). The host's choice is the game's. A recording (record/replay) is always lockstep
	/// unless --sync hints is given (then it can't be replayed: --bench uses it to time the free tick).
	/// </summary>
	public string Sync = "hints";

	/// <summary>--sync / --lockstep was given (a recording follows it only then).</summary>
	public bool SyncForced;

	/// <summary>The co-op game uses the hint sync (see <see cref="Sync"/>).</summary>
	public bool Hints => Sync == "hints";

	/// <summary>Test: this game's connections act as a slow link - ms added each way, and up to this many more at random
	/// (--net-lag, --net-jitter; <see cref="TABMP.Net.Peer.LagMs"/>). 0 = off.</summary>
	public int NetLag;

	public int NetJitter;

	/// <summary>Test: at most this many frames a second (--fps-cap; a slower PC). 0 = no cap.</summary>
	public int FpsCap;

	/// <summary>Test: every tick costs this many ms more (--tick-cost; a CPU-bound PC). 0 = off.</summary>
	public int TickCost;

	/// <summary>Test (--bench): load --load-save by itself, measure the game logic for this many seconds and close (0 = off).</summary>
	public int BenchSeconds;

	/// <summary>
	/// Test (--save-as NAME, with --bench and --record): once the loaded game runs, save it under this name with the
	/// game's own save and close, instead of measuring. A save's file is tied to its name (renaming the file breaks it):
	/// this is how a copy under another name is made, e.g. to rebuild a test save the game deleted after a lost game.
	/// </summary>
	public string BenchSaveAs = "";

	/// <summary>Test (--free-draws shared|local): the free simulation's random draws (see SimContext.FreeLocalDraws).</summary>
	public string FreeDraws = "shared";

	/// <summary>Test (--free-id-trace): log every unit's new id in the free simulation with its maker.</summary>
	public bool FreeIdTrace;

	/// <summary>Test (--no-defeat): a fallen command center doesn't end the game (see EndGame.NoDefeat).</summary>
	public bool NoDefeat;

	/// <summary>Test (--free-paths tick|engine): where the free simulation solves its paths (see TABMP.Sim.Paths.FreeInTick).</summary>
	public string FreePaths = "engine";

	/// <summary>Close the game this many minutes after the first co-op game began (--bot-minutes; 0 = never).</summary>
	public double BotMinutes;

	/// <summary>The bot's random seed (--bot-seed; 0 = from the instance name and the clock).</summary>
	public int BotSeed;

	/// <summary>Window size "WxH" and position "X,Y" ("" = the game's own setting).</summary>
	public string Window = "";

	public string WindowPos = "";

	/// <summary>The co-op port (TCP).</summary>
	public int Port = 27077;

	/// <summary>Join: the host's address.</summary>
	public string JoinAddress = "127.0.0.1";

	public int Monitor = -1;

	/// <summary>Replay: move the camera to a random spot every N seconds (the camera must not change the game).</summary>
	public double CameraJitter;

	/// <summary>Replay: follow the recorded camera.</summary>
	public bool CameraFollow = true;

	/// <summary>Test (--affinity): this run's CPU core mask (0 = no pinning). Not saved, so a test's mask never pins a later game.</summary>
	public long Affinity;

	/// <summary>Replay as fast as possible (--slow = 30 ticks/s).</summary>
	public bool Fast = true;

	/// <summary>Replay: close the game at the end.</summary>
	public bool QuitAtEnd = true;

	/// <summary>Replay / client: take the recording's world grid at the start (<see cref="TABMP.Sim.GridSync"/>).</summary>
	public bool GridFix = true;

	/// <summary>Colony stats once per tick instead of every frame (the game's way; frame-dependent, so not deterministic).</summary>
	public bool TickStats = true;

	public bool TickStatsForced;

	/// <summary>Run a between-ticks event's deferred work right after it (A/B).</summary>
	public bool BetweenFlush = true;

	public bool BetweenFlushForced;

	/// <summary>Replay: show the result in a message box at the end.</summary>
	public bool ResultDialog = true;

	/// <summary>The input delay in ticks (a command runs this many ticks after it is given): the automatic delay's start value.</summary>
	public int InputDelay = 2;

	/// <summary>The mod's folder (set by <see cref="Boot"/>).</summary>
	public string ModDir = "";

	/// <summary>The worker thread count: one per logical processor. The threads aren't pinned: Windows spreads them over the cores.</summary>
	public static int AutoThreads => Environment.ProcessorCount;

	/// <summary>True when tick <paramref name="t"/> gets the detail / field dump (--detail-window and --fields-every).</summary>
	public bool InDetailWindow(long t)
	{
		if ((DetailFrom < 0 || t >= DetailFrom) && (DetailTo < 0 || t <= DetailTo))
		{
			if (FieldsEvery > 1)
			{
				return t % FieldsEvery == 0;
			}
			return true;
		}
		return false;
	}

	/// <summary>TABMP.ini in the mod folder.</summary>
	public static string DefaultPath(string modDir)
	{
		return Path.Combine(modDir, "TABMP.ini");
	}

	/// <summary>Whether N is a checksum interval the run files can follow: N must divide 30, the snapshot cadence
	/// (1, 2, 3, 5, 6, 10, 15 or 30). Anything else would leave the 30-tick snapshots and the 300-tick types file out.</summary>
	public static bool ValidChecksumInterval(int n)
	{
		return n > 0 && 30 % n == 0;
	}

	/// <summary>The sync mode from user text: "lockstep" (or "ls"), anything else "hints".</summary>
	public static string NormSync(string v)
	{
		v = (v ?? "").Trim().ToLowerInvariant();
		return (v == "lockstep" || v == "ls" || v == "deterministic") ? "lockstep" : "hints";
	}

	/// <summary>The engine name from user text ("weave" = woven, "orig" = original; anything else = rebuilt).</summary>
	public static string NormEngine(string v)
	{
		v = (v ?? "").Trim().ToLowerInvariant();
		switch (v)
		{
		default:
			return "rebuilt";
		case "woven":
		case "weave":
		case "weaved":
			return "woven";
		case "original":
		case "orig":
		case "embedded":
			return "original";
		}
	}

	/// <summary>Reads TABMP.ini ("key=value"; ";", "#" and "[" lines are ignored).</summary>
	public static Config Load(string path)
	{
		Config config = new Config();
		if (!File.Exists(path))
		{
			return config;
		}
		string[] array = File.ReadAllLines(path);
		for (int i = 0; i < array.Length; i++)
		{
			string text = array[i].Trim();
			if (text.Length != 0 && !text.StartsWith(";") && !text.StartsWith("#") && !text.StartsWith("["))
			{
				int num = text.IndexOf('=');
				if (num > 0)
				{
					config.Set(text.Substring(0, num).Trim().ToLowerInvariant(), text.Substring(num + 1).Trim());
				}
			}
		}
		return config;
	}

	/// <summary>Writes TABMP.ini (only the engine: the launcher keeps the rest in its own settings).</summary>
	public void Save(string path)
	{
		File.WriteAllText(path, "; TABMP (engine rebuild project) settings\r\n; engine = rebuilt | woven | original\r\nengine=" + Engine + "\r\n");
	}

	/// <summary>Sets one option from its key (lower case) and text value; unknown keys are ignored.</summary>
	private void Set(string k, string v)
	{
		// 0.11.2 (added after the source was rebuilt from the binaries; the switch below is the compiler's)
		if (k == "resyncresume") { ResyncResume = v != "0"; return; }
		if (k == "parallelcapture") { ParallelCapture = v != "0"; return; }
		if (k == "repair") { Repair = v != "0"; return; }
		if (k == "bodyfix") { BodyFix = v != "0"; return; }
		if (k == "skipintro") { SkipIntro = v != "0"; return; }
		if (k == "repairneighbours") { RepairNeighbours = v != "0"; return; }
		if (k == "checksuminterval")
		{
			if (int.TryParse(v, out int ci) && ValidChecksumInterval(ci))
			{
				ChecksumInterval = ci;
				ChecksumIntervalForced = true;
			}
			else
			{
				Log.Warn($"checksuminterval={v} ignored: it must divide the 30-tick snapshot cadence (1, 2, 3, 5, 6, 10, 15 or 30); using {ChecksumInterval}");
			}
			return;
		}
		if (k == "reserveloadids") { ReserveLoadIds = v != "0"; return; }
		if (k == "restoregenerators") { RestoreGenerators = v != "0"; return; }
		if (k == "cropfix") { CropFix = v != "0"; return; }
		if (k == "behaviourtable") { BehaviourTable = v != "0"; return; }
		if (k == "steamphysicspath") { SteamPhysicsPath = v != "0"; return; }
		if (k == "crossplay") { CrossPlay = v != "0"; return; }
		if (k == "bot") { Bot = v == "1"; return; }
		if (k == "asyncphysics") { AsyncPhysics = v != "0"; return; }
		if (k == "mapscale") { double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out MapScale); return; }
		if (k == "zombiespread") { int.TryParse(v, out ZombieSpread); return; }
		if (k == "zombietypes") { int.TryParse(v, out ZombieTypes); return; }
		if (k == "zombieextras") { int.TryParse(v, out ZombieExtras); return; }
		if (k == "quitaftermap") { QuitAfterMap = v == "1"; return; }
		if (k == "mappreview") { MapPreview = v; return; }
		if (k == "nofog") { NoFog = v == "1"; return; }
		if (k == "showfullmap") { ShowFullMap = v == "1"; return; }
		if (k == "quicktechs") { QuickTechs = v != "0"; return; }
		if (k == "colonyextras") { ColonyExtras = v != "0"; return; }
		if (k == "banddensity") { double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out BandDensity); return; }
		if (k == "colonies") { int.TryParse(v, out Colonies); return; }
		if (k == "color") { int.TryParse(v, out Color); Color = Color < 0 || Color > 7 ? -1 : Color; return; }
		if (k == "evenstarts") { EvenStarts = v == "1"; return; }
		if (k == "smallquietzones") { SmallQuietZones = v == "1"; return; }
		if (k == "botinterval") { double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out BotInterval); return; }
		if (k == "botmoves") { BotMoves = v == "1"; return; }
		if (k == "netnext") { NetNext = v == "1"; return; }
		if (k == "sync") { Sync = NormSync(v); return; }
		if (k == "syncforced") { SyncForced = v == "1"; return; }
		if (k == "netlag") { int.TryParse(v, out NetLag); return; }
		if (k == "netjitter") { int.TryParse(v, out NetJitter); return; }
		if (k == "fpscap") { int.TryParse(v, out FpsCap); return; }
		if (k == "tickcost") { int.TryParse(v, out TickCost); return; }
		if (k == "benchseconds") { int.TryParse(v, out BenchSeconds); BenchSeconds = Math.Max(0, BenchSeconds); return; }
		if (k == "benchsaveas") { BenchSaveAs = v; return; }
		if (k == "freedraws") { FreeDraws = (v == "local") ? "local" : "shared"; return; }
		if (k == "freeidtrace") { FreeIdTrace = v == "1" || v == "true"; return; }
		if (k == "nodefeat") { NoDefeat = v == "1" || v == "true"; return; }
		if (k == "freepaths") { FreePaths = (v == "tick") ? "tick" : "engine"; return; }
		if (k == "botminutes") { double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out BotMinutes); return; }
		if (k == "botseed") { int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out BotSeed); return; }
		if (k == "showteamhud") { ShowTeamHud = v != "0"; return; }
		if (k == "launcheraftergame") { LauncherAfterGame = v == "1"; return; }
		if (k == "netlog") { NetLogVerbose = v == "1"; return; }
		if (k == "autosave") { int.TryParse(v, out AutoSaveMinutes); AutoSaveMinutes = Math.Max(0, Math.Min(30, AutoSaveMinutes)); return; }
		if (k == "partywaitfor") { int.TryParse(v, out PartyWaitFor); PartyWaitFor = Math.Max(0, Math.Min(MaxPlayers, PartyWaitFor)); return; }
		if (k == null)
		{
			return;
		}
		// The switch on length and first letter is how the C# compiler compiles a string switch (this source was rebuilt from
		// the binaries); the keys added later are the if lines above it.
		switch (k.Length)
		{
		case 6:
			switch (k[0])
			{
			case 'e':
				if (k == "engine")
				{
					Engine = NormEngine(v);
				}
				break;
			case 'w':
				if (k == "window")
				{
					Window = v;
				}
				break;
			case 'f':
				if (k == "fields")
				{
					Fields = v == "1";
				}
				break;
			case 'n':
				if (k == "nostop")
				{
					NoStop = v == "1";
				}
				break;
			case 'm':
				if (k == "moddir")
				{
					ModDir = v;
				}
				break;
			}
			break;
		case 4:
			switch (k[0])
			{
			case 'm':
				if (k == "mode")
				{
					// An unknown mode (the menu mode of older versions) keeps the default.
					if (Enum.TryParse(v, ignoreCase: true, out Mode mode))
					{
						Mode = mode;
					}
				}
				break;
			case 'f':
				if (k == "fast")
				{
					Fast = v != "0";
				}
				break;
			case 'l':
				if (k == "lean")
				{
					Lean = v == "1";
				}
				break;
			case 'p':
				if (k == "port")
				{
					int.TryParse(v, out Port);
				}
				break;
			case 'j':
				if (k == "join")
				{
					JoinAddress = v;
				}
				break;
			case 'u':
				if (k == "upnp")
				{
					Upnp = v == "1";
				}
				break;
			}
			break;
		case 9:
			switch (k[0])
			{
			case 'r':
				if (!(k == "recording"))
				{
					if (k == "reference")
					{
						Reference = v;
					}
				}
				else
				{
					Recording = v;
				}
				break;
			case 'q':
				if (k == "quitatend")
				{
					QuitAtEnd = v != "0";
				}
				break;
			case 't':
				if (!(k == "tickstats"))
				{
					if (k == "tilecells")
					{
						int.TryParse(v, out TileCells);
					}
				}
				else
				{
					TickStats = v != "0";
				}
				break;
			case 'd':
				if (k == "drawtrace")
				{
					DrawTrace = v == "1";
				}
				break;
			case 'w':
				if (k == "windowpos")
				{
					WindowPos = v;
				}
				break;
			case 's':
				if (k == "showpings")
				{
					ShowPings = v != "0";
				}
				break;
			case 'p':
				if (k == "pingsound")
				{
					PingSound = v != "0";
				}
				break;
			case 'f':
				if (k == "fastpaths")
				{
					FastPaths = v == "1";
				}
				break;
			case 'l':
				if (k == "liveinput")
				{
					LiveInput = v == "1";
				}
				break;
			case 'o':
				if (k == "orderfree")
				{
					OrderFree = v == "1";
				}
				break;
			case 'm':
				if (k == "multicore")
				{
					MultiCore = v == "1";
				}
				break;
			case 'b':
			case 'c':
			case 'e':
			case 'g':
			case 'h':
			case 'i':
			case 'j':
			case 'k':
			case 'n':
			case 'u':
			case 'v':
				break;
			}
			break;
		case 8:
			switch (k[6])
			{
			case 'c':
				if (k == "instance")
				{
					Instance = v;
				}
				break;
			case 't':
				if (k == "detailto")
				{
					long.TryParse(v, out DetailTo);
				}
				break;
			case 'r':
				if (k == "password")
				{
					Password = v;
				}
				break;
			case 'm':
				if (!(k == "hostgame"))
				{
					if (k == "newtheme")
					{
						int.TryParse(v, out NewTheme);
					}
				}
				else
				{
					HostGame = v == "load" ? "load" : "new";
				}
				break;
			case 'v':
				if (k == "hostsave")
				{
					HostSave = v;
				}
				break;
			case 'u':
				if (k == "continue")
				{
					Continue = v;
				}
				break;
			case 'k':
				if (k == "maxticks")
				{
					long.TryParse(v, out MaxTicks);
				}
				break;
			case 'e':
				if (k == "parallel")
				{
					int.TryParse(v, out Parallel);
				}
				break;
			case 'd':
			case 'g':
			case 'h':
			case 'j':
			case 'l':
			case 'n':
			case 'o':
			case 'p':
			case 'q':
				break;
			}
			break;
		case 7:
			switch (k[2])
			{
			case 'r':
				if (k == "verbose")
				{
					Verbose = v == "1" || v.ToLowerInvariant() == "true";
				}
				break;
			case 'n':
				if (k == "monitor")
				{
					int.TryParse(v, out Monitor);
				}
				break;
			case 'i':
				if (k == "gridfix")
				{
					GridFix = v != "0";
				}
				break;
			case 'o':
				if (k == "profile")
				{
					Profile = v == "1";
				}
				break;
			case 'd':
				if (k == "endtest")
				{
					EndTest = v == "1";
				}
				break;
			case 'a':
				if (k == "players")
				{
					int.TryParse(v, out Players);
					Players = Math.Max(2, Math.Min(MaxPlayers, Players));
				}
				break;
			case 'w':
				if (k == "newseed")
				{
					NewSeed = v;
				}
				break;
			case 'e':
				if (k == "preload")
				{
					int.TryParse(v, out Preload);
				}
				break;
			}
			break;
		case 12:
			switch (k[6])
			{
			case 'j':
				if (k == "camerajitter")
				{
					double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out CameraJitter);
				}
				break;
			case 'd':
				if (k == "resultdialog")
				{
					ResultDialog = v != "0";
				}
				break;
			case 'n':
				if (k == "betweenflush")
				{
					BetweenFlush = v != "0";
				}
				break;
			case 'p':
				if (k == "fieldsplayer")
				{
					FieldsPlayer = v == "1";
				}
				break;
			case 'a':
				if (!(k == "fieldsactive"))
				{
					if (k == "ordermarkers")
					{
						OrderMarkers = v != "0";
					}
				}
				else
				{
					FieldsActive = v == "1";
				}
				break;
			case 'f':
				if (k == "camerafollow")
				{
					CameraFollow = v != "0";
				}
				break;
			}
			break;
		case 15:
			switch (k[0])
			{
			case 't':
				if (k == "tickstatsforced")
				{
					TickStatsForced = v == "1";
				}
				break;
			case 's':
				if (k == "showmovemarkers")
				{
					ShowMoveMarkers = v != "0";
				}
				break;
			case 'i':
				if (k == "instantfeedback")
				{
					InstantFeedback = v != "0";
				}
				break;
			}
			break;
		case 10:
			switch (k[3])
			{
			case 'a':
				if (!(k == "detailfrom"))
				{
					if (k == "clearpools")
					{
						ClearPools = v == "1";
					}
				}
				else
				{
					long.TryParse(v, out DetailFrom);
				}
				break;
			case 'c':
				if (k == "quickstart")
				{
					QuickStart = v == "1";
				}
				break;
			case 'o':
				if (k == "autoresync")
				{
					AutoResync = v != "0";
				}
				break;
			case 'y':
				if (k == "playername")
				{
					PlayerName = v;
				}
				break;
			case 'w':
				if (k == "showghosts")
				{
					ShowGhosts = v != "0";
				}
				break;
			case 't':
				if (k == "testdesync")
				{
					int.TryParse(v, out TestDesync);
				}
				break;
			case 'e':
				if (k == "savefilter")
				{
					SaveFilter = v != "0";
				}
				break;
			case 'p':
				if (k == "twoprocess")
				{
					TwoProcess = v == "1";
				}
				break;
			case 'u':
				if (k == "inputdelay")
				{
					int.TryParse(v, out InputDelay);
				}
				break;
			}
			break;
		case 13:
			switch (k[0])
			{
			case 't':
				if (k == "ticksperframe")
				{
					int.TryParse(v, out TicksPerFrame);
				}
				break;
			case 'h':
				if (k == "harmonyengine")
				{
					HarmonyEngine = v == "1";
				}
				break;
			case 'n':
				if (k == "newpopulation")
				{
					float.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out NewPopulation);
				}
				break;
			case 'f':
				if (k == "framespertick")
				{
					int.TryParse(v, out FramesPerTick);
				}
				break;
			}
			break;
		case 11:
			switch (k[4])
			{
			case 'd':
				if (k == "fieldsevery")
				{
					int.TryParse(v, out FieldsEvery);
				}
				break;
			case 'n':
				if (k == "diagnostics")
				{
					Diagnostics = v != "0";
				}
				break;
			case 'a':
				if (k == "newgamename")
				{
					NewGameName = v;
				}
				break;
			case 'u':
				if (k == "newduration")
				{
					float.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out NewDuration);
				}
				break;
			case 's':
				if (k == "pingseconds")
				{
					int.TryParse(v, out PingSeconds);
				}
				break;
			case 't':
				if (k == "updateorder")
				{
					UpdateOrder = v ?? "";
				}
				break;
			case 'c':
				if (k == "tilecolours")
				{
					int.TryParse(v, out TileColours);
				}
				else if (k == "showcursors")
				{
					ShowCursors = v != "0";
				}
				break;
			}
			break;
		case 14:
			switch (k[2])
			{
			case 'r':
				if (k == "serializeticks")
				{
					SerializeTicks = v == "1";
				}
				break;
			case 'a':
				if (k == "seamlessreload")
				{
					SeamlessReload = v != "0";
				}
				break;
			}
			break;
		case 16:
			switch (k[0])
			{
			case 's':
				if (k == "showbuildmarkers")
				{
					ShowBuildMarkers = v != "0";
				}
				break;
			case 'c':
				if (k == "clearpoolsforced")
				{
					ClearPoolsForced = v == "1";
				}
				break;
			}
			break;
		case 18:
			if (k == "betweenflushforced")
			{
				BetweenFlushForced = v == "1";
			}
			break;
		case 5:
			if (k == "watch")
			{
				Watch = v == "1";
			}
			break;
		case 17:
			break;
		}
	}

	/// <summary>The options as "key=value" lines, to hand to the game process (the inverse of <see cref="Deserialize"/>).</summary>
	public string Serialize()
	{
		StringBuilder sb = new StringBuilder();
		A("engine", Engine);
		A("mode", Mode);
		A("recording", Recording);
		A("instance", Instance);
		A("verbose", Verbose ? 1 : 0);
		A("window", Window);
		A("monitor", Monitor);
		A("camerajitter", CameraJitter);
		A("fast", Fast ? 1 : 0);
		A("quitatend", QuitAtEnd ? 1 : 0);
		A("resultdialog", ResultDialog ? 1 : 0);
		A("gridfix", GridFix ? 1 : 0);
		A("tickstats", TickStats ? 1 : 0);
		A("tickstatsforced", TickStatsForced ? 1 : 0);
		A("betweenflush", BetweenFlush ? 1 : 0);
		A("betweenflushforced", BetweenFlushForced ? 1 : 0);
		A("fields", Fields ? 1 : 0);
		A("fieldsplayer", FieldsPlayer ? 1 : 0);
		A("fieldsactive", FieldsActive ? 1 : 0);
		A("detailfrom", DetailFrom);
		A("detailto", DetailTo);
		A("ticksperframe", TicksPerFrame);
		A("quickstart", QuickStart ? 1 : 0);
		A("quicktechs", QuickTechs ? 1 : 0);
		A("harmonyengine", HarmonyEngine ? 1 : 0);
		A("fieldsevery", FieldsEvery);
		A("lean", Lean ? 1 : 0);
		A("serializeticks", SerializeTicks ? 1 : 0);
		A("drawtrace", DrawTrace ? 1 : 0);
		A("windowpos", WindowPos);
		A("port", Port);
		A("join", JoinAddress);
		A("watch", Watch ? 1 : 0);
		A("profile", Profile ? 1 : 0);
		A("endtest", EndTest ? 1 : 0);
		A("autoresync", AutoResync ? 1 : 0);
		A("ordermarkers", OrderMarkers ? 1 : 0);
		A("players", Players);
		A("partywaitfor", PartyWaitFor);
		A("diagnostics", Diagnostics ? 1 : 0);
		A("playername", PlayerName);
		A("color", Color);
		A("showmovemarkers", ShowMoveMarkers ? 1 : 0);
		A("showbuildmarkers", ShowBuildMarkers ? 1 : 0);
		A("showghosts", ShowGhosts ? 1 : 0);
		A("testdesync", TestDesync);
		if (ChecksumIntervalForced)
		{
			A("checksuminterval", ChecksumInterval);
		}
		A("resyncresume", ResyncResume ? 1 : 0);
		A("parallelcapture", ParallelCapture ? 1 : 0);
		A("repair", Repair ? 1 : 0);
		A("bodyfix", BodyFix ? 1 : 0);
		A("skipintro", SkipIntro ? 1 : 0);
		A("repairneighbours", RepairNeighbours ? 1 : 0);
		A("reserveloadids", ReserveLoadIds ? 1 : 0);
		A("restoregenerators", RestoreGenerators ? 1 : 0);
		A("cropfix", CropFix ? 1 : 0);
		A("behaviourtable", BehaviourTable ? 1 : 0);
		A("steamphysicspath", SteamPhysicsPath ? 1 : 0);
		A("crossplay", CrossPlay ? 1 : 0);
		A("bot", Bot ? 1 : 0);
		A("asyncphysics", AsyncPhysics ? 1 : 0);
		A("botinterval", BotInterval.ToString(CultureInfo.InvariantCulture));
		A("botmoves", BotMoves ? 1 : 0);
		A("netnext", NetNext ? 1 : 0);
		A("sync", Sync);
		A("syncforced", SyncForced ? 1 : 0);
		A("netlag", NetLag);
		A("netjitter", NetJitter);
		A("fpscap", FpsCap);
		A("tickcost", TickCost);
		A("benchseconds", BenchSeconds);
		A("benchsaveas", BenchSaveAs);
		A("freedraws", FreeDraws);
		A("freeidtrace", FreeIdTrace ? "1" : "0");
		A("nodefeat", NoDefeat ? "1" : "0");
		A("freepaths", FreePaths);
		A("botminutes", BotMinutes.ToString(CultureInfo.InvariantCulture));
		A("botseed", BotSeed);
		A("showpings", ShowPings ? 1 : 0);
		A("showcursors", ShowCursors ? 1 : 0);
		A("showteamhud", ShowTeamHud ? 1 : 0);
		A("seamlessreload", SeamlessReload ? 1 : 0);
		A("savefilter", SaveFilter ? 1 : 0);
		A("password", Password);
		A("upnp", Upnp ? 1 : 0);
		A("hostgame", HostGame);
		A("launcheraftergame", LauncherAfterGame ? 1 : 0);
		A("newgamename", NewGameName);
		A("newseed", NewSeed);
		A("hostsave", HostSave);
		A("newtheme", NewTheme);
		A("newduration", NewDuration.ToString(CultureInfo.InvariantCulture));
		A("newpopulation", NewPopulation.ToString(CultureInfo.InvariantCulture));
		A("mapscale", MapScale.ToString(CultureInfo.InvariantCulture));
		A("zombiespread", ZombieSpread);
		A("zombietypes", ZombieTypes);
		A("zombieextras", ZombieExtras);
		A("quitaftermap", QuitAfterMap ? 1 : 0);
		A("mappreview", MapPreview);
		A("nofog", NoFog ? 1 : 0);
		A("showfullmap", ShowFullMap ? 1 : 0);
		A("colonies", Colonies);
		A("colonyextras", ColonyExtras ? 1 : 0);
		A("banddensity", BandDensity.ToString(CultureInfo.InvariantCulture));
		A("evenstarts", EvenStarts ? 1 : 0);
		A("smallquietzones", SmallQuietZones ? 1 : 0);
		A("pingsound", PingSound ? 1 : 0);
		A("pingseconds", PingSeconds);
		A("netlog", NetLogVerbose ? 1 : 0);
		A("autosave", AutoSaveMinutes);
		A("fastpaths", FastPaths ? 1 : 0);
		A("reference", Reference);
		A("twoprocess", TwoProcess ? 1 : 0);
		A("continue", Continue);
		A("nostop", NoStop ? 1 : 0);
		A("liveinput", LiveInput ? 1 : 0);
		A("maxticks", MaxTicks);
		A("framespertick", FramesPerTick);
		A("preload", Preload);
		A("updateorder", UpdateOrder);
		A("orderfree", OrderFree ? 1 : 0);
		A("parallel", Parallel);
		A("multicore", MultiCore ? 1 : 0);
		A("instantfeedback", InstantFeedback ? 1 : 0);
		A("tilecells", TileCells);
		A("tilecolours", TileColours);
		A("clearpools", ClearPools ? 1 : 0);
		A("clearpoolsforced", ClearPoolsForced ? 1 : 0);
		A("camerafollow", CameraFollow ? 1 : 0);
		A("inputdelay", InputDelay);
		A("moddir", ModDir);
		return sb.ToString();
		void A(string k, object v)
		{
			sb.Append(k).Append('=').Append(Convert.ToString(v, CultureInfo.InvariantCulture))
				.Append('\n');
		}
	}

	/// <summary>Options from <see cref="Serialize"/>'s text.</summary>
	public static Config Deserialize(string s)
	{
		Config config = new Config();
		string[] array = s.Split('\n');
		foreach (string text in array)
		{
			int num = text.IndexOf('=');
			if (num > 0)
			{
				config.Set(text.Substring(0, num), text.Substring(num + 1).Trim());
			}
		}
		return config;
	}

	/// <summary>A short description for logs and recording headers: the mode, engine and every option that isn't the default.</summary>
	public string Describe()
	{
		StringBuilder stringBuilder = new StringBuilder(Mode.ToString().ToLowerInvariant() + " " + Engine);
		if (CameraJitter > 0.0)
		{
			stringBuilder.Append(" camjitter=").Append(CameraJitter.ToString(CultureInfo.InvariantCulture)).Append("s");
		}
		if (Affinity != 0L)
		{
			stringBuilder.Append(" affinity=0x").Append(Affinity.ToString("X"));
		}
		if (!string.IsNullOrEmpty(Window))
		{
			stringBuilder.Append(" window=").Append(Window);
		}
		if (Verbose)
		{
			stringBuilder.Append((!Fields) ? " verbose" : (FieldsActive ? " verbose+activefields" : (FieldsPlayer ? " verbose+playerfields" : " verbose+fields")));
		}
		if (Verbose && (DetailFrom >= 0 || DetailTo >= 0))
		{
			stringBuilder.Append($" window={DetailFrom}..{DetailTo}");
		}
		if (Verbose && FieldsEvery > 1)
		{
			stringBuilder.Append($" every={FieldsEvery}");
		}
		if (TicksPerFrame > 1)
		{
			stringBuilder.Append($" tpf={TicksPerFrame}");
		}
		if (FramesPerTick > 1)
		{
			stringBuilder.Append($" fpt={FramesPerTick}");
		}
		if (Preload > 0)
		{
			stringBuilder.Append($" preload={Preload}");
		}
		if (!string.IsNullOrEmpty(UpdateOrder))
		{
			stringBuilder.Append(" order=" + UpdateOrder);
		}
		if (OrderFree)
		{
			stringBuilder.Append(" orderfree");
		}
		if (Parallel > 1)
		{
			stringBuilder.Append($" parallel={Parallel}");
		}
		if (TileCells > 0 || TileColours > 0)
		{
			stringBuilder.Append($" tiles={((TileCells > 0) ? TileCells : 16)}x{((TileColours > 0) ? TileColours : 3)}");
		}
		if (SerializeTicks)
		{
			stringBuilder.Append(" serialized");
		}
		if (DrawTrace)
		{
			stringBuilder.Append(" drawtrace");
		}
		if (Watch)
		{
			stringBuilder.Append(" watch");
		}
		if (Profile)
		{
			stringBuilder.Append(" profile");
		}
		if (EndTest)
		{
			stringBuilder.Append(" end-test");
		}
		if (NetLogVerbose)
		{
			stringBuilder.Append(" net-log");
		}
		if (Mode == Mode.Host)
		{
			stringBuilder.Append((AutoSaveMinutes > 0) ? $" autosave={AutoSaveMinutes}min" : " autosave=off");
		}
		if (!FastPaths)
		{
			stringBuilder.Append(" no-fast-paths");
		}
		if (LiveInput)
		{
			stringBuilder.Append(" liveinput");
		}
		if (Mode == Mode.Record && TwoProcess)
		{
			stringBuilder.Append(" twoprocess");
		}
		if (Mode == Mode.Host)
		{
			stringBuilder.Append($" port={Port}");
		}
		if (Mode == Mode.Join)
		{
			stringBuilder.Append($" to={JoinAddress}:{Port}");
		}
		if (MaxTicks > 0)
		{
			stringBuilder.Append($" max={MaxTicks}");
		}
		if (ClearPoolsForced)
		{
			stringBuilder.Append(ClearPools ? " clearpools" : " keeppools");
		}
		if (QuickStart && (Mode == Mode.Record || Mode == Mode.Host))
		{
			stringBuilder.Append(" quickstart");
		}
		if (HarmonyEngine)
		{
			stringBuilder.Append(" harmony-engine");
		}
		if (Mode == Mode.Replay && !GridFix)
		{
			stringBuilder.Append(" nogridfix");
		}
		if (!TickStats)
		{
			stringBuilder.Append(" framestats");
		}
		if (!BetweenFlush)
		{
			stringBuilder.Append(" nobetweenflush");
		}
		if (Mode == Mode.Replay && !CameraFollow && CameraJitter <= 0.0)
		{
			stringBuilder.Append(" camerabase");
		}
		return stringBuilder.ToString();
	}
}
