using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using DXVision;
using TABMP.Game;
using TABMP.Net;
using TABMP.Sim;

namespace TABMP.MP;

/// <summary>
/// The multiplayer session: one per game run, owning everything between the game and the lockstep. It is a partial
/// class: this file holds the session itself; Repair.cs (desync repair) and GenTest.cs (map test) add to it.
/// <para>Modes (<see cref="Config.Mode"/>): <b>Host</b> and <b>Join</b> are co-op (2 players over one <see cref="Peer"/>;
/// with 3+ players the host runs a "party" of <see cref="PartyPeer"/>s and <see cref="LockstepHub"/>); <b>Record</b> plays
/// single-player through the lockstep and writes the commands to a run folder; <b>Replay</b> loads a recording and runs
/// it again, comparing every tick's checksum with the recorded ones (the determinism test harness).</para>
/// <para>Life of a co-op game: the host starts or loads a game; when the level is ready it saves it, reloads that save
/// (so its own game starts from exactly what the other player will load) and captures the start state (entity
/// states, grid); the files go to the client (the save can go early, while the host reloads); the client loads them,
/// applies the start state and says Loaded; the host sends Begin and both start the lockstep at tick 0, paused.
/// While running, every tick's checksum is exchanged and compared; at a difference the host repairs in place
/// (Repair.cs) or, failing that, resyncs: the whole start sequence again from the host's current game.</para>
/// <para>Everything here runs on the game thread from <see cref="Pump"/> (every frame) and the lockstep callbacks,
/// except network receives (queued by <see cref="Peer"/>) and a few background sends.</para>
/// </summary>
public sealed partial class Session
{
	/// <summary>One connected player in a 3+ player game (host side): its connection, slot and progress through the start.</summary>
	private sealed class PartyPeer
	{
		public Peer P;

		/// <summary>The player number (1-7) given at the welcome; -1 until then.</summary>
		public int Slot = -1;

		/// <summary>Start progress: welcomed (versions match), start state sent, loaded, and playing in the current game.</summary>
		public bool Welcomed;

		public bool Sent;
		public double SentAt;

		public bool Loaded;

		public bool InGame;

		/// <summary>The connection the save was sent to early (the rest goes to the same connection only).</summary>
		public Peer Early;

		public string Name = "?";

		public string Version = "";

		/// <summary>The colour picked in the lobby (sent in the hello; -1 = automatic).</summary>
		public int Color = -1;

		public double Rtt = -1.0;

		public double LastPing;

		/// <summary>This player's checksums by tick, compared with the host's.</summary>
		public readonly Dictionary<long, ulong> Hashes = new Dictionary<long, ulong>();

		public long Compared;

		public long FirstDesync = -1L;

		public string Label
		{
			get
			{
				if (Slot < 0)
				{
					return "a player";
				}
				return Pings.NameOf(Slot);
			}
		}
	}

	/// <summary>The co-op connection (2-player game): the listener on the host, the outgoing connection on the client.</summary>
	private Peer _peer;

	/// <summary>Versions checked: host - the client's hello was accepted; client - the host welcomed it.</summary>
	private bool _helloDone;

	/// <summary>Client: the host's save is on disk, so it can be loaded.</summary>
	private bool _coopFilesReady;

	/// <summary>Client: the save came early (before the host's reload); the rest of the start state follows separately.</summary>
	private bool _coopEarly;

	/// <summary>Client: the rest of the start state (header with the seed, start.bin, grid.bin) is on disk.</summary>
	private bool _coopRestReady;

	/// <summary>Client: between SyncRest and SyncEnd, i.e. the files arriving are the rest, not a new save.</summary>
	private bool _receivingRest;

	/// <summary>Client: its save is loaded but the rest of the start state hasn't arrived yet; applied when it does.</summary>
	private bool _beginPending;

	/// <summary>Host: the connection the save went to early (if it reconnected since, everything is sent again).</summary>
	private Peer _earlyPeer;
	private double _sentAt;

	// Only after sending the final snapshot. Waiting for connections or opening a custom level is untimed.
	private const double ReadyLimitMs = 180000.0;
	internal string StartError { get; private set; }

	/// <summary>The only file names a client accepts from the host (written into its run folder).</summary>
	private static readonly HashSet<string> StartFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "header.txt", "session.zxsav", "session.zxcheck", "start.bin", "grid.bin" };

	/// <summary>Start handshake: 0 none; host 1 = start state ready, waiting to send it; 2 = sent, waiting for Loaded (client: loaded, waiting for Begin).</summary>
	private int _coopWait;

	/// <summary>The start parameters for <see cref="BeginLockstep"/>: random seed, next entity id and input delay.</summary>
	private ulong _cSeed;

	private long _cNextId;

	private int _cDelay;

	/// <summary>Host state after capture, compared with each applied copy before Begin.</summary>
	private ulong _startDigest;

	/// <summary>Checksums by tick of this game and of the other player's, kept for the last 600 ticks.</summary>
	private readonly Dictionary<long, ulong> _myHashes = new Dictionary<long, ulong>();

	private readonly Dictionary<long, ulong> _theirHashes = new Dictionary<long, ulong>();

	private long _nextHashTrim;

	/// <summary>A partial tick is not a new starting state. Only returning to the launcher is safe.</summary>
	internal string SimulationError { get; private set; }
	private const string SimulationStopped = "Simulation stopped at tick ";
	private string _replayFailure;

	/// <summary>The first tick whose checksums differed, or -1 while in sync.</summary>
	public long CoopFirstDesync = -1L;

	/// <summary>0.13.7: a desync, its dumps and a repair stall both games for a few seconds; round trips and waits measured
	/// then aren't the network, so the automatic input delay ignores them (it went to 400 ms after every repair).</summary>
	private double _autoQuietUntil = -1.0;

	internal bool RepairHolding => _repairR >= 0;

	private bool AutoQuiet => RepairHolding || Now < _autoQuietUntil;

	private bool TimingActive => State == SessionState.Running && Lock != null && !AutoQuiet && DXGame.Current?.Paused == false;

	private void ResetNetworkTiming()
	{
		Driver.ResetPacing();
		_auto?.ResetSamples();
		_autoQuietUntil = Math.Max(_autoQuietUntil, Now);
		_tickRate = Driver.TickRate;
		_waitStart = _rateWindowAt = _peerRate = -1.0;
		_waitEpisodes = _waitIgnored = 0;
	}

	/// <summary>Makes the automatic input delay ignore measurements for the next 4 s.</summary>
	private void QuietAutoDelay()
	{
		ResetNetworkTiming();
		_autoQuietUntil = Math.Max(_autoQuietUntil, Now + 4000.0);
	}

	/// <summary>0.12.0: after a repair, ticks before it aren't compared (their checksums were the out-of-step ones).</summary>
	private long _compareFrom;

	private long _confirmedRepairFrom;

	/// <summary>Ticks whose checksums were compared this game.</summary>
	public long CoopCompared;

	/// <summary>The co-op notes of this game (written to coop.txt in the run folder at the end).</summary>
	private readonly List<string> _coopLog = new List<string>();

	/// <summary>When the last ping was sent, and the last measured round trip (-1 = none yet).</summary>
	private double _lastPing;

	private double _runningSince;
	private const int SilenceLimitMs = 60000;

	// Even a paused game exchanges pings. Do not charge a long map load or a host exit to this timer.
	private void CheckHeartbeat(Peer peer)
	{
		if (State == SessionState.Running && _hostLeftAt < 0 && !EndGame.Active && peer.Connected
			&& Now - _runningSince > SilenceLimitMs && peer.SilentMs > SilenceLimitMs)
		{
			peer.Drop("no messages for 60 seconds");
		}
	}

	private double _rttMs = -1.0;

	/// <summary>The automatic input delay (null for a 3+ player, whose commands go out at once: the host's delay applies).</summary>
	private AutoDelay _auto;

	/// <summary>The lockstep's input delay in ticks (0 without a lockstep).</summary>
	private int LockDelay => Lock?.Delay ?? 0;

	private int LockGaps => Lock?.Gaps ?? 0;

	/// <summary>The last measured round trip to the other player (a 3+ player: the host), -1 = none yet (for the network panel).</summary>
	internal double RoundTripMs => _rttMs;

	/// <summary>The lockstep's input delay in ticks (for the network panel).</summary>
	internal int InputDelayTicks => LockDelay;

	/// <summary>True when the input delay is automatic (for the network panel).</summary>
	internal bool InputDelayAuto => _auto != null;

	/// <summary>The players of this 3+ game and their last round trip, slowest first (at most 7; for the network panel).</summary>
	internal List<(string name, double ms)> PartyRoundTrips()
	{
		List<(string name, double ms)> list = new List<(string name, double ms)>();
		foreach (PartyPeer p in InGame)
		{
			if (p.Rtt >= 0.0)
			{
				list.Add((PlayerNameOf(p.Slot) ?? p.Label, p.Rtt));
			}
		}
		list.Sort((a, b) => b.ms.CompareTo(a.ms));
		if (list.Count > 7)
		{
			list.RemoveRange(7, list.Count - 7);
		}
		return list;
	}

	/// <summary>Adjusts the local commit horizon; in a party the host sets the shared horizon.</summary>
	private void AutoDelayAdjust(double roundTrip, int player = 0)
	{
		int delay = LockDelay;
		int d = _auto.OnRoundTrip(roundTrip, Now, player);
		if (d != delay)
		{
			Lock.SetDelay(d);
			int ignored = _auto.TakeIgnoredWaits();
			Log.Info($"Input delay (auto): {delay} -> {d} ticks ({(double)d * Driver.TickMs:0} ms); round trip {roundTrip:0} ms, 90th percentile {_auto.P90:0} ms" + ((_auto.Bonus > 0) ? $", +{_auto.Bonus} for waits on this player's commands" : "") + ((ignored > 0) ? $", {ignored} waits ignored as CPU (a slow PC, not the link)" : ""));
		}
	}

	/// <summary>Updates this PC's tick rate (ticks a second, measured only while it isn't waiting for the other player, so
	/// a wait doesn't make it look slow) and the other player's, for telling a slow PC from a slow link.</summary>
	private void TrackTickRate()
	{
		if (State != SessionState.Running || Lock == null || DXGame.Current == null || DXGame.Current.Paused || !InLevel() || AutoQuiet)
		{
			_rateWindowAt = -1.0;   // a pause or a repair: start the window over
			_rateMs = 0.0;
			_rateTicks = 0L;
			return;
		}
		double now = Now;
		long ticks = Lock.NextTick;
		if (_rateWindowAt < 0.0)
		{
			_rateWindowAt = now;
			_rateLastAt = now;
			_rateLastTick = ticks;
			_rateMs = 0.0;
			_rateTicks = 0L;
			return;
		}
		double dt = now - _rateLastAt;
		_rateLastAt = now;
		if (!Driver.Stalled)
		{
			_rateMs += dt;
			_rateTicks += ticks - _rateLastTick;
		}
		_rateLastTick = ticks;
		if (now - _rateWindowAt >= 1000.0)
		{
			// A window that was mostly waiting says nothing about this PC's speed: keep the last good value.
			if (_rateMs >= 500.0)
			{
				_tickRate = (double)_rateTicks * 1000.0 / _rateMs;
			}
			_rateWindowAt = now;
			_rateTicks = 0L;
			_rateMs = 0.0;
		}
	}

	/// <summary>True when the other player's last reported tick rate (under 2 s old) says it was running slow.</summary>
	private bool PartnerSlow => _peerRate >= 0.0 && Now - _peerRateAt < 2000.0 && _peerRate < AutoDelay.SlowTicks;

	/// <summary>Times this game waited for the other player's input since the last ping (reported to the other player).</summary>
	private int _waitEpisodes;

	/// <summary>Waits left out because this PC or the other was slow (CPU, not the link), reported with the ping for the log.</summary>
	private int _waitIgnored;

	/// <summary>When the current wait for the other player started (-1 = not waiting).</summary>
	private double _waitStart = -1.0;

	/// <summary>This PC's tick rate over the last second, measured only while it wasn't waiting for the other player (so a
	/// wait doesn't make it look slow). The game's tick rate until the first window is in.</summary>
	private double _tickRate = Driver.TickRate;

	private double _rateWindowAt = -1.0;

	private double _rateLastAt;

	private long _rateLastTick;

	private long _rateTicks;

	private double _rateMs;

	/// <summary>The other player's tick rate as last reported (-1 = none yet), and when.</summary>
	private double _peerRate = -1.0;

	private double _peerRateAt = -1.0;

	private string _peerVersion = "";

	/// <summary>Frames in which the game couldn't run a tick for lack of the other player's input.</summary>
	private long _coopStalls;

	/// <summary>UPnP port mapping started (once per process), and its result shown.</summary>
	private static bool _upnpStarted;

	private bool _upnpAnnounced;

	/// <summary>The co-op network couldn't start (host: the listen port is in use): hosting waits and tries again.</summary>
	private bool _coopNetFailed;

	/// <summary>When the host tries the network start again (Now, ms).</summary>
	private double _coopNetRetryAt = -1.0;

	/// <summary>Client: the last handshake error shown (each is shown once).</summary>
	private string _lastAuthError;

	/// <summary>Client: hello sent on this connection.</summary>
	private bool _sentHello;

	private bool _announcedConnect;

	/// <summary>Frames the host has been out of the level while a start is pending (it gives up after 60).</summary>
	private int _coopOutFrames;

	/// <summary>Client: when to repeat the "return to the main menu to join" hint.</summary>
	private double _nextMenuHint;

	/// <summary>Host: when to start the full resync after a desync (0 = none planned).</summary>
	private double _resyncAt;

	/// <summary>Key states in the previous frame (Ctrl+Shift+R and the test keys D, G, O), to react to presses only.</summary>
	private bool _resyncKey;

	private bool _testKeyD, _testKeyG, _testKeyO, _testKeyH;

	/// <summary>0.20.0: the game is closing (<see cref="Shutdown"/>).</summary>
	private bool _closing;

	/// <summary>The shutdown already ran (the launcher path and the process-exit handler both call it).</summary>
	private bool _shutdownDone;

	/// <summary>A desync test to run after the next tick: 1 move a zombie, 2 add wood, 3 a local move order.</summary>
	private int _testNudge;

	/// <summary>--test-desync: its nudge was made (at the first checksummed tick at or after its tick), once a session.</summary>
	private bool _testDesyncDone;

	/// <summary>After a resync: when the game unpauses by itself, and the countdown second last shown.</summary>
	private double _autoResumeAt;

	private int _autoResumeShown;

	/// <summary>0.11.2: resync timing (Stopwatch from the desync's detection or the resync's start).</summary>
	/// <summary>Time since the desync, for the resync/repair log lines (<see cref="ResyncT"/>).</summary>
	private readonly Stopwatch _resyncClock = new Stopwatch();

	private string ResyncT => _resyncClock.IsRunning ? $" [resync +{_resyncClock.Elapsed.TotalSeconds:F1} s]" : "";

	/// <summary>Client: the start state coming is a resync (the client is in a level and loads it by itself).</summary>
	private bool _incomingResync;

	/// <summary>Full resyncs this session.</summary>
	public int Resyncs;

	private const int DumpLag = 20;   // 0.11.5: was 45 (the detection takes a few ticks); the resync waits for the dump

	/// <summary>How long a resync waits for the desync report's dumps.</summary>
	private const double ReportWaitMs = 8000.0;

	/// <summary>Desync report message kinds: 1 the checksum snapshot (positions) at the desync tick, 2 the field dump.</summary>
	private const byte DumpSnap = 1;

	private const byte DumpDeep = 2;

	/// <summary>The tick at whose end the desync report's field dump is taken (-1 = none).</summary>
	private long _dumpTick = -1L;

	/// <summary>The tick the desync report is about.</summary>
	private long _desyncTick = -1L;

	/// <summary>The desync report's material: both games' snapshots of the desync tick and field dumps (with their ticks).</summary>
	private byte[] _mySnapD;

	private byte[] _theirSnapD;

	private Dictionary<ulong, string> _myDeep;

	private byte[] _theirDeep;

	private long _theirDeepTick = -1L;

	private long _theirSnapTick = -1L;

	/// <summary>The desync report has been written (or will come from a repair).</summary>
	private bool _reportDone;

	private long _myDeepTick = -1L;

	/// <summary>0.20.1, 3+ player game (host): the player the desync report compares with (slot, -1 = none) and their name.</summary>
	private int _reportSlot = -1;

	private string _reportWho = "the other player";

	/// <summary>Host setup: the theme list was written to the log once.</summary>
	private bool _infoWritten;

	/// <summary>Host setup: the automatic new game was started, and frames waited for the menu to settle before it.</summary>
	private bool _autoDone;

	private int _autoSettle;

	/// <summary>A co-op game started from the launcher has ended (not for a resync): the launcher opens again once the
	/// main menu has settled (<see cref="BackToLauncherPump"/>), with the frames it has been steady so far.</summary>
	private bool _launcherDue;

	private int _launcherSettle;

	/// <summary>The map the host is about to start, cached for the status server's answer.</summary>
	private SeedEntry _lobbyMap;

	private double _lobbyMapAt = -1.0;

	/// <summary>Host of a 3+ player game: the listener accepting players.</summary>
	private PeerListener _pl;

	/// <summary>Player names by slot.</summary>
	private readonly Dictionary<int, string> _names = new Dictionary<int, string>();

	/// <summary>Host: the colours the other players picked in the lobby (their hellos), by slot (-1 = automatic).</summary>
	private readonly Dictionary<int, int> _wantColors = new Dictionary<int, int>();

	/// <summary>Host of a 3+ player game: the connected players.</summary>
	private readonly List<PartyPeer> _pp = new List<PartyPeer>();

	/// <summary>The slots in the current game, in order.</summary>
	private int[] _roster = new int[2] { 0, 1 };

	/// <summary>Client: the host runs a 3+ player game, and this player's slot in it.</summary>
	private bool _clientParty;

	private int _slot = 1;

	/// <summary>Host of a 3+ player game: the start key's state in the previous frame.</summary>
	private bool _startKey;

	/// <summary>When the status server's text was last refreshed.</summary>
	private double _statusAt;

	/// <summary>The game exe's MD5, computed once for the recording header.</summary>
	private static string _gameMd5;

	/// <summary>The current session (null when the mod runs without one: the plain game).</summary>
	public static Session Instance;

	/// <summary>Set by the game patches: the level has finished setting up, and the main menu has been shown.</summary>
	public static volatile bool LevelSetupDone;

	public static volatile bool MenuShown;

	/// <summary>The session's settings (from the launcher's command line; some are adjusted from the recording or host).</summary>
	public readonly Config Cfg;

	/// <summary>The status line on the overlay.</summary>
	public string Status = "";

	/// <summary>True while applying the other player's pause, so the pause patch doesn't send it back.</summary>
	public bool ApplyingRemotePause;

	private readonly Stopwatch _clock = Stopwatch.StartNew();

	/// <summary>Writes this game's recording (commands, checksums) to <see cref="_runDir"/>.</summary>
	private RunWriter _w;

	/// <summary>This game's run folder (the recording, logs and reports).</summary>
	private string _runDir;

	/// <summary>Sequence number for between-ticks commands.</summary>
	private uint _betweenSeq;

	/// <summary>The level was shown; waiting for it to be ready (entities settled) before starting.</summary>
	private bool _levelShownPending;

	/// <summary>A save load requested by the session is under way (so the level that appears is the session's).</summary>
	private bool _expectingLoad;

	/// <summary>The start state being made is for a resync (and the start that follows, <see cref="_startIsResync"/>).</summary>
	private bool _resync;

	private bool _startIsResync;

	/// <summary>Frames since the level was shown.</summary>
	private int _framesSinceShown;

	/// <summary>Replay / client: the recording (or received start state) folder being loaded.</summary>
	private string _recDir;

	/// <summary>The recording's header (key=value).</summary>
	private Dictionary<string, string> _ref;

	/// <summary>Replay: the recording has trace hashes to compare too.</summary>
	private bool _traceCmp;

	/// <summary>Replay: the first tick whose private (non-hashed) state differed.</summary>
	private long _firstPrivDiff = -1L;

	/// <summary>Replay: the recording's checksums, trace hashes, snapshots and commands by tick.</summary>
	private Dictionary<long, RunFiles.HashRow> _refHashes;

	private Dictionary<long, ulong> _refTraces;

	private Dictionary<long, byte[]> _refSnaps;

	private Dictionary<long, List<NetCommand>[]> _refCmds;

	/// <summary>The last tick run.</summary>
	private long _lastTick = -1L;

	/// <summary>Replay: the first tick whose checksum (or trace hash) differed from the recording.</summary>
	private long _firstDiff = -1L;

	private long _firstTraceDiff = -1L;

	/// <summary>Replay: the tick to stop at (the recording's end, or --stop-at).</summary>
	private long _stopAt = long.MaxValue;

	/// <summary>Replay: ticks compared with the recording.</summary>
	private long _compared;

	/// <summary>Replay: the last between-ticks point (tick, phase) whose recorded events have run.</summary>
	private long _betweenDone = -1L;

	private int _betweenPhaseDone;

	/// <summary>Replay: snapshot diffs written (limited).</summary>
	private int _snapReports;

	/// <summary>The recording's (or host's) save load has been started.</summary>
	private bool _replayLoadStarted;

	/// <summary>The session report written at the end.</summary>
	private readonly StringBuilder _report = new StringBuilder();

	/// <summary>Replay: random camera moves (fixed seed, so a replay's camera is the same every time) - to test that the view doesn't change the simulation.</summary>
	private double _nextCamera;

	private readonly Random _camRng = new Random(1234);

	/// <summary>Replay camera jitter: the last position set (to see if something moved it) and moves made.</summary>
	private RectangleF? _camSet;

	private int _camMoves;

	/// <summary>For the speed figures in the report: ticks and time when the lockstep began.</summary>
	private long _ticksAtStart;

	private double _startedAt;

	/// <summary>The game's "changing scene" flag (a load in progress).</summary>
	private static FieldInfo _changingScene;

	/// <summary>Level readiness: the entity count in the previous frame and how many frames it has been stable.</summary>
	private int _lastEntityCount;

	private int _stableFrames;

	/// <summary>Class54.bool_8: the HUD's "intro running" flag.</summary>
	private static FieldInfo _introFlag;

	/// <summary>The checksum right after loading the start state (compared with the host's).</summary>
	private ulong _loadHash;

	/// <summary>A census of the loaded entities (hash and text), for the log.</summary>
	private ulong _census;

	private string _censusText = "";

	/// <summary>The next entity id right after the load.</summary>
	private long _loadIds;

	/// <summary>Load watchdog: when the load was requested, retries so far, and preloads still to wait for.</summary>
	private int _preloadsLeft;

	private double _loadRequestedAt = -1.0;

	private int _loadRetries;

	/// <summary>What was done with the grid of the start state (for the log).</summary>
	private string _gridLoaded = "";

	/// <summary>A save to load once the game is back in the main menu (<see cref="PumpPendingLoad"/>).</summary>
	private string _pendingLoad;

	/// <summary>Pending load: frames the main menu has been steady, when the wait started, and when it was last logged.</summary>
	private int _menuFrames;

	private double _pendingSince = -1.0;

	private double _pendingLastLog;

	/// <summary>Graphics-device health: last log, rendering errors seen, when waiting for it started, last attempt to wake it.</summary>
	private double _gpuLastLog;

	private long _renderErrPrev;

	private double _renderErrAt;

	private double _gpuWaitSince = -1.0;

	private double _gpuLastKick;

	/// <summary>The last result of <see cref="RenderHealthy"/>.</summary>
	private bool _renderOk = true;

	// DXPlatform schedules Paint only from Application.Idle. If another window message
	// consumes the pending repaint, WinForms can sleep in GetMessage indefinitely while
	// the network threads continue to receive. Keep that UI message loop alive in co-op.
	private System.Windows.Forms.Timer _framePulse;

	private void StartFramePulse()
	{
		Form window = MainForm();
		if (window == null) return;
		_framePulse = new System.Windows.Forms.Timer { Interval = 100 };
		_framePulse.Tick += delegate
		{
			if (Stopwatch.GetTimestamp() - Diag.LastBeat >= Stopwatch.Frequency / 10 &&
				window.IsHandleCreated && window.Enabled && window.Visible && window.WindowState != FormWindowState.Minimized)
				window.Invalidate();
		};
		_framePulse.Start();
	}

	/// <summary>The level whose intro is being skipped, and frames waited.</summary>
	private string _waitIntroFor;

	private int _waitIntroFrames;

	/// <summary>This load is a seamless reload (the level isn't torn down visibly).</summary>
	private bool _seamless;

	/// <summary>Update order and tile settings given on the command line (they override the recording's).</summary>
	private string _orderExplicit = "";

	private int _tileCellsExplicit;

	private int _tileColoursExplicit;

	/// <summary>Replay: the recording's camera positions and colony numbers by tick.</summary>
	private Dictionary<long, float[]> _refCamera;

	private Dictionary<long, long[]> _refGlobals;

	/// <summary>Replay: camera-follow progress (last tick, moves followed, moves overridden).</summary>
	private long _camTickDone = -1L;

	private int _camFollowed;

	private int _camOverridden;

	/// <summary>Frames waited for the other player (for the overlay).</summary>
	public long StallFramesCoop => _coopStalls;

	/// <summary>"HOST" or "CLIENT" (for the log).</summary>
	public string CoopRole
	{
		get
		{
			if (!HostMode)
			{
				return "CLIENT";
			}
			return "HOST";
		}
	}

	/// <summary>The player name from the config, or the computer name.</summary>
	public string MyName
	{
		get
		{
			if (!string.IsNullOrWhiteSpace(Cfg.PlayerName))
			{
				return Cfg.PlayerName.Trim();
			}
			return Environment.MachineName;
		}
	}

	/// <summary>A 3+ player game (host: from the config; client: told at the welcome).</summary>
	public bool Party
	{
		get
		{
			if (!HostMode)
			{
				if (IsClient)
				{
					return _clientParty;
				}
				return false;
			}
			return Cfg.Players >= 3;
		}
	}

	/// <summary>Players in the game: 2, or the 3+ player game's roster.</summary>
	public int PlayerCount
	{
		get
		{
			if (!Party)
			{
				return 2;
			}
			return Lock?.Players.Length ?? _roster.Length;
		}
	}

	/// <summary>
	/// The connections a 3+ host waits for before it starts: <see cref="Config.PartyWaitFor"/> when the launcher forced a
	/// start with the ready players, else the whole party (<see cref="Config.Players"/> - 1).
	/// </summary>
	private int PartyWaitTarget
	{
		get
		{
			int all = Cfg.Players - 1;
			return Cfg.PartyWaitFor > 0 ? Math.Min(Cfg.PartyWaitFor, all) : all;
		}
	}

	/// <summary>The connected players taking part in the current game.</summary>
	private IEnumerable<PartyPeer> InGame => _pp.Where((PartyPeer p) => p.InGame && p.P.Connected);

	/// <summary>True while a session's lockstep is running (the commands go through it).</summary>
	public static bool LockstepRunning
	{
		get
		{
			if (Instance != null && Instance.State == SessionState.Running)
			{
				return Instance.Lock != null;
			}
			return false;
		}
	}

	/// <summary>
	/// 0.19.9: true while a co-op game is between lockstep sessions - its start state saved or being loaded, or a resync
	/// under way - with the other player still connected. The player's orders are held then: run by the game as in single
	/// player, they changed this PC's game only (units moving, gold spent) and the next ticks desynced. Seen online, where
	/// the start and every resync take long enough for the players to start giving orders.
	/// </summary>
	public static bool OrdersOnHold
	{
		get
		{
			Session s = Instance;
			if (s == null || !s.Coop || s.Replaying || Replay.Active || SimContext.InSim)
			{
				return false;
			}
			if (s.State == SessionState.Running && s.Lock != null)
			{
				return false;
			}
			if (s.State == SessionState.Saving || s.State == SessionState.Loading)
			{
				return true;
			}
			return s.SimulationError != null || ((s._hintResync || s.PartnerConnected) && InLevel());
		}
	}

	/// <summary>0.19.9: the other player (or any player of a party) is connected.</summary>
	private bool PartnerConnected
	{
		get
		{
			if (_peer != null && _peer.Connected)
			{
				return true;
			}
			foreach (PartyPeer item in _pp)
			{
				if (item?.P != null && item.P.Connected)
				{
					return true;
				}
			}
			return false;
		}
	}

	private static DateTime _holdNoticeAt;

	/// <summary>0.19.9: called when an order is held (see <see cref="OrdersOnHold"/>): logs it and tells the player, at most every 3 s.</summary>
	public static void OrderHeld(string what)
	{
		HeldOrders++;
		if (DateTime.UtcNow < _holdNoticeAt)
		{
			return;
		}
		_holdNoticeAt = DateTime.UtcNow.AddSeconds(3.0);
		Log.Info("Order held (" + what + "): the co-op game isn't running yet - orders work once both games are in step");
		Instance?.ShowNotice("Please wait - orders work once both games are in step", 3000);
	}

	/// <summary>0.19.9: orders held so far this run (for the log).</summary>
	public static int HeldOrders;

	/// <summary>True when this game's state is the authority (host, record or replay): everything but a client.</summary>
	public bool IsHost => Cfg.Mode != Mode.Join;

	/// <summary>This player's number: 0 host, 1 client of a 2-player game, the slot in a 3+ player game.</summary>
	public int Me
	{
		get
		{
			if (!IsClient)
			{
				return 0;
			}
			if (!_clientParty)
			{
				return 1;
			}
			return _slot;
		}
	}

	/// <summary>This player's colony (teams: <see cref="ColonyMap"/>).</summary>
	public int MyColony => ColonyMap.ColonyOf(Me);

	/// <summary>The commands are written to a recording (record mode, and the host of a co-op game).</summary>
	public bool Recording
	{
		get
		{
			if (Cfg.Mode != Mode.Record)
			{
				return Cfg.Mode == Mode.Host;
			}
			return true;
		}
	}

	/// <summary>Co-op host.</summary>
	public bool HostMode => Cfg.Mode == Mode.Host;

	/// <summary>Co-op client (the joining player).</summary>
	public bool IsClient => Cfg.Mode == Mode.Join;

	/// <summary>A co-op game (host or client).</summary>
	public bool Coop
	{
		get
		{
			if (!HostMode)
			{
				return IsClient;
			}
			return true;
		}
	}

	/// <summary>Replaying a recording.</summary>
	public bool Replaying => Cfg.Mode == Mode.Replay;

	/// <summary>Replay with --fast: ticks run as fast as possible instead of at game speed.</summary>
	public bool Unpaced
	{
		get
		{
			if (Replaying)
			{
				return Cfg.Fast;
			}
			return false;
		}
	}

	/// <summary>Where the session is: idle, saving or loading a start state, running, finished.</summary>
	public SessionState State { get; private set; }

	/// <summary>The running lockstep (null outside a game).</summary>
	public ILockstep Lock { get; private set; }

	/// <summary>Milliseconds since the session started (monotonic).</summary>
	public double Now => _clock.Elapsed.TotalMilliseconds;

	/// <summary>Replay: the camera follows the recorded camera (unless random camera moves are on).</summary>
	private bool CameraFollow
	{
		get
		{
			if (Cfg.CameraFollow && Cfg.CameraJitter <= 0.0 && _refCamera != null)
			{
				return _refCamera.Count > 0;
			}
			return false;
		}
	}

	/// <summary>A player name cut to 24 characters.</summary>
	private static string PlayerName(string s)
	{
		if (s.Length <= 24)
		{
			return s;
		}
		return s.Substring(0, 24);
	}

	/// <summary>
	/// Starts the network: the password, UPnP and the status server on the host; then the listener (host) or the
	/// connection (client), or the party listener for 3+ players. The input delay is at least 3 ticks in co-op.
	/// </summary>
	private void CoopInit()
	{
		// test: a slow link (simulated lag on this game's connections)
		Peer.LagMs = Math.Max(0, Cfg.NetLag);
		Peer.JitterMs = Math.Max(0, Cfg.NetJitter);
		if (Peer.LagMs > 0 || Peer.JitterMs > 0)
		{
			Peer.FineTimer();
			Log.Info($"TEST: simulated network lag {Peer.LagMs} ms each way + up to {Peer.JitterMs} ms jitter");
		}
		// the launcher's map preview makes the map and closes: no network
		if (!string.IsNullOrEmpty(Cfg.MapPreview))
		{
			Status = "Making a map preview";
			Log.Info("Map preview: no network (the map is made, pictured and the game closes)");
			return;
		}
		_coopNetFailed = false;
		Secure.Password = Cfg.Password ?? "";
		if (HostMode && Cfg.Upnp && !_upnpStarted)
		{
			_upnpStarted = true;
			Upnp.OpenAsync(Cfg.Port);
		}
		if (HostMode)
		{
			StatusServer.Start(Cfg.Port);
		}
		if (HostMode && Cfg.Players >= 3)
		{
			PartyInit();
			return;
		}
		if (Cfg.InputDelay < 3)
		{
			Cfg.InputDelay = 3;
		}
		_coopNetFailed = false;
		try
		{
			if (HostMode)
			{
				_peer = Peer.Listen(Cfg.Port);
				Status = $"Co-op host on port {Cfg.Port}: starting the game";
			}
			else
			{
				_peer = Peer.Connect(Cfg.JoinAddress, Cfg.Port);
				Status = $"Co-op client: connecting to {Cfg.JoinAddress}:{Cfg.Port}...";
			}
			_peer.Label = HostMode ? "P1" : "P0";
			Log.Info("Co-op " + CoopRole + ": " + Status);
		}
		catch (Exception ex)
		{
			_coopNetFailed = true;
			_coopNetRetryAt = Now + 10000.0;
			Status = "Co-op: network start failed: " + ex.Message;
			Log.Error("Co-op network start failed", ex);
		}
	}

	/// <summary>
	/// Host: sends its current game to the other player(s) again: tells them, ends the running lockstep and makes a new
	/// start state from the current game (<see cref="StartRecordingSave"/>).
	/// </summary>
	private void HostResync(string why)
	{
		if (!HostMode || !InLevel() || EndGame.Active || SimulationError != null)
		{
			return;
		}
		if (State == SessionState.Saving || State == SessionState.Loading)
		{
			Log.Info("Co-op: resync (" + why + ") ignored: a start state is already being prepared");
			return;
		}
		Resyncs++;
		if (!_resyncClock.IsRunning) _resyncClock.Restart();
		Log.Info($"Co-op: RESYNC #{Resyncs} ({why})" + ResyncT);
		NetLog.Note($"resync #{Resyncs}: {why}");
		CoopNote("resync (" + why + "): the host's game is sent to the other player again");
		ShowNotice("Resyncing - sending the game to the other player...", 15000, "sync");
		SetLocalPaused(paused: true);
		if (_peer != null && _peer.Connected)
		{
			_peer.Send(MsgType.Resync, delegate(BinaryWriter w)
			{
				w.Write(why);
			});
		}
		if (Party)
		{
			PartyBroadcast(MsgType.Resync, delegate(BinaryWriter w)
			{
				w.Write(why);
			}, null, welcomedToo: true);
		}
		if (State == SessionState.Running)
		{
			End("resync: " + why);
			if (SimulationError != null) return;
		}
		_resync = true;
		StartRecordingSave();
	}

	/// <summary>Clears the per-game co-op state, keeping the connection, so the next game (or resync) can start.</summary>
	private void CoopResetForNextGame()
	{
		_coopWait = 0;
		_coopFilesReady = false;
		_coopOutFrames = 0;
		_resyncAt = 0.0;
		_autoResumeAt = 0.0;
		_testNudge = 0;
		DesyncReset();
		RepairReset();
		_compareFrom = 0L;
		_coopEarly = false;
		_coopRestReady = false;
		_receivingRest = false;
		_beginPending = false;
		_incomingResync = false;
		_earlyPeer = null;
		_hostToMenu = false;
		_hostLeftAt = -1.0;
		_hostLeftWhy = null;
		EndGame.Reset();
		Fallen.Reset();
		Mayors.Reset();
		if (IsClient)
		{
			_replayLoadStarted = false;
			_recDir = null;
		}
		if (_peer != null && _peer.Connected)
		{
			Status = (IsClient ? "Connected to the host: waiting for the host to start the next game" : "Co-op host: the game is over");
		}
	}

	/// <summary>Abandons the game being set up (or ends the running one); <paramref name="tell"/> sends Bye to the other player.</summary>
	private void CoopAbort(string why, bool tell = false)
	{
		if (State == SessionState.Idle)
		{
			CoopResetForNextGame();
			return;
		}
		Log.Info("Co-op: the game " + ((State == SessionState.Running) ? "in progress" : "being set up") + " ended (" + why + ")");
		if (tell && State != SessionState.Running && _peer != null && _peer.Connected)
		{
			_peer.Send(MsgType.Bye, delegate(BinaryWriter w)
			{
				w.Write(why);
			});
		}
		End(why);
	}

	/// <summary>Closes the connection and starts the network again (listen again / reconnect).</summary>
	private void CoopRestartNetwork()
	{
		try
		{
			_peer?.Dispose();
		}
		catch
		{
		}
		_peer = null;
		_helloDone = false;
		_sentHello = false;
		_lastAuthError = null;
		_earlyPeer = null;
		_announcedConnect = false;
		_peerVersion = "";
		CoopInit();
	}

	/// <summary>0.20.0: sends a game-log message to the other players (<see cref="GameLogs"/>); false if no one got it.</summary>
	private bool GameLogSend(byte[] payload)
	{
		if (Party && HostMode)
		{
			bool result = false;
			foreach (PartyPeer item in _pp)
			{
				if (item.Welcomed && item.P.Connected)
				{
					item.P.Send(MsgType.GameLog, payload);
					result |= item.P.Connected;
				}
			}
			return result;
		}
		Peer peer = _peer;
		if (peer == null || !peer.Connected || !_helloDone)
		{
			return false;
		}
		peer.Send(MsgType.GameLog, payload);
		return peer.Connected;
	}

	/// <summary>0.20.0, host: a player joined or rejoined - every player sends all its game logs again.</summary>
	private void GameLogsResend()
	{
		GameLogs.ResendAll();
		GameLogSend(GameLogs.ResendMessage());
	}

	/// <summary>
	/// Every frame in co-op: handshake and messages, connection loss (the host keeps the game and resyncs when the
	/// player is back), the planned resync, the resync and test keys, the automatic resume after a resync, the start
	/// sequence's next step, waits for the other player and pings.
	/// </summary>
	private void CoopPump()
	{
		GameLogs.Frame(HostMode, GameLogSend);
		if (State == SessionState.Running && Lock != null)
		{
			TrackTickRate();
		}
		if (HostMode && Now - _statusAt > 1000.0)
		{
			_statusAt = Now;
			StatusServer.Text = StatusText();
		}
		if (HostMode && Upnp.Done && _upnpStarted && !_upnpAnnounced)
		{
			_upnpAnnounced = true;
			if (Upnp.Ok)
			{
				DiagNotice("Router: " + Upnp.Status, 8000);
			}
			else
			{
				ShowNotice("The router ports couldn't be opened automatically (UPnP) - players outside your network may not be able to join", 12000);
			}
		}
		if (HostMode && Party)
		{
			PartyPump();
		}
		else
		{
			if (_peer == null)
			{
				return;
			}
			if (_peer.Connected && !_announcedConnect)
			{
				_announcedConnect = true;
				Log.Info("Co-op: connected to " + _peer.Remote);
				if (IsClient)
				{
					ShowNotice("Connected to the host", 5000, "conn");
				}
				else
				{
					ShowNotice("The other player connected", 5000, "conn");
				}
			}
			if (HostMode && _peer.Connected)
			{
				if (_peer.ReplaceRequested)
				{
					// The same player connected again (e.g. its game restarted): the new connection replaces the old one.
					_peer.ReplaceRequested = false;
					Log.Warn($"Co-op: {_peer.ReplacedBy} is connecting again (or the current connection has been silent {(double)_peer.SilentMs / 1000.0:0.0} s) - dropping the old connection ({_peer.Remote}) so it can join");
					_peer.Drop("replaced by a new connection from the other player");
				}
				else if (!_helloDone && Environment.TickCount - _peer.AttachedAt > 15000)
				{
					Log.Warn("Co-op: " + _peer.Remote + " connected but sent no hello in 15 s - dropping it");
					_peer.Drop("no hello from the other player in 15 s");
				}
			}
			if (IsClient && !_peer.Connected && _peer.AuthError != null && _peer.AuthError != _lastAuthError)
			{
				_lastAuthError = _peer.AuthError;
				Status = "Can't join: " + _peer.AuthError + (_peer.WrongPassword ? " - check the game password in the launcher" : "");
				Log.Warn("Co-op: " + Status);
			}
			if (IsClient && _peer.Connected && !_sentHello)
			{
				_sentHello = true;
				_peer.Send(MsgType.Hello, delegate(BinaryWriter w)
				{
					// The protocol version: the host refuses any other.
					w.Write(Proto.Version);
					w.Write((TABMP.ModInfo.Version));
					w.Write(EngineTag());
					w.Write(MyName);
					w.Write(Cfg.Color);   // teams: the colour picked in the lobby
					w.Write(Cfg.NetNext); // 14: both sides must run the same lockstep mode
				});
			}
			CheckHeartbeat(_peer);
			if (HostMode && _coopWait == 2 && Now - _sentAt > ReadyLimitMs)
			{
				_peer.Drop("no start confirmation in 3 minutes");
			}
			// EOF can race the last frame. Only retire a queue known to be sealed before this drain.
			bool lost = _peer.Lost;
			while (_peer.TryReceive(out var type, out var data))
			{
				try
				{
					CoopHandle(type, new BinaryReader(new MemoryStream(data)));
				}
				catch (Exception e)
				{
					Log.Error($"Co-op message {type} failed", e);
					if (IsClient && (type == MsgType.SyncStart || type == MsgType.File || type == MsgType.SyncRest || type == MsgType.SyncEnd || type == MsgType.Roster || type == MsgType.Begin))
					{
						FailStart("couldn't receive the start state");
					}
					else if (type == MsgType.Loaded && HostMode)
					{
						FailStart("couldn't start the shared simulation");
					}
					else if (type == MsgType.Input || type == MsgType.Frame || type == MsgType.NetBatch || type == MsgType.Drop)
					{
						_peer.Drop("incomplete " + type + " message");
						return;
					}
				}
				if (SimulationError != null) return;
			}
			// The host's goodbye takes priority over its socket closing.
			if (lost && _hostLeftAt >= 0.0)
			{
				lost = _peer.Lost = false;
				Log.Info("Co-op: the host's connection closed after it left the game");
			}
			if (lost)
			{
				_peer.Lost = false;
				string text = "the connection to the other player was lost" + ((_peer.Error != null) ? (" (" + _peer.Error + ")") : "");
				Log.Warn("Co-op: " + text);
				if (State != SessionState.Idle && !EndGame.Active)
				{
					NetLog.Dump("connection-lost", text);
				}
				ShowNotice(IsClient ? "Connection to the host lost - reconnecting..." : "Connection to the other player lost - waiting for them to reconnect...", 12000, "conn");
				bool flag = State == SessionState.Running;
				Log.Info($"Graphics device when the connection dropped: {GpuState()} (rendering errors so far {Diag.RenderErrors})");
				if (flag)
				{
					SetLocalPaused(paused: true);
				}
				// The snapshot belongs to the host, not to the socket that received its early save.
				bool preparing = HostMode && (State == SessionState.Saving || State == SessionState.Loading);
				if (flag)
				{
					End("resync: " + text);
					if (SimulationError != null) return;
				}
				else if (preparing)
				{
					if (_coopWait > 0) _coopWait = 1;
					Log.Info("Co-op: keeping the start state for when the other player is back");
				}
				else
				{
					CoopAbort(text);
				}
				CoopRestartNetwork();
				if (preparing && _coopWait > 0)
				{
					Status = $"Waiting for the other player to connect again (port {Cfg.Port})...";
				}
				if (HostMode && flag && InLevel() && !EndGame.Active)
				{
					HostResync("the other player disconnected");
				}
				else if (IsClient && flag)
				{
					ShowNotice("Connection to the host lost - reconnecting. The game loads by itself when it's back.", 12000, "conn");
				}
				return;
			}
			RepairPump();
			if (HostMode && _resyncAt > 0.0 && Now >= _resyncAt && !DesyncReportPending(_resyncAt))
			{
				_resyncAt = 0.0;
				HostResync($"the states differed from tick {CoopFirstDesync}");
			}
			if (State == SessionState.Running && !EndGame.Active)
			{
				bool flag3 = Replay.IsRealKeyDown(DXKeys.ControlKey) && Replay.IsRealKeyDown(DXKeys.ShiftKey) && Replay.IsRealKeyDown(DXKeys.R);
				if (flag3 && !_resyncKey)
				{
					if (HostMode)
					{
						HostResync("requested (Ctrl+Shift+R)");
					}
					else if (_peer.Connected)
					{
						_peer.Send(MsgType.Resync, delegate(BinaryWriter w)
						{
							w.Write("requested by the other player (Ctrl+Shift+R)");
						});
						ShowNotice("Asked the host to resync", 5000, "sync");
					}
				}
				_resyncKey = flag3;
				// 0.11.2: desync test keys (launcher: Diagnostics > Test keys): this PC's game goes out of step at the next tick
				if (Cfg.EndTest && Lock != null)
				{
					bool ctrlShift = Replay.IsRealKeyDown(DXKeys.ControlKey) && Replay.IsRealKeyDown(DXKeys.ShiftKey);
					bool kd = ctrlShift && Replay.IsRealKeyDown(DXKeys.D), kg = ctrlShift && Replay.IsRealKeyDown(DXKeys.G), ko = ctrlShift && Replay.IsRealKeyDown(DXKeys.O);
					if (ko && !_testKeyO) { _testNudge = 3; ShowNotice("TEST: one of your units gets a move order on this PC only at the next tick (forced desync)", 5000); }
					_testKeyO = ko;
					if (kd && !_testKeyD) { _testNudge = 1; ShowNotice("TEST: a zombie moves on this PC only at the next tick (forced desync)", 5000); }
					if (kg && !_testKeyG) { _testNudge = 2; ShowNotice("TEST: +10 wood on this PC only at the next tick (forced desync)", 5000); }
					_testKeyD = kd; _testKeyG = kg;
					// 0.20.0 (issue #3) test: Ctrl+Shift+H removes the horde generators from the host's game, to make a save that
					// lost them (save, quit to the menu, load it: the host should put them back).
					bool kh = ctrlShift && Replay.IsRealKeyDown(DXKeys.H);
					if (kh && !_testKeyH && !IsClient)
					{
						int removed = SavedUnits.RemoveGeneratorsForTest();
						ShowNotice($"TEST: {removed} horde spawn points removed from the host's game - save now, quit to the menu and load the save", 8000);
					}
					_testKeyH = kh;
				}
			}
			if (_coopWait > 0 && !InLevel())
			{
				if (++_coopOutFrames > 60)
				{
					CoopAbort("left the level before the game started", tell: true);
				}
			}
			else
			{
				_coopOutFrames = 0;
			}
			if (IsClient && _coopFilesReady && !_incomingResync && State == SessionState.Idle && !MenuShown && Now > _nextMenuHint)
			{
				_nextMenuHint = Now + 15000.0;
				ShowNotice("The host started a new game - return to the main menu to join it", 12000, "menuhint");
			}
			if ((_coopWait > 0 || _beginPending) && DXGame.Current != null && !DXGame.Current.Paused && InLevel())
			{
				SetLocalPaused(paused: true);
			}
			if (HostMode && _coopWait == 1 && _helloDone)
			{
				CoopSendStartState();
			}
			if (IsClient && State == SessionState.Idle && !_replayLoadStarted && _coopFilesReady && (MenuShown || (_incomingResync && InLevel())))
			{
				StartReplayLoad();
			}
			if (IsClient && _beginPending && _coopRestReady)
			{
				_beginPending = false;
				Log.Info("Co-op: the rest of the host's start state is here - applying it");
				PrepareStart();
			}
			// Wait episodes (waits over 50 ms) are counted and sent with the ping: the other player's automatic delay uses them.
			// A wait caused by a slow PC rather than the link isn't counted: this PC behind its tick clock (under
			// AutoDelay.SlowTicks - 28 ticks a second at 30 - while it wasn't waiting), or the other player running that
			// slow (its rate comes with its ping).
			bool timing = TimingActive;
			bool flag4 = timing && Driver.Stalled && Lock.WaitingForPartner(Lock.NextTick);
			if (flag4 && _waitStart < 0.0)
			{
				_waitStart = Now;
			}
			else if (!flag4 && _waitStart >= 0.0)
			{
				if (timing && Now - _waitStart > 50.0)
				{
					if (_tickRate < AutoDelay.SlowTicks || PartnerSlow)
					{
						_waitIgnored++;
					}
					else
					{
						_waitEpisodes++;
					}
				}
				_waitStart = -1.0;
			}
			// 3+ players: waits for the host's frames go to the host's automatic delay the same way.
			if (State == SessionState.Running && _peer.Connected && Now - _lastPing > (double)((_auto != null || Party) ? 500 : 2000))
			{
				_lastPing = Now;
				int ep = timing ? _waitEpisodes : 0;
				int ignored = timing ? _waitIgnored : 0;
				_waitEpisodes = 0;
				_waitIgnored = 0;
				// Keep the connection alive during a pause, without measuring the idle flush clock.
				float rate = timing ? (float)_tickRate : -1f;
				float margin = timing && !Party ? ClockSync.Mine(Driver.WallMs) : float.NaN;
				_peer.Send(MsgType.Ping, delegate(BinaryWriter w)
				{
					w.Write(Now);
					w.Write(ep);
					w.Write(ignored);
					w.Write(rate);
					w.Write(margin);
				});
			}
		}
		if (State != SessionState.Running) return;
		if (_autoResumeAt > 0 && HostMode)
		{
			int left = (int)Math.Ceiling((_autoResumeAt - Now) / 1000.0);
			if (left <= 0)
			{
				_autoResumeAt = 0;
				if (DXGame.Current?.Paused == true && !EndGame.Active)
				{
					Log.Info("Co-op: resuming after the resync");
					PauseGate.AsPlayer(() => DXGame.Current.Paused = false);
				}
			}
			else if (left != _autoResumeShown)
			{
				_autoResumeShown = left;
				ShowNotice($"Back in sync - resuming in {left}...", 1500, "sync");
			}
		}
		if (Driver.Stalled)
		{
			_coopStalls++;
			// Waiting for input must not hold a relayed commit or a ping until the idle flush.
			Peer.FlushAll();
		}
		Mayors.Frame();
	}

	private void HostBegan(string notice)
	{
		Status = "";
		if (_startIsResync)
		{
			Log.Info("Co-op: back in sync" + ResyncT + (Cfg.ResyncResume ? " - resuming in 3 s" : ""));
			_resyncClock.Reset();
			if (Cfg.ResyncResume)
			{
				_autoResumeAt = Now + 3000.0;
				_autoResumeShown = 0;
				return;
			}
		}
		ShowNotice(notice, 12000);
	}

	// ------------------------------------------------------------------------------------ cross-play (0.14.0)

	/// <summary>True once a player on the other game build (GOG with Steam) is in this game.</summary>
	public bool MixedBuilds { get; private set; }

	/// <summary>This PC's engine as sent in the hello / welcome: the engine MD5, plus "|xp:" and the build id when
	/// cross-play is on (Config.CrossPlay), plus "|fp:" and this PC's floating-point fingerprint (<see cref="FloatMath"/>).</summary>
	private string EngineTag()
	{
		return (Embedded.DXVisionMd5 ?? "") + (Cfg.CrossPlay ? ("|xp:" + ModInfo.Build.Id) : "") + "|fp:" + FloatMath.Tag;
	}

	/// <summary>Splits a peer's engine tag into its MD5, whether it allows cross-play, its build id ("?" if not sent)
	/// and its floating-point fingerprint ("" if not sent).</summary>
	private static (string md5, bool xp, string build, string fp) ParseEngineTag(string tag)
	{
		string[] parts = (tag ?? "").Split('|');
		bool xp = false;
		string build = "?";
		string fp = "";
		for (int i = 1; i < parts.Length; i++)
		{
			if (parts[i].StartsWith("xp:", StringComparison.Ordinal))
			{
				xp = true;
				build = parts[i].Substring(3);
			}
			else if (parts[i].StartsWith("fp:", StringComparison.Ordinal))
			{
				fp = parts[i].Substring(3);
			}
		}
		return (parts[0], xp, build, fp);
	}

	/// <summary>
	/// Host: why a joiner's engine is refused, or null. The same engine is always fine. A different one (the other
	/// game build) is accepted only when both this PC and the joiner have cross-play on.
	/// </summary>
	private string EngineRefusal(string theirTag)
	{
		var (md5, xp, build, _) = ParseEngineTag(theirTag);
		string mine = Embedded.DXVisionMd5 ?? "";
		if (md5 == mine)
		{
			return null;
		}
		if (xp && Cfg.CrossPlay)
		{
			return null;
		}
		string what = "a different game build or engine (" + md5 + (xp ? (", " + build + " build") : "") + "; the host has the " + ModInfo.Build.Name + " build, engine " + mine + ")";
		if (xp)
		{
			return what + " - the host has GOG/Steam cross-play turned off (--no-crossplay)";
		}
		if (Cfg.CrossPlay)
		{
			return what + " - the joining player has GOG/Steam cross-play turned off (--no-crossplay)";
		}
		return what + " - GOG/Steam cross-play is turned off on both sides (--no-crossplay)";
	}

	/// <summary>Logs the other side's engine; a different one means a mixed GOG/Steam game (<see cref="MixedBuilds"/>).
	/// A different floating-point fingerprint is logged and shown: those two PCs can compute a tick differently.</summary>
	private void NotePeerEngine(string tag, string who)
	{
		var (md5, xp, build, fp) = ParseEngineTag(tag);
		if (fp != FloatMath.Tag)
		{
			string why = FloatMath.Difference(FloatMath.Tag, fp);
			Log.Warn("Co-op: floating-point fingerprint of " + who + " is " + ((fp == "") ? "unknown" : fp) + ", this PC's " + FloatMath.Tag + ": " + why + " - the games can drift out of sync");
			CoopNote("floating-point: " + who + " " + ((fp == "") ? "unknown" : fp) + ", this PC " + FloatMath.Tag + " (" + why + ")");
			DiagNotice("This PC and " + who + " compute some maths differently - the games may go out of sync more often", 15000);
		}
		if (md5 == (Embedded.DXVisionMd5 ?? ""))
		{
			return;
		}
		MixedBuilds = true;
		CoopNote("cross-play: " + who + " runs the " + ((build == "?") ? "other" : build) + " game build (engine " + md5 + "); this PC runs " + ModInfo.Build.Name + " (engine " + Embedded.DXVisionMd5 + ")");
		DiagNotice("Cross-play game (" + ModInfo.Build.Name + " with " + ((build == "?") ? "the other build" : build) + ")", 10000);
	}

	/// <summary>Handles one co-op message (2-player game, both sides; the party code handles 3+ player messages).</summary>
	private void CoopHandle(MsgType type, BinaryReader r)
	{
		if (!_helloDone && type != (HostMode ? MsgType.Hello : MsgType.Welcome) && type != MsgType.Bye) return;
		if (HostMode && (type == MsgType.Welcome || type == MsgType.SyncStart || type == MsgType.SyncRest
			|| type == MsgType.File || type == MsgType.SyncEnd || type == MsgType.Roster || type == MsgType.Drop)) return;
		if (type == MsgType.Hello && (!HostMode || _helloDone)) return;
		switch (type)
		{
		// Host: the client's protocol, TABMP version, engine MD5, name and colour; it is refused if any of the first three differs.
		case MsgType.Hello:
		{
			int num12 = r.ReadInt32();
			string text6 = Secure.Str(r);
			string text7 = Secure.Str(r);
			string text8 = Secure.Str(r);
			int want = (num12 == Proto.Version) ? r.ReadInt32() : (-1);
			bool wantNetNext = r.BaseStream.Position < r.BaseStream.Length && r.ReadBoolean();
			_peerVersion = text6;
			string reason = ((num12 != Proto.Version) ? $"protocol {num12} (host {Proto.Version})" : ((text6 != (TABMP.ModInfo.Version)) ? ("TABMP " + text6 + (" (host " + TABMP.ModInfo.Version + ")")) : ((wantNetNext != Cfg.NetNext) ? "network mode (netnext on/off)" : EngineRefusal(text7))));
			_peer.Send(MsgType.Welcome, delegate(BinaryWriter w)
			{
				w.Write(reason == null);
				w.Write(reason ?? "");
				w.Write(MyName);
				w.Write(1);
				w.Write(value: false);
				w.Write(EngineTag());   // 0.14.0
				w.Write(Cfg.NetNext);
			});
			if (reason == null)
			{
				_names[1] = PlayerName(text8);
				_wantColors[1] = want;
			}
			if (reason != null)
			{
				ShowNotice("The other player can't join: different " + reason, 15000);
				Log.Warn("Co-op: refused the client: " + reason);
				break;
			}
			_helloDone = true;
			NotePeerEngine(text7, "the client");
			Log.Info("Co-op: client " + text8 + " welcomed (TABMP " + text6 + ", engine " + text7 + ", colour " + ColorText(want) + ")");
			GameLogsResend();
			if (_coopWait == 0)
			{
				ShowNotice("The other player is connected. Start or load a game: it joins at the start.", 10000);
			}
			break;
		}
		case MsgType.Welcome:
		{
			bool num4 = r.ReadBoolean();
			string text = Secure.Str(r);
			string text2 = Secure.Str(r);
			if (r.BaseStream.Position < r.BaseStream.Length)
			{
				_slot = r.ReadInt32();
				_clientParty = r.ReadBoolean();
			}
			if (r.BaseStream.Position < r.BaseStream.Length)
			{
				NotePeerEngine(Secure.Str(r), "the host");
			}
			bool hostNetNext = r.BaseStream.Position < r.BaseStream.Length && r.ReadBoolean();
			if (num4 && hostNetNext != Cfg.NetNext)
			{
				num4 = false;
				text = "network mode (netnext on/off)";
			}
			_names[0] = PlayerName(text2);
			_names[(!_clientParty) ? 1 : _slot] = MyName;
			if (!num4)
			{
				StartError = Status = "The host refused: " + text;
				Log.Warn("Co-op: " + Status);
			}
			else
			{
				_helloDone = true;
				StartError = null;
				Status = "Connected to " + text2 + (_clientParty ? (" as " + Pings.NameOf(_slot)) : "") + ": waiting for the host to start the game";
				Log.Info("Co-op: welcomed by " + text2 + (_clientParty ? (" (3+ player game, this is " + Pings.NameOf(_slot) + ")") : ""));
			}
			break;
		}
		// Client: a start state is coming (a new game or a resync, and whether the save comes early).
		case MsgType.SyncStart:
		{
			string text3 = Secure.NamePart(Secure.Str(r));
			StartError = null;
			_incomingResync = r.BaseStream.Position < r.BaseStream.Length && r.ReadBoolean();
			_coopEarly = r.BaseStream.Position < r.BaseStream.Length && r.ReadBoolean();
			_coopFilesReady = false;
			_rxFiles.Clear();
			_nextMenuHint = 0.0;
			_coopRestReady = false;
			_receivingRest = false;
			_beginPending = false;
			if (_incomingResync)
			{
				if (!_resyncClock.IsRunning) _resyncClock.Restart();
				Log.Info("Co-op: resync: the host's game is coming" + ResyncT);
				ShowNotice("Resyncing - loading the host's game...", 10000, "sync");
			}
			// 0.15.1: with --instance the folder name carries it, so several joining games in one mod folder (the
			// multi-player test) don't write into the same folder.
			_recDir = Path.Combine(RunsDir(), "coop-" + text3 + (string.IsNullOrEmpty(Cfg.Instance) ? "" : ("-" + Cfg.Instance)));
			Directory.CreateDirectory(_recDir);
			Status = "Receiving the host's start state...";
			Log.Info("Co-op: receiving the start state of " + text3 + " into " + _recDir);
			break;
		}
		case MsgType.File:
		{
			string fileName = Path.GetFileName(Secure.Str(r));
			int num5 = r.ReadInt32();
			byte[] bytes = r.ReadBlock(num5);
			// Only the expected names, without folders: the host can't write anywhere else on this PC.
			if (_recDir == null || !StartFiles.Contains(fileName))
			{
				Log.Warn("Co-op: ignored a file from the host: \"" + fileName + "\"");
				break;
			}
			File.WriteAllBytes(Path.Combine(_recDir, fileName), bytes);
			_rxFiles.Add(fileName);
			Log.Info($"Co-op: received {fileName} ({num5 / 1024} KB)");
			break;
		}
		case MsgType.SyncRest:
			if (_recDir == null) break;
			_rxFiles.Remove("header.txt");   // the early header has a placeholder seed, not the final game rules
			_receivingRest = true;
			Log.Info("Co-op: receiving the rest of the start state");
			break;
		// Either the end of the rest of the start state, or the end of the save (and everything else unless it came early).
		case MsgType.SyncEnd:
			if (_recDir == null) break;
			if (!_rxFiles.Contains("header.txt") || !_rxFiles.Contains("session.zxsav") || !_rxFiles.Contains("session.zxcheck")
				|| ((_receivingRest || !_coopEarly) && !_rxFiles.IsSupersetOf(StartFiles)))
			{
				FailStart("the start state transfer was incomplete");
				break;
			}
			if (_receivingRest)
			{
				_receivingRest = false;
				_coopRestReady = true;
				Log.Info("Co-op: the rest of the start state is on disk");
				break;
			}
			_coopFilesReady = true;
			if (!_coopEarly)
			{
				_coopRestReady = true;
			}
			Status = (_coopEarly ? "Loading the host's game (the host is loading it too)..." : "Loading the host's game...");
			if (_coopEarly)
			{
				Log.Info("Co-op: the host's save is here - loading it now, the rest follows");
			}
			break;
		case MsgType.LoadFailed:
			if (HostMode && _helloDone && (State == SessionState.Loading || State == SessionState.Saving || State == SessionState.Running))
			{
				FailStart("the other player couldn't load the start state");
			}
			break;
		case MsgType.Loaded:
			if (HostMode && _helloDone && _coopWait == 2 && AcceptLoaded(r, "the client"))
			{
				Log.Info("Co-op: the client has loaded the start state; beginning" + ResyncT);
				_coopWait = 0;
				BeginLockstep(_cSeed, _cNextId, _cDelay, paused: true, replay: false);
				_peer.Send(MsgType.Begin, delegate(BinaryWriter w)
				{
					w.Write(_cSeed);
					w.Write(_cNextId);
					w.Write(_cDelay);
					ColonyMap.Write(w);
				});
				HostBegan("Both players are in - press Space to play (either player can pause)");
			}
			break;
		// Client: Begin must match the header we confirmed, including the initial commit horizon.
		case MsgType.Begin:
			if (IsClient && _coopWait == 2)
			{
				ulong num7 = r.ReadUInt64();
				long num8 = r.ReadInt64();
				int num9 = r.ReadInt32();
				ColonyMap.Read(r);
				if (num7 != _cSeed || num8 != _cNextId || num9 != _cDelay)
				{
					FailStart("the start parameters changed after verification");
					break;
				}
				_coopWait = 0;
				BeginLockstep(num7, num8, num9, paused: true, replay: false);
				Status = "";
				if (_incomingResync)
				{
					ShowNotice("Back in sync - the game resumes in a moment", 4000, "sync");
					Log.Info("Co-op: back in sync" + ResyncT);
					_resyncClock.Reset();
					// The resync is done: it must not hold back what waits for no incoming game (going back to the launcher).
					_incomingResync = false;
				}
				else
				{
					ShowNotice("In the game - the host unpauses (either player can pause)", 12000);
				}
			}
			break;
		// 3+ players: the host's frame for a tick (who leaves at it, every player's commands)
		case MsgType.Frame:
		{
			long ftick = r.ReadInt64();
			int nLeave = r.ReadByte();
			int[] leaving = new int[nLeave];
			for (int i = 0; i < nLeave; i++)
			{
				leaving[i] = r.ReadByte();
			}
			List<NetCommand> fcmds = NetCommand.ReadList(r);
			(Lock as LockstepHub)?.ReceiveFrame(ftick, leaving, fcmds);
			break;
		}
		case MsgType.NetBatch:
		{
			(Lock as NetNextLockstep)?.ReceiveBatch(r);
			break;
		}
		case MsgType.Roster:
		{
			int num11 = r.ReadInt32();
			if (num11 < 1 || num11 > 8)
			{
				throw new InvalidDataException("bad roster size");
			}
			int[] array = new int[num11];
			int seats = 0;
			for (int i = 0; i < num11; i++)
			{
				array[i] = r.ReadInt32();
				if ((uint)array[i] >= Config.MaxPlayers || (seats & (1 << array[i])) != 0)
				{
					throw new InvalidDataException("invalid or duplicate player slot");
				}
				seats |= 1 << array[i];
				_names[array[i]] = PlayerName(Secure.Str(r));
				ColonyMap.ReadRosterEntry(r, array[i]);
			}
			if ((seats & 1) == 0 || (seats & (1 << _slot)) == 0)
			{
				throw new InvalidDataException("missing host or local player in roster");
			}
			_roster = array;
			Log.Info("Co-op: players in this game: " + string.Join(", ", array.Select((int p) => Pings.NameOf(p) + " colony " + ColonyMap.ColonyOf(p))));
			break;
		}
		case MsgType.Drop:
		{
			// the lockstep learns of the leave from the host's frames; this is the notice
			int player4 = r.ReadByte();
			long num10 = r.ReadInt64();
			Mayors.PlayerLeft(player4);
			(Lock as NetNextLockstep)?.Drop(player4, num10);
			CoopNote($"{Pings.NameOf(player4)} left (host at tick {num10})");
			ShowNotice(Pings.NameOf(player4) + " left - the game continues without them", 10000);
			break;
		}
		case MsgType.Input:
		{
			long tick = r.ReadInt64();
			List<NetCommand> cmds = NetCommand.ReadList(r);
			Lock?.ReceiveRemote(tick, cmds);
			break;
		}
		// 0.24.2: the other player's game is over (the host's end, or a player's own told to the host)
		case MsgType.GameOver:
		{
			long tick = r.ReadInt64();
			GameOverReason reason = (GameOverReason)r.ReadByte();
			int colony = r.ReadSByte();
			if (State == SessionState.Running)
			{
				EndGame.OnRemote(tick, reason, colony, HostMode ? "the other player" : "the host");
			}
			break;
		}
		case MsgType.PauseState:
			ReceivePause(r.ReadBoolean(), HostMode ? "The other player" : "The host");
			break;
		case MsgType.DesyncDump:
			OnDesyncDump(r);
			break;
		case MsgType.Checksum:
		{
			if (State != SessionState.Running) break;
			long num13 = r.ReadInt64();
			ulong value = r.ReadUInt64();
			_theirHashes[num13] = value;
			CoopCompare(num13);
			break;
		}
		case MsgType.Ping:
		{
			double t = r.ReadDouble();
			int waits = 0;
			int ignored = 0;
			float rate = -1f;
			if (r.Remaining() >= 4)
			{
				waits = r.ReadInt32();
			}
			if (r.Remaining() >= 4)
			{
				ignored = r.ReadInt32();
			}
			if (r.Remaining() >= 4)
			{
				rate = r.ReadSingle();
			}
			float theirMargin = float.NaN;
			if (r.Remaining() >= 4)
			{
				theirMargin = r.ReadSingle();
			}
			float mine = TimingActive && rate >= 0f ? (float)_tickRate : -1f;
			_peer.Send(MsgType.Pong, delegate(BinaryWriter w)
			{
				w.Write(t);
				w.Write(mine);
			});
			if (mine >= 0f)
			{
				_peerRate = rate;
				_peerRateAt = Now;
				_auto?.OnPartnerWaits(waits, ignored, rate, Now);
				if (!Party)
				{
					ClockSync.OnPartner(theirMargin, Driver.WallMs);
				}
			}
			break;
		}
		// Round trips: sent while the automatic delay is quiet don't count (they measure the stall, not the network).
		case MsgType.Pong:
		{
			double pingSent = r.ReadDouble();
			float rate = r.ReadSingle();
			if (!TimingActive || rate < 0f || pingSent <= _autoQuietUntil) break;
			_peerRate = rate;
			_peerRateAt = Now;
			_rttMs = Now - pingSent;
			if (_auto != null) AutoDelayAdjust(_rttMs);
			break;
		}
		// "process exit" on a running game: the other player's game closed (e.g. crashed) - keep the game and wait for it.
		case MsgType.Bye:
		{
			string text5 = Secure.Str(r);
			if (text5.StartsWith(SimulationStopped, StringComparison.Ordinal) && State == SessionState.Running)
			{
				SimulationError = text5;
				SetLocalPaused(true);
				End("the other player stopped the simulation");
				break;
			}
			if (Cfg.Bot && Cfg.BotMinutes > 0 && State == SessionState.Running)
			{
				// A restarted client has its own test clock. If the host finishes first, close the
				// timed bot at the last compared tick instead of writing a player save and idling in the menu.
				if ((HostMode && !Party && text5 == "bot finished") ||
					(IsClient && text5.StartsWith(HostLeftBye, StringComparison.Ordinal)))
				{
					Bot.Finish(this);
					break;
				}
			}
			if (HostMode && !Party && text5 == "process exit" && State == SessionState.Running && InLevel() && !EndGame.Active)
			{
				Log.Info("Co-op: the other player's game closed (" + text5 + ") - keeping the game for when it's back");
				_peer.Drop("the other player's game closed");
				break;
			}
			// the host left the running game (Save and exit, Exit, its game closed): this game is saved, then the launcher
			if (IsClient && text5.StartsWith(HostLeftBye, StringComparison.Ordinal) && State == SessionState.Running && InLevel() && !EndGame.Active)
			{
				OnHostLeft(text5);
				break;
			}
			// A peer can still fail to enter the level after the other players have received Begin.
			if (IsClient && text5.StartsWith(StartFailedBye, StringComparison.Ordinal))
			{
				// the host's own advice ("choose another in the launcher") is for the host; Esc twice is shown at the bottom
				string reason = text5.Substring(StartFailedBye.Length).Replace(" - choose another in the launcher", "").Replace("on this account", "on the host's account");
				string failed = "The host couldn't start the game: " + reason;
				if (Status != failed)
				{
					CancelStart(failed);
					StartError = Status = failed;
					Log.Warn("Co-op: " + failed);
				}
				break;
			}
			ShowNotice("The other player left (" + text5 + ")", 12000);
			Log.Info("Co-op: the other player left: " + text5);
			if (State == SessionState.Running)
			{
				End("the other player left (" + text5 + ")");
			}
			else
			{
				CoopAbort("the other player left (" + text5 + ")");
			}
			break;
		}
		case MsgType.Resync:
		{
			string text4 = Secure.Str(r);
			if (HostMode)
			{
				HostResync(text4);
				break;
			}
			Log.Info("Co-op: the host resyncs: " + text4);
			if (State == SessionState.Running)
			{
				SetLocalPaused(paused: true);
				End("resync: " + text4);
			}
			ShowNotice("Resyncing - the host's game loads in a moment...", 15000, "sync");
			break;
		}
		case MsgType.Ghost:
		{
			Ghosts.Read(r, out var player2, out var on, out var type2, out var a, out var valid, out var bad, out var bad2);
			if (State == SessionState.Running)
			{
				Ghosts.OnMessage(player2, on, type2, a, valid, bad, bad2);
			}
			break;
		}
		case MsgType.Cursor:
		{
			Cursors.Read(r, out var cuPlayer, out var cuOn, out var cuPoint);
			if (State == SessionState.Running)
			{
				Cursors.OnMessage(cuPlayer, cuOn, cuPoint);
			}
			break;
		}
		case MsgType.MapPing:
		{
			int num = r.ReadByte();
			float num2 = r.ReadSingle();
			float num3 = r.ReadSingle();
			if (num <= 7 && !float.IsNaN(num2) && !float.IsNaN(num3) && !float.IsInfinity(num2) && !float.IsInfinity(num3) && !(Math.Abs(num2) > 1000000f) && !(Math.Abs(num3) > 1000000f) && State == SessionState.Running)
			{
				Pings.Show(num, new PointF(num2, num3), own: false);
			}
			break;
		}
		case MsgType.MayorVote:
		{
			int round = r.ReadInt32();
			int player = r.ReadByte();
			string id = Secure.Str(r);
			string name = Secure.Str(r);
			if (State == SessionState.Running) Mayors.OnRemoteVote(round, HostMode ? 1 : player, id, name);
			break;
		}
		case MsgType.Chat:
			ShowNotice("Other player: " + Secure.Str(r));
			break;
		case MsgType.GameLog:
			GameLogs.OnMessage(r.ReadBytes((int)(r.BaseStream.Length - r.BaseStream.Position)), Me);
			break;
		case (MsgType)5:
		case (MsgType)6:
		case (MsgType)7:
		case (MsgType)8:
		case (MsgType)9:
		case MsgType.SyncChunk:
		case MsgType.StartState:
		case MsgType.TickState:
		case MsgType.DiagNote:
		case (MsgType)18:
		case (MsgType)19:
		case MsgType.DeepDump:
		case MsgType.TraceHash:
		case MsgType.TraceDump:
		case MsgType.TraceFieldsReq:
		case MsgType.TraceFields:
		case (MsgType)36:
			break;
		}
	}

	// Never announce Loaded on a partial copy or resume a failed early load when late files arrive.
	private void CancelStart(string reason)
	{
		_pendingLoad = _waitIntroFor = null;
		_loadRequestedAt = -1.0;
		_expectingLoad = _levelShownPending = false;
		SimContext.DeterministicLoad = false;
		SaveFilter.Enforce = false;
		foreach (PartyPeer p in _pp)
		{
			p.Sent = p.Loaded = false;
			p.Early = null;
		}
		CoopAbort(reason);
	}

	private void FailStart(string reason)
	{
		Log.Error("Start state rejected: " + reason);
		if (IsClient) _peer?.Send(MsgType.LoadFailed, (byte[])null);
		CancelStart(reason);
		StartError = Status = "Couldn't start: " + reason;
		TellStartFailed();
	}

	private bool AcceptLoaded(BinaryReader r, string player)
	{
		if (r.Remaining() != 28 || r.ReadUInt64() != _cSeed || r.ReadInt64() != _cNextId
			|| r.ReadInt32() != _cDelay || r.ReadUInt64() != _startDigest)
		{
			FailStart(player + " didn't confirm the same start state");
			return false;
		}
		Log.Info($"Co-op: {player} verified start state {_startDigest:X16}");
		return true;
	}

	/// <summary>Host: the start state is ready; it is sent once the other player is connected (<see cref="CoopPump"/>).</summary>
	private void CoopHostReady(ulong seed, long nextId, int delay)
	{
		_cSeed = seed;
		_cNextId = nextId;
		_cDelay = delay;
		_coopWait = 1;
		State = SessionState.Loading;
		SetLocalPaused(paused: true);
		Status = (Party ? "Waiting for the players..." : (_helloDone ? "Sending the start state to the other player..." : $"Waiting for the other player to connect (port {Cfg.Port})..."));
		Log.Info("Co-op: " + Status);
	}

	/// <summary>
	/// Host: sends the save (with an "early" header) before its own reload, so the other player loads it in parallel.
	/// The rest of the start state follows once the host has reloaded and captured it.
	/// </summary>
	private void CoopSendEarly()
	{
		try
		{
			string text = Path.Combine(_runDir, "pre");
			Directory.CreateDirectory(text);
			WriteHeader(text, 0uL, 0L, Math.Max(1, Cfg.InputDelay), new Dictionary<string, string> { { "early", "1" } });
			(string, string)[] source = new(string, string)[3]
			{
				("header.txt", Path.Combine(text, "header.txt")),
				("session.zxsav", Path.Combine(_runDir, "session.zxsav")),
				("session.zxcheck", Path.Combine(_runDir, "session.zxcheck"))
			};
			List<(string, byte[])> blobs = source.Select(((string, string) f) => (f.Item1, File.ReadAllBytes(f.Item2))).ToList();
			string name = Path.GetFileName(_runDir);
			bool resync = _resync;
			long num = ((IEnumerable<(string, byte[])>)blobs).Sum((Func<(string, byte[]), long>)(((string, byte[]) b) => b.Item2.Length)) / 1024;
			if (Party)
			{
				foreach (PartyPeer item in _pp.Where((PartyPeer p) => p.Welcomed && p.P.Connected))
				{
					PartyPeer target = item;
					SendTo(delegate(MsgType t, Action<BinaryWriter> wr)
					{
						PartySendTo(target, t, wr);
					}, delegate
					{
						target.P.Send(MsgType.SyncEnd, (byte[])null);
					});
					item.Early = item.P;
					Log.Info($"Co-op: save sent early to {item.Label} ({num} KB) - it loads while this PC reloads");
				}
				return;
			}
			if (_peer != null && _peer.Connected && _helloDone)
			{
				SendTo(delegate(MsgType t, Action<BinaryWriter> wr)
				{
					_peer.Send(t, wr);
				}, delegate
				{
					_peer.Send(MsgType.SyncEnd, (byte[])null);
				});
				_earlyPeer = _peer;
				Log.Info($"Co-op: save sent early ({num} KB) - the other player loads while this PC reloads");
			}
			void SendTo(Action<MsgType, Action<BinaryWriter>> send, Action end)
			{
				send(MsgType.SyncStart, delegate(BinaryWriter w)
				{
					w.Write(name);
					w.Write(resync);
					w.Write(value: true);
				});
				foreach (var item2 in blobs)
				{
					var (i, b2) = item2;
					send(MsgType.File, delegate(BinaryWriter w)
					{
						w.Write(i);
						w.Write(b2.Length);
						w.Write(b2);
					});
				}
				end();
			}
		}
		catch (Exception e)
		{
			Log.Error("Co-op: sending the save early failed (everything goes after the reload instead)", e);
			_earlyPeer = null;
		}
	}

	private void CoopSendStartState()
	{
		_coopWait = 2;
		bool rest = _earlyPeer == _peer;
		_earlyPeer = null;
		if (SendStartFiles(_peer, rest, "the other player"))
		{
			_sentAt = Now;
			Status = "Waiting for the other player to finish loading...";
		}
	}

	/// <summary>One complete transfer per peer. Never send SyncEnd after a missing file.</summary>
	private bool SendStartFiles(Peer peer, bool rest, string player)
	{
		try
		{
			if (rest)
			{
				peer.Send(MsgType.SyncRest, (byte[])null);
			}
			else
			{
				peer.Send(MsgType.SyncStart, delegate(BinaryWriter w)
				{
					w.Write(Path.GetFileName(_runDir));
					w.Write(_startIsResync);
					w.Write(false);
				});
			}
			long size = 0;
			foreach (string file in StartFiles)
			{
				if (rest && (file == "session.zxsav" || file == "session.zxcheck")) continue;
				byte[] bytes = File.ReadAllBytes(Path.Combine(_runDir, file));
				size += bytes.Length;
				peer.Send(MsgType.File, delegate(BinaryWriter w)
				{
					w.Write(file);
					w.Write(bytes.Length);
					w.Write(bytes);
				});
			}
			peer.Send(MsgType.SyncEnd, (byte[])null);
			Log.Info($"Co-op: {(rest ? "the rest of the start state" : "start state")} sent to {player} ({size / 1024} KB)");
			return true;
		}
		catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
		{
			Log.Error("Reading the start state for " + player + " failed", e);
			FailStart("couldn't read the captured start state");
			return false;
		}
	}

	/// <summary>Client: confirm only the state after applying the host's copy, not the rounded save's load hash.</summary>
	private void CoopClientReady(ulong seed, long nextId, int delay)
	{
		_cSeed = seed;
		_cNextId = nextId;
		_cDelay = delay;
		_coopWait = 2;
		State = SessionState.Loading;
		SetLocalPaused(paused: true);
		_peer.Send(MsgType.Loaded, delegate(BinaryWriter w)
		{
			w.Write(seed);
			w.Write(nextId);
			w.Write(delay);
			w.Write(_startDigest);
		});
		Status = "Loaded - waiting for the host to begin";
		Log.Info($"Co-op: verified start state {_startDigest:X16}; waiting for Begin");
	}

	/// <summary>Both: the lockstep has begun; clears the comparison state and sets up the automatic input delay.</summary>
	private void CoopBegin()
	{
		_myHashes.Clear();
		_theirHashes.Clear();
		_nextHashTrim = 0;
		CoopFirstDesync = -1L;
		_confirmedRepairFrom = _compareFrom = 0L;
		RepairReset();
		_recentRepairs.Clear();   // a new start state: the repair guard starts over
		Driver.RebuildPhysicsAt = -1L;
		CoopCompared = 0L;
		_coopStalls = 0L;
		_coopLog.Clear();
		if (!_startIsResync)
		{
			AutoSaveReset();
		}
		// 3+ players: only the host has a delay (its frames' lead); a player sends its commands at once.
		_runningSince = Now;
		StartError = null;
		_rttMs = -1.0;
		_auto = IsClient && Party ? null : new AutoDelay(_cDelay, Now) { Relayed = Lock is NetNextLockstep };
		_waitEpisodes = 0;
		_waitIgnored = 0;
		_waitStart = -1.0;
		_peerRate = -1.0;
		_peerRateAt = -1.0;
		_tickRate = Driver.TickRate;
		_rateWindowAt = -1.0;
		_rateMs = 0.0;
		_rateTicks = 0L;
		if (_auto != null && LockDelay != _auto.Current)
		{
			Lock.SetDelay(_auto.Current);
		}
		CoopNote(("TABMP " + TABMP.ModInfo.Version + " co-op ") + CoopRole + ", engine " + Embedded.DXVisionSource + " " + Embedded.DXVisionMd5 + "; other player " + _peer?.Remote + " (TABMP " + ((_peerVersion == "") ? (TABMP.ModInfo.Version) : _peerVersion) + "); input delay " + ((_auto != null) ? $"automatic (from {_auto.Current} ticks)" : (_cDelay + " ticks")) + (MixedBuilds ? "; CROSS-PLAY (GOG with Steam)" : "") + "; simulation " + ((Cfg.UpdateOrder == "tiles") ? $"multi-core ({((Cfg.Parallel > 0) ? Cfg.Parallel : Config.AutoThreads)} threads here)" : "single-core") + $", {Driver.TickRate} ticks a second");
	}

	/// <summary>
	/// Sends what the lockstep committed. 2 players: this player's commands for a tick (Input). 3+ players: the host's
	/// frame for a tick to every player (Frame), or a player's new commands and the tick it is running to the host (Up).
	/// </summary>
	private void CoopSendInput(long tick, List<NetCommand> cmds)
	{
		// --netnext sends its own commit/batch from NetNextLockstep.CommitFor.
		if (Lock is NetNextLockstep)
		{
			return;
		}
		if (Party)
		{
			if (HostMode)
			{
				int[] leaving = (Lock as LockstepHub)?.LeavingAt(tick) ?? Array.Empty<int>();
				PartyBroadcast(MsgType.Frame, delegate(BinaryWriter w)
				{
					w.Write(tick);
					w.Write((byte)leaving.Length);
					foreach (int p in leaving)
					{
						w.Write((byte)p);
					}
					NetCommand.WriteList(w, cmds);
				});
			}
			else
			{
				_peer?.Send(MsgType.Up, delegate(BinaryWriter w)
				{
					w.Write(tick);
					NetCommand.WriteList(w, cmds);
				});
			}
		}
		else
		{
			_peer?.Send(MsgType.Input, delegate(BinaryWriter w)
			{
				w.Write(tick);
				NetCommand.WriteList(w, cmds);
			});
		}
	}

	/// <summary>Sends this player's building ghost (<see cref="Ghosts"/>).</summary>
	public void CoopSendGhost(int player, bool on, string type, RectangleF area, bool valid, ulong bad0, ulong bad1)
	{
		if (Party && HostMode)
		{
			PartyBroadcast(MsgType.Ghost, delegate(BinaryWriter w)
			{
				Ghosts.Write(w, player, on, type, area, valid, bad0, bad1);
			});
		}
		else
		{
			_peer?.Send(MsgType.Ghost, delegate(BinaryWriter w)
			{
				Ghosts.Write(w, player, on, type, area, valid, bad0, bad1);
			});
		}
	}

	/// <summary>Sends this player's map cursor (<see cref="Cursors"/>).</summary>
	public void CoopSendCursor(int player, bool on, PointF p)
	{
		if (Party && HostMode)
		{
			PartyBroadcast(MsgType.Cursor, delegate(BinaryWriter w)
			{
				Cursors.Write(w, player, on, p);
			});
		}
		else
		{
			_peer?.Send(MsgType.Cursor, delegate(BinaryWriter w)
			{
				Cursors.Write(w, player, on, p);
			});
		}
	}

	/// <summary>Sends a map ping (<see cref="Pings"/>).</summary>
	public void CoopSendPing(int player, float x, float y)
	{
		if (Party && HostMode)
		{
			PartyBroadcast(MsgType.MapPing, delegate(BinaryWriter w)
			{
				w.Write((byte)player);
				w.Write(x);
				w.Write(y);
			});
		}
		else
		{
			_peer?.Send(MsgType.MapPing, delegate(BinaryWriter w)
			{
				w.Write((byte)player);
				w.Write(x);
				w.Write(y);
			});
		}
	}

	/// <summary>Sends this player's mayor vote (<see cref="Mayors"/>).</summary>
	public void CoopSendMayorVote(int round, int player, string id, string name)
	{
		if (Party && HostMode)
		{
			PartyBroadcast(MsgType.MayorVote, delegate(BinaryWriter w)
			{
				w.Write(round);
				w.Write((byte)player);
				w.Write(id ?? "");
				w.Write(name ?? "");
			});
		}
		else
		{
			_peer?.Send(MsgType.MayorVote, delegate(BinaryWriter w)
			{
				w.Write(round);
				w.Write((byte)player);
				w.Write(id ?? "");
				w.Write(name ?? "");
			});
		}
	}

	/// <summary>On a client this is a request. On the host it is the authoritative state sent to everyone.</summary>
	internal void RequestPause(bool paused)
	{
		if (Lock == null) return;
		if (Party && HostMode) PartyBroadcast(MsgType.PauseState, w => w.Write(paused));
		else _peer?.Send(MsgType.PauseState, w => w.Write(paused));
	}

	private void ReceivePause(bool paused, string player)
	{
		if (State != SessionState.Running || Lock == null || EndGame.Active || _hostLeftAt >= 0.0) return;
		_autoResumeAt = 0.0;
		if (DXGame.Current.Paused != paused)
		{
			SetLocalPaused(paused);
			ShowNotice(player + (paused ? " paused" : " unpaused"), 3000, "pause");
		}
		// Echo a request even if it agrees with us: the sender may have crossed another player's pause.
		if (HostMode) RequestPause(paused);
	}

	/// <summary>0.24.2: this game is over after <paramref name="tick"/>: the host tells every player, a player the host.</summary>
	public void SendGameOver(long tick, GameOverReason reason, int colony)
	{
		Action<BinaryWriter> write = delegate(BinaryWriter w)
		{
			w.Write(tick);
			w.Write((byte)reason);
			w.Write((sbyte)colony);
		};
		if (Party && HostMode)
		{
			PartyBroadcast(MsgType.GameOver, write);
		}
		else
		{
			_peer?.Send(MsgType.GameOver, write);
		}
		Log.Info($"Game over: sent to {(HostMode ? "every player" : "the host")} (after tick {tick}, {reason}, colony {colony})");
	}

	/// <summary>A checksummed tick's checksum here: keeps it, sends it to the other player(s) and compares. Old ticks are dropped.</summary>
	private void CoopChecksum(long tick, ulong hash)
	{
		_myHashes[tick] = hash;
		if (Party && HostMode)
		{
			PartyBroadcast(MsgType.Checksum, delegate(BinaryWriter w)
			{
				w.Write(tick);
				w.Write(hash);
			});
			foreach (PartyPeer item in _pp)
			{
				PartyCompare(item, tick);
			}
		}
		else
		{
			_peer?.Send(MsgType.Checksum, delegate(BinaryWriter w)
			{
				w.Write(tick);
				w.Write(hash);
			});
			CoopCompare(tick);
		}
		// Retire unmatched checks even if the last packet on a link never arrived. A check interval
		// need not divide 10 seconds at the chosen tick rate.
		if (tick >= _nextHashTrim)
		{
			_nextHashTrim = tick + 10L * Driver.TickRate;
			long cutoff = tick - 20L * Driver.TickRate;
			if (cutoff <= 0) return;
			TrimHashes(_myHashes, cutoff);
			TrimHashes(_theirHashes, cutoff);
			foreach (PartyPeer peer in _pp) TrimHashes(peer.Hashes, cutoff);
		}
	}

	private static void TrimHashes(Dictionary<long, ulong> hashes, long cutoff)
	{
		if (hashes.Count == 0) return;
		foreach (long key in hashes.Keys.Where(k => k < cutoff).ToArray()) hashes.Remove(key);
	}

	/// <summary>
	/// Compares a tick once both checksums are here. The first difference is a desync: the desync report starts and the
	/// host tries a repair, else plans a full resync (or, with automatic resync off, tells the players). Only
	/// checksummed ticks are compared (every <see cref="Config.ChecksumInterval"/> ticks), so the tick reported is the
	/// first checksummed one that differs and the states really diverged somewhere in the N ticks up to it.
	/// </summary>
	private void CoopCompare(long tick)
	{
		if (EndGame.Active || tick < _compareFrom || !_myHashes.TryGetValue(tick, out var value) || !_theirHashes.TryGetValue(tick, out var value2))
		{
			return;
		}
		_theirHashes.Remove(tick);
		_myHashes.Remove(tick);
		CoopCompared++;
		if (value == value2 && _compareFrom > _confirmedRepairFrom)
		{
			_confirmedRepairFrom = _compareFrom;
			CoopNote($"First matching checksum after repair: tick {tick}");
		}
		if (value != value2 && CoopFirstDesync < 0)
		{
			CoopFirstDesync = tick;
			QuietAutoDelay();
			string text = (Cfg.ChecksumInterval > 1)
				? $"DESYNC: the two machines' states first differ at tick {tick} (checksums every {Cfg.ChecksumInterval} ticks, so they diverged somewhere in the {Cfg.ChecksumInterval} ticks up to it; the {CoopCompared - 1} checks before it agreed)"
				: $"DESYNC: the two machines' states first differ at tick {tick} (they agreed on {CoopCompared - 1} ticks before it)";
			CoopNote(text);
			Log.Warn("Co-op: " + text);
			NetLog.Note(text);
			NetLog.Dump("desync", text);
			_resyncClock.Restart();
			DesyncDetected(tick);
			if (HostMode && Cfg.AutoResync && StartRepair(tick))
			{
				// 0.12.0: repaired in place (Repair.cs); the full resync if that fails
			}
			else if (HostMode && Cfg.AutoResync)
			{
				_resyncAt = Now + 1000.0;   // 0.11.2: was 3 s; the desync report still holds it back until it is written (DesyncReportPending)
				ShowNotice("Out of sync - resyncing...", 10000, "sync");
			}
			else
			{
				ShowNotice(HostMode ? "Out of sync - press Ctrl+Shift+R to resync" : "Out of sync - the host can resync (or press Ctrl+Shift+R)", 12000, "sync");
			}
		}
	}

	/// <summary>Adds a timestamped line to the co-op notes (coop.txt) and the log.</summary>
	public void CoopNote(string line)
	{
		_coopLog.Add(DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture) + " " + line);
		Log.Info("Co-op: " + line);
	}

	/// <summary>The co-op game ended: writes the summary and coop.txt, says Bye (unless the other player left or it's a resync), resets.</summary>
	private void CoopEnd(string why)
	{
		if (State == SessionState.Running)
		{
			string[] array = new string[8];
			string arg = why;
			array[0] = $"session ended ({arg}) at tick {Driver.TicksRun - 1}: {CoopCompared} ticks compared, ";
			array[1] = SimulationError != null ? "SIMULATION FAILED" : CoopFirstDesync >= 0 ? $"first desync at tick {CoopFirstDesync}" : CoopCompared > 0 ? "ALL MATCHED" : "NO CHECKS";
			array[2] = $"; frames waiting for the other player {_coopStalls}; ";
			array[3] = ((_auto != null && Lock != null) ? $"input delay automatic: now {LockDelay} ticks ({(double)LockDelay * Driver.TickMs:0} ms), {_auto.Lowest}..{_auto.Highest} ticks, {_auto.Changes} changes, the other players' changes seen {LockGaps}; " : "");
			array[4] = "round trip ";
			array[5] = ((_rttMs < 0.0) ? "?" : (_rttMs.ToString("0") + " ms"));
			array[6] = "; ";
			// every connection of this process (3+ players: the host has one per player)
			array[7] = $"sent {Interlocked.Read(ref Peer.TotalMessagesSent)} messages / {Interlocked.Read(ref Peer.TotalBytesSent) / 1024} KB in {Interlocked.Read(ref Peer.TotalWrites)} writes, received {Interlocked.Read(ref Peer.TotalMessagesReceived)} / {Interlocked.Read(ref Peer.TotalBytesReceived) / 1024} KB";
			CoopNote(string.Concat(array));
			// 0.25.18: what the drawing did this game, in coop.txt and the log (it was only in a replay's report)
			if (!Party)
			{
				CoopNote(ClockSync.Summary);
			}
			CoopNote("players' units drawn between ticks (client simulation): " + ClientSim.Summary);
			CoopNote("move prediction (this player's move orders drawn at the click): " + ClientSim.PredictSummary);
			if (_runDir != null)
			{
				try
				{
					File.WriteAllLines(Path.Combine(_runDir, "coop.txt"), _coopLog);
				}
				catch
				{
				}
			}
			// 0.20.0: the game is closing - the run's text files (coop.txt just written) go to the other players before the
			// goodbye (the host drops the connection when it gets it)
			if (_closing)
			{
				try
				{
					GameLogs.OnSessionEnd(IsClient ? _recDir : _runDir);
					GameLogs.FinalFlush(HostMode, GameLogSend);
				}
				catch
				{
				}
			}
			// the host's goodbye says whether it left the game (the clients save it and go back to the launcher)
			string bye = HostByeText(why);
			if (_peer != null && _peer.Connected && !why.StartsWith("the other player") && !why.StartsWith("resync") && !why.StartsWith(HostLeftBye))
			{
				_peer.Send(MsgType.Bye, delegate(BinaryWriter w)
				{
					w.Write(bye);
				});
			}
			if (Party && HostMode && !why.StartsWith("resync"))
			{
				PartyBroadcast(MsgType.Bye, delegate(BinaryWriter w)
				{
					w.Write(bye);
				}, null, welcomedToo: true);
			}
			foreach (PartyPeer item in _pp)
			{
				item.InGame = false;
			}
		}
		CoopResetForNextGame();
	}

	/// <summary>Client: the start state files received since the last SyncStart (the receiving stage's progress).</summary>
	private readonly HashSet<string> _rxFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

	/// <summary>The start state files' shares of the transfer, by their usual sizes (the save is most of it).</summary>
	private static readonly Dictionary<string, float> RxWeight = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase)
	{
		{ "header.txt", 0.02f },
		{ "session.zxsav", 0.6f },
		{ "session.zxcheck", 0.03f },
		{ "start.bin", 0.25f },
		{ "grid.bin", 0.1f }
	};

	/// <summary>
	/// The client's loading stages (names and shares of the bar), in order. The shares follow the time each stage
	/// takes (the median of 10 co-op starts, 0.24.6-0.24.10: waiting for the host 26 s - the host prepares and reloads
	/// the map meanwhile -, receiving 3 s, loading 15 s, receiving the rest 12 s, waiting for the others 4 s, of 62 s),
	/// with a sliver at least for the quick ones so each still shows. "Receiving the rest" is skipped when it arrived
	/// before the save was loaded.
	/// </summary>
	private static readonly (string name, float weight)[] ClientStages = new(string, float)[7]
	{
		("Connecting", 0.02f),
		("Checking versions", 0.02f),
		("Waiting for the host", 0.38f),
		("Receiving the game", 0.06f),
		("Loading the game", 0.25f),
		("Receiving world data", 0.17f),
		("Waiting for other players", 0.1f)
	};

	/// <summary>
	/// The host's loading stages (names and shares of the bar), in order, by the time each takes (the median of 10
	/// co-op starts: preparing the map 25 s, saving 0.7 s, reloading 25 s, waiting for players a moment when they're in
	/// the party already, the players loading 9 s, of 60 s), with a sliver at least for the quick ones.
	/// </summary>
	private static readonly (string name, float weight)[] HostStages = new(string, float)[5]
	{
		("Preparing the map", 0.4f),
		("Saving the world", 0.03f),
		("Loading the shared world", 0.4f),
		("Waiting for players", 0.02f),
		("Players ready", 0.15f)
	};

	/// <summary>The loading stages' shares of the bar (the order of <see cref="LoadStage"/>'s stages; they add up to 1).</summary>
	public float StageWeight(int stage)
	{
		(string name, float weight)[] list = HostMode ? HostStages : ClientStages;
		return (stage >= 0 && stage < list.Length) ? list[stage].weight : 0f;
	}

	/// <summary>
	/// A co-op player before their first game start (the loading screen): the current stage's short name, how far along
	/// the whole start is (0 to 1: the finished stages' shares plus the current one's measured part), the stage's number
	/// and the number of stages, and whether starting failed (refused, wrong password, the network, saving or loading
	/// failed; the name is then the reason).
	/// </summary>
	public string LoadStage(out float progress, out bool failed, out int stage, out int stages)
	{
		failed = false;
		string status = StartError ?? Status ?? "";
		(string name, float weight)[] list = HostMode ? HostStages : ClientStages;
		stages = list.Length;
		if (status.StartsWith("The host refused", StringComparison.Ordinal) || status.StartsWith("The host couldn't start", StringComparison.Ordinal) || status.StartsWith("Can't join", StringComparison.Ordinal) || status.StartsWith("Co-op: network start failed", StringComparison.Ordinal) || status.StartsWith("Loading failed", StringComparison.Ordinal) || status.StartsWith("Loading the start state failed", StringComparison.Ordinal) || status.StartsWith("Recording failed", StringComparison.Ordinal) || status.StartsWith("Couldn't start", StringComparison.Ordinal))
		{
			failed = true;
			progress = 0f;
			stage = 0;
			return status;
		}
		if (State == SessionState.Running)
		{
			progress = 1f;
			stage = stages;
			return "All players in sync";
		}
		float sub;
		string count = null;
		if (HostMode)
		{
			stage = HostStage(out sub, out count);
		}
		else
		{
			stage = ClientStage(out sub);
		}
		progress = 0f;
		for (int i = 0; i < stage; i++)
		{
			progress += list[i].weight;
		}
		progress += list[stage].weight * Math.Max(0f, Math.Min(1f, sub));
		return (count == null) ? list[stage].name : (list[stage].name + " (" + count + ")");
	}

	/// <summary>The client's stage (see <see cref="ClientStages"/>) and how far into it.</summary>
	private int ClientStage(out float sub)
	{
		sub = 0f;
		if (_peer == null || !_peer.Connected)
		{
			return 0;
		}
		if (!_helloDone)
		{
			return 1;
		}
		if (_coopWait == 2)
		{
			return 6;
		}
		if (_beginPending)
		{
			// the save came early and is loaded: the rest of the start state (start.bin, grid.bin) is still coming
			sub = (RxDone("start.bin") + RxDone("grid.bin")) / (RxWeight["start.bin"] + RxWeight["grid.bin"]);
			return 5;
		}
		if (_coopFilesReady || _replayLoadStarted || State == SessionState.Loading)
		{
			sub = LoadPart();
			return 4;
		}
		if (_recDir != null)
		{
			// the save's files (and, unless it comes early, the rest too) by their shares of the transfer
			float all = _coopEarly ? (RxWeight["header.txt"] + RxWeight["session.zxsav"] + RxWeight["session.zxcheck"]) : 1f;
			float done = 0f;
			foreach (string f in _rxFiles)
			{
				done += RxDone(f);
			}
			sub = done / all;
			return 3;
		}
		return 2;
	}

	/// <summary>A received start state file's share of the transfer (0 if not received).</summary>
	private float RxDone(string file)
	{
		return (_rxFiles.Contains(file) && RxWeight.TryGetValue(file, out float w)) ? w : 0f;
	}

	/// <summary>
	/// How far a level load is (0 to 1), from the steps it goes through: waiting for the main menu to settle, the
	/// game's load requested, the scene changing, the level shown, its setup done, then stable for 15 frames.
	/// </summary>
	private float LoadPart()
	{
		if (_levelShownPending)
		{
			return 0.55f + (LevelSetupDone ? 0.2f : 0f) + 0.25f * Math.Min(1f, _stableFrames / 15f);
		}
		if (_pendingLoad != null)
		{
			return 0.1f * Math.Min(1f, _menuFrames / 45f);
		}
		bool changing = _changingScene != null && DXGame.Current != null && (bool)_changingScene.GetValue(DXGame.Current);
		if (changing)
		{
			return 0.35f;
		}
		return (_loadRequestedAt >= 0.0) ? 0.2f : 0.1f;
	}

	/// <summary>The host's stage (see <see cref="HostStages"/>), how far into it, and the players counted in it.</summary>
	private int HostStage(out float sub, out string count)
	{
		sub = 0f;
		count = null;
		int others = Party ? PartyWaitTarget : 1;
		if (_coopWait == 2)
		{
			int loaded = Party ? _pp.Count((PartyPeer p) => p.Loaded && p.P.Connected) : 0;
			int sent = Party ? Math.Max(1, _pp.Count((PartyPeer p) => p.Sent && p.P.Connected)) : 1;
			sub = (float)loaded / sent;
			count = loaded + " of " + sent;
			return 4;
		}
		if (_coopWait == 1)
		{
			int connected = Party ? _pp.Count((PartyPeer p) => p.Welcomed && p.P.Connected) : (_helloDone ? 1 : 0);
			sub = (float)connected / others;
			count = connected + " of " + others;
			return 3;
		}
		if (State == SessionState.Loading)
		{
			sub = LoadPart();
			return 2;
		}
		if (State == SessionState.Saving)
		{
			return 1;
		}
		sub = InLevel() ? LoadPart() : LoadPart() * 0.5f;
		return 0;
	}

	/// <summary>Forgets the desync report's state.</summary>
	private void DesyncReset()
	{
		_dumpTick = -1L;
		_desyncTick = -1L;
		_mySnapD = (_theirSnapD = null);
		_myDeep = null;
		_theirDeep = null;
		_theirDeepTick = (_theirSnapTick = (_myDeepTick = -1L));
		_reportDone = false;
		_reportSlot = -1;
		_reportWho = "the other player";
	}

	/// <summary>
	/// Starts the desync report (2-player games): keeps this game's snapshot of the desync tick (the client sends it to
	/// the host) and plans a field dump <see cref="DumpLag"/> ticks later (or now, if that tick has already run). The
	/// dump is taken at the first checksummed tick at or after that one (checksums are compared every
	/// <see cref="Config.ChecksumInterval"/> ticks), so the two machines' dumps can be up to that many ticks apart.
	/// </summary>
	private void DesyncDetected(long tick)
	{
		// 0.20.1: a player of a 3+ player game sends its material to the host as well (the host compares with the first
		// player whose checksum differed: PartyDesyncDetected)
		if ((!Party || IsClient) && _peer != null)
		{
			_desyncTick = tick;
			long val = Lock?.NextTick ?? tick;
			_dumpTick = Math.Max(tick + DumpLag, val);
			if (_dumpTick != tick + DumpLag)
			{
				Log.Warn($"Desync report: tick {tick + DumpLag} has already run here - the field dump is taken at tick {_dumpTick} (the other machine's may be at another tick)");
			}
			Checksum.Snapshot snapshot = Checksum.Get(tick);
			if (snapshot != null)
			{
				_mySnapD = Checksum.Serialize(snapshot);
			}
			else
			{
				Log.Warn($"Desync report: this machine no longer has its snapshot of tick {tick}");
			}
			Log.Info($"Desync report: positions of tick {tick} kept (the first checksummed tick that differed); field dump at the end of tick {_dumpTick}, or the first checksummed tick after it");
			if (IsClient && _mySnapD != null)
			{
				SendDump(1, tick, _mySnapD);
			}
			TryReport();
		}
	}

	/// <summary>After every checksummed tick: runs a pending desync test, and takes the desync report's field dump when its tick is reached.</summary>
	private void DesyncAfterTick(long tick)
	{
		// 0.25.1: only checksummed ticks pass here, so the test's nudge lands at the first one at or after its tick
		if (IsClient && Cfg.TestDesync >= 0 && !_testDesyncDone && tick >= Cfg.TestDesync)
		{
			_testDesyncDone = true;
			TestNudge(tick);
		}
		if (_testNudge != 0)
		{
			int kind = _testNudge;
			_testNudge = 0;
			NoteTestNudge();
			if (kind == 1) TestNudge(tick); else if (kind == 2) TestWood(tick); else TestOrder(tick);
		}
		if (_dumpTick >= 0 && _myDeep == null && tick >= _dumpTick)
		{
			Stopwatch stopwatch = Stopwatch.StartNew();
			Dictionary<ulong, string> dictionary;
			try
			{
				QuietAutoDelay();
				dictionary = StateDump.Take();
			}
			catch (Exception e)
			{
				Log.Error("Desync report: field dump failed", e);
				_dumpTick = -1L;
				return;
			}
			_myDeep = dictionary;
			_myDeepTick = tick;
			Log.Info($"Desync report: field dump of {dictionary.Count} entities at the end of tick {tick} ({stopwatch.ElapsedMilliseconds} ms)");
			if (IsClient)
			{
				byte[] array = StateDump.Pack(dictionary);
				SendDump(2, tick, array);
				Log.Info($"Desync report: sent the field dump to the host ({array.Length / 1024} KB)");
			}
			TryReport();
		}
	}

	/// <summary>0.12.3 Ctrl+Shift+O: a move order for one of the player's units, run on this machine only (not sent
	/// through the lockstep) - a desync in orders, behaviour and path finding, which grows as the unit walks.</summary>
	private void TestOrder(long tick)
	{
		try
		{
			string[] kinds = { "Ranger", "Soldier", "Sniper", "Lucifer", "Thanatos", "Titan", "Executor", "Mutant" };
			DXEntity unit = (from e in Engine.Entities(DXGame.Current)
				where e != null && !e.Disposed && !SimContext.IsPrivate(e.ID)
				let n = G.ReadableTypeName(e.GetType()) ?? ""
				where kinds.Any(k => n.Contains(k))
				orderby e.ID
				select e).FirstOrDefault();
			if (unit == null)
			{
				Log.Warn("Test order: no unit of yours to move (rangers, soldiers, ...)");
				ShowNotice("TEST: no unit to give the order to", 4000);
				return;
			}
			PointF to = new PointF(unit.Position.X + 4f, unit.Position.Y + 4f);
			var snap = new HudSnapshot
			{
				Selection = new ulong[1] { unit.ID },
				MousePoint = to,
				MouseCell = new Point((int)to.X, (int)to.Y)
			};
			var cmd = new NetCommand { Player = (byte)Me, Kind = (ushort)CmdKind.HudRightClick, Data = snap.Serialize(), Seq = 999999u };
			using (SimContext.Enter())
			{
				SimContext.Reseed(3235774464uL + 999999uL, (ulong)Me);
				Replay.Execute(cmd, Me);
			}
			Log.Info($"Test order: {G.ReadableTypeName(unit.GetType())} #{unit.ID:X} told to walk to {to.X:F1},{to.Y:F1} after tick {tick} on this machine only");
		}
		catch (Exception e)
		{
			Log.Error("Test key (order)", e);
		}
	}

	/// <summary>0.11.2 Ctrl+Shift+G: +10 wood on this machine only (a colony value).</summary>
	private void TestWood(long tick)
	{
		try
		{
			object ls = Hud.LevelState();
			FieldInfo f = G.F("ZX.ZXLevelState::int_2");
			if (ls == null || f == null) { Log.Warn("Test key: no level state"); return; }
			using (SimContext.Enter())
			{
				f.SetValue(ls, (int)f.GetValue(ls) + 10);
			}
			Log.Info($"Test key: +10 wood after tick {tick} on this machine only");
		}
		catch (Exception e)
		{
			Log.Error("Test key (wood)", e);
		}
	}

	/// <summary>Ctrl+Shift+D / --test-desync: moves the lowest-id zombie on this machine only (a forced desync).</summary>
	private void TestNudge(long tick)
	{
		try
		{
			DXEntity dXEntity = (from e in Engine.Entities(DXGame.Current)
				where e != null && !e.Disposed && !SimContext.IsPrivate(e.ID) && (G.ReadableTypeName(e.GetType()) ?? "").Contains("Zombie")
				orderby e.ID
				select e).FirstOrDefault();
			if (dXEntity == null)
			{
				Log.Warn("Test desync: no zombie to move");
				return;
			}
			using (SimContext.Enter())
			{
				// 0.11.2: the physics body too - moving only the entity, the next physics step put it back
				PointF to = new PointF(dXEntity.Position.X + 0.75f, dXEntity.Position.Y);
				dXEntity.Position = to;
				DXPhysicBody body = dXEntity.Body;
				if (body != null && body.Handle != IntPtr.Zero)
				{
					body.TeleportTo(to);
				}
			}
			Log.Info($"Test desync: moved zombie #{dXEntity.ID:X} after tick {tick} on this machine only");
		}
		catch (Exception e2)
		{
			Log.Error("--test-desync", e2);
		}
	}

	/// <summary>Enqueue in simulation order. Peer owns the asynchronous writer, including for large dumps.</summary>
	private void SendDump(byte kind, long tick, byte[] bytes)
	{
		_peer?.Send(MsgType.DesyncDump, delegate(BinaryWriter w)
		{
			w.Write(kind);
			w.Write(tick);
			w.Write(bytes.Length);
			w.Write(bytes);
		});
	}

	/// <summary>A DesyncDump message: kinds 1-2 are the desync report's material (host), 3 and up the repair's.</summary>
	private void OnDesyncDump(BinaryReader r)
	{
		byte b = r.ReadByte();
		long num = r.ReadInt64();
		int num2 = r.ReadInt32();
		if (num2 < 0 || num2 > 62914560)
		{
			return;
		}
		byte[] array = r.ReadBlock(num2);
		if (b >= 3)
		{
			OnRepairMsg(b, num, array);
			return;
		}
		if (HostMode)
		{
			OnDesyncMaterial(b, num, array);
		}
	}

	/// <summary>Host: a piece of the desync report's material from the other player (1 positions, 2 field dump).</summary>
	private void OnDesyncMaterial(byte b, long num, byte[] array)
	{
		switch (b)
		{
		case 1:
			_theirSnapD = array;
			_theirSnapTick = num;
			break;
		case 2:
			_theirDeep = array;
			_theirDeepTick = num;
			break;
		}
		Log.Info(string.Format("Desync report: {0}'s {1} of tick {2} arrived ({3} KB)", _reportWho, (b == 1) ? "positions" : "field dump", num, array.Length / 1024));
		TryReport();
	}

	/// <summary>Host: the resync waits for the desync report, at most <see cref="ReportWaitMs"/> after its planned time.</summary>
	private bool DesyncReportPending(double resyncAt)
	{
		if (HostMode && _desyncTick >= 0 && !_reportDone)
		{
			return Now < resyncAt + 8000.0;
		}
		return false;
	}

	/// <summary>Host: writes the desync report once both field dumps are here (and the snapshots, unless the resync is due).</summary>
	private void TryReport()
	{
		if (!HostMode || _reportDone || _desyncTick < 0 || _myDeep == null || _theirDeep == null || (_theirSnapD == null && _mySnapD != null && Now < _resyncAt))
		{
			return;
		}
		_reportDone = true;
		try
		{
			WriteReport();
		}
		catch (Exception e)
		{
			Log.Error("Desync report failed", e);
		}
	}

	/// <summary>Writes desync-report-&lt;tick&gt;.txt: the snapshot diff at the desync tick and the field diff at the dump tick.</summary>
	private void WriteReport()
	{
		StringBuilder stringBuilder = new StringBuilder();
		stringBuilder.AppendLine(string.Format("TABMP {0} desync report ({1} build), {2:yyyy-MM-dd HH:mm:ss}", (TABMP.ModInfo.Version), ModInfo.Build.Name, DateTime.Now));
		stringBuilder.AppendLine((Cfg.ChecksumInterval > 1)
			? $"The checksums first differed at tick {_desyncTick} (compared every {Cfg.ChecksumInterval} ticks, so the states diverged somewhere in the {Cfg.ChecksumInterval} ticks up to it). 'mine' is the host, 'theirs' {_reportWho}."
			: $"The checksums first differed at tick {_desyncTick}. 'mine' is the host, 'theirs' {_reportWho}.");
		stringBuilder.AppendLine();
		stringBuilder.AppendLine($"== Entity positions at tick {_desyncTick} (what the checksum saw first)");
		if (_mySnapD != null && _theirSnapD != null && _theirSnapTick == _desyncTick)
		{
			WriteTypes();
			Dictionary<int, string> types = ((_runDir != null) ? RunFiles.ReadTypes(_runDir) : new Dictionary<int, string>());
			stringBuilder.Append(RunFiles.DiffSnaps(RunFiles.ParseSnap(_mySnapD), RunFiles.ParseSnap(_theirSnapD), types, "host", "client", 60, Checksum.GlobalNames));
		}
		else
		{
			stringBuilder.AppendLine((_mySnapD == null) ? "(the host no longer had its snapshot of that tick)" : "(the other player's snapshot didn't arrive)");
		}
		stringBuilder.AppendLine();
		stringBuilder.AppendLine($"== Fields at the end of tick {_myDeepTick}" + ((_theirDeepTick != _myDeepTick) ? $" (host) / {_theirDeepTick} (client) - NOT THE SAME TICK, expect extra differences" : ""));
		Dictionary<ulong, string> theirs = StateDump.Unpack(_theirDeep);
		string value = StateDump.Diff(_myDeep, theirs, 40);
		stringBuilder.Append(value);
		string text = $"desync-report-{_desyncTick}.txt";
		if (_runDir != null)
		{
			File.WriteAllText(Path.Combine(_runDir, text), stringBuilder.ToString());
		}
		string[] source = stringBuilder.ToString().Split('\n');
		Log.Info("Desync report (" + text + "):\n" + string.Join("\n", source.Take(80)));
		CoopNote("desync report written: " + text + " (" + source.FirstOrDefault((string l) => l.StartsWith("Deep state diff"))?.Trim() + ")");
	}

	/// <summary>Short-hands for reflection on the game's types.</summary>
	private static Type T(string n)
	{
		return G.T(n);
	}

	private static object Prop(object o, string name)
	{
		return o?.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(o);
	}

	private static void SetProp(object o, string name, object v)
	{
		o.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).SetValue(o, v);
	}

	/// <summary>The game's map themes (ZXMapTheme::smethod_2), by theme type.</summary>
	private static IDictionary Themes()
	{
		return G.M("ZX.GameSystems.ZXMapTheme::smethod_2").Invoke(null, null) as IDictionary;
	}

	/// <summary>A theme's name, or "map N".</summary>
	private static string ThemeName(int type)
	{
		try
		{
			foreach (DictionaryEntry item in Themes())
			{
				if (Convert.ToInt32(item.Key) == type)
				{
					return (Prop(item.Value, "Name") as string) ?? item.Key.ToString();
				}
			}
		}
		catch
		{
		}
		return "map " + type;
	}

	/// <summary>Host: the start of the goodbye that tells the joining players this game couldn't start (the reason follows).</summary>
	private const string StartFailedBye = "the host couldn't start the game: ";

	/// <summary>Host: when the joining players were last told that the game couldn't start (Now).</summary>
	private double _startFailedToldAt = -1.0;

	/// <summary>
	/// Host whose game couldn't start (a locked map, a save that won't load...): every 2 s, the players connected so far
	/// (and those who connect later) are told why, so their loading screen shows it instead of waiting for the host.
	/// </summary>
	private void TellStartFailed()
	{
		string status = Status ?? "";
		if (!HostMode || !status.StartsWith("Couldn't start", StringComparison.Ordinal) || Now < _startFailedToldAt)
		{
			return;
		}
		_startFailedToldAt = Now + 2000.0;
		string why = StartFailedBye + status.Substring("Couldn't start".Length).TrimStart(':', ' ');
		Action<BinaryWriter> write = delegate(BinaryWriter w)
		{
			w.Write(why);
		};
		if (Party)
		{
			PartyBroadcast(MsgType.Bye, write, null, welcomedToo: true);
		}
		else if (_peer != null && _peer.Connected && _helloDone)
		{
			_peer.Send(MsgType.Bye, write);
		}
	}

	/// <summary>
	/// Every frame in the menu: writes the game info for the launcher once (save folder, map themes), and on a host
	/// started with a game to host (--host-game new/load) starts it once the main menu has settled for 60 frames.
	/// </summary>
	private void HostSetupPump()
	{
		if (MenuShown && !_infoWritten && !InLevel())
		{
			_infoWritten = true;
			try
			{
				List<(int, string, bool, int, string)> list = new List<(int, string, bool, int, string)>();
				bool flag = default(bool);
				foreach (DictionaryEntry item3 in Themes())
				{
					int item = Convert.ToInt32(item3.Key);
					string item2 = (Prop(item3.Value, "Name") as string) ?? item3.Key.ToString();
					object obj = Prop(item3.Value, "Locked");
					int num;
					if (obj is bool)
					{
						flag = (bool)obj;
						num = 1;
					}
					else
					{
						num = 0;
					}
					list.Add((item, item2, (byte)((uint)num & (flag ? 1u : 0u)) != 0, Convert.ToInt32(Prop(item3.Value, "Order") ?? ((object)0)), (Prop(item3.Value, "Description") as string) ?? ""));
				}
				GameInfo.Write(Cfg.ModDir, SaveDir(), list);
				Log.Info(string.Format("Game info for the launcher: save folder {0}, {1} map themes ({2})", SaveDir(), list.Count, string.Join(", ", list.Select(((int, string, bool, int, string) t) => t.Item2 + (t.Item3 ? " (locked)" : "")))));
			}
			catch (Exception ex)
			{
				Log.Warn("Writing the game info for the launcher failed: " + (ex.InnerException ?? ex).Message);
			}
		}
		TellStartFailed();
		if (_coopNetFailed && HostMode)
		{
			if (Now >= _coopNetRetryAt)
			{
				_coopNetRetryAt = Now + 10000.0;
				Log.Info("Co-op: the host network didn't start (" + Status + ") - trying again");
				CoopInit();
			}
			return;
		}
		// The automatic start is the host's job in co-op; --bench also starts a recording by itself (there is no host
		// there, and a plain game has no session at all - Bench drives that one).
		if (_autoDone || (Cfg.Mode != Mode.Host && !(Bench.Enabled && Cfg.Mode == Mode.Record)) || State != 0)
		{
			return;
		}
		if (!MenuShown || InLevel())
		{
			_autoSettle = 0;
			return;
		}
		if (_changingScene == null)
		{
			_changingScene = G.F("Class39::bool_7");
		}
		if ((bool)_changingScene.GetValue(DXGame.Current))
		{
			_autoSettle = 0;
		}
		else if (++_autoSettle >= 60)
		{
			_autoDone = true;
			if (Cfg.HostGame == "load")
			{
				HostLoadSave();
			}
			else if (Cfg.HostGame == "custom")
			{
				HostCustomLevel();
			}
			else
			{
				HostNewSurvival();
				// the launcher's map preview waits for this process: a map that can't be made ends it (exit code 3, the
				// reason in the log) instead of leaving a hidden game at the main menu
				if (!string.IsNullOrEmpty(Cfg.MapPreview) && (Status ?? "").StartsWith("Couldn't start", StringComparison.Ordinal))
				{
					Log.Warn("Map preview: no map made (" + Status + ")");
					Environment.Exit(3);
				}
			}
		}
	}

	/// <summary>
	/// Every frame: after a co-op game started from the launcher has ended (<see cref="_launcherDue"/>), the game closes
	/// and the launcher opens again once the main menu has been steady for 60 frames - unless the host's next game is
	/// already coming (a joining player) or a load is on its way.
	/// </summary>
	private void BackToLauncherPump()
	{
		if (!_launcherDue)
		{
			return;
		}
		if (IsClient && (_coopFilesReady || _replayLoadStarted))
		{
			_launcherDue = false;
			return;
		}
		if (State != SessionState.Idle || !MenuShown || InLevel() || _pendingLoad != null || _incomingResync)
		{
			_launcherSettle = 0;
			return;
		}
		if (_changingScene == null)
		{
			_changingScene = G.F("Class39::bool_7");
		}
		if ((bool)_changingScene.GetValue(DXGame.Current))
		{
			_launcherSettle = 0;
		}
		else if (++_launcherSettle >= 60)
		{
			_launcherDue = false;
			Log.Info("Co-op: the game is over and the main menu is back - opening the launcher");
			MainMenu.Restart("launcher");
		}
	}

	/// <summary>Host setup: loads the save named in the config.</summary>
	private void HostLoadSave()
	{
		string hostSave = Cfg.HostSave;
		Log.Info("Game setup: loading the save " + hostSave);
		ShowNotice("Loading " + hostSave + "...", 8000);
		try
		{
			G.M("Class39::method_30").Invoke(DXGame.Current, new object[1] { hostSave });
		}
		catch (Exception ex)
		{
			Log.Error("Game setup: loading the save failed", ex.InnerException ?? ex);
			Status = "Couldn't start: loading " + hostSave + " failed - choose another game in the launcher";
			ShowNotice(Status);
		}
	}

	/// <summary>
	/// Host setup: starts a new survival game with the launcher's theme, duration, population, name and (optional) seed,
	/// doing what the game's survival window does (game state, level state, random-level parameters, then the map
	/// generation inside the game's loading screen).
	/// </summary>
	private void HostNewSurvival()
	{
		Ownership.Reset();
		Colonies.Reset();
		WaveSplit.Reset();
		ColonySaves.Clear();
		try
		{
			int durIdx = SeedBook.DurationIndex(Cfg.NewDuration);
			int popIdx = SeedBook.PopulationIndex(Cfg.NewPopulation);
			Type enumType = T("ZX.ZXMapThemeType");
			IDictionary dictionary = Themes();
			object theme = null;
			foreach (DictionaryEntry item in dictionary)
			{
				if (Convert.ToInt32(item.Key) == Cfg.NewTheme)
				{
					theme = item.Value;
				}
			}
			if (theme == null)
			{
				Log.Warn($"Game setup: map theme {Cfg.NewTheme} isn't in this game");
				Status = "Couldn't start: that map isn't available - choose another in the launcher";
				ShowNotice(Status);
				return;
			}
			object obj = Prop(theme, "Locked");
			bool flag = default(bool);
			int num;
			if (obj is bool)
			{
				flag = (bool)obj;
				num = 1;
			}
			else
			{
				num = 0;
			}
			if (((uint)num & (flag ? 1u : 0u)) != 0)
			{
				Log.Warn("Game setup: map theme " + Prop(theme, "Name")?.ToString() + " is locked for this account");
				Status = string.Format("Couldn't start: the map \"{0}\" is still locked on this account - choose another in the launcher", Prop(theme, "Name"));
				ShowNotice(Status);
				return;
			}
			string name = (string.IsNullOrWhiteSpace(Cfg.NewGameName) ? GameName.Auto(Prop(theme, "Name")?.ToString()) : Cfg.NewGameName.Trim());
			int result;
			int? fixedSeed = (int.TryParse(Cfg.NewSeed, out result) ? new int?(result) : null);
			DXGame game = DXGame.Current;
			Type gsType = T("ZX.ZXGameState");
			Type lsType = T("ZX.ZXLevelState");
			T("ZX.ZXGameAccount");
			Type type = T("ZX.GameSystems.ZXRandomLevelParams");
			object account = G.M("ZX.ZXGameAccount::smethod_0").Invoke(null, null);
			object p = Prop(account, "LastRandomLevelParams") ?? Activator.CreateInstance(type, nonPublic: true);
			SetProp(p, "ThemeType", Enum.ToObject(enumType, Cfg.NewTheme));
			SetProp(p, "FactorGameDuration", SeedBook.Durations[durIdx]);
			SetProp(p, "FactorZombiePopulation", SeedBook.Populations[popIdx]);
			MethodInfo methodInfo = G.M("Class39::method_33");
			Type type2 = T("Class54");
			MethodInfo dxLoad = typeof(DXSystem).GetMethods(BindingFlags.Static | BindingFlags.Public).First((MethodInfo m) => m.Name == "Load" && m.IsGenericMethodDefinition && m.GetParameters().Length == 1).MakeGenericMethod(type2);
			PropertyInfo sysProp = T("Class39").GetProperty("CurrentGameSystem", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
			int usedSeed = 0;
			Action action = delegate
			{
				object obj2 = Activator.CreateInstance(gsType, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, new object[1] { name }, null);
				G.M("ZX.ZXGameState::smethod_1").Invoke(null, new object[1] { obj2 });
				SetProp(obj2, "GameMode", Enum.Parse(T("ZX.ZXGameModeType"), "Survival"));
				SetProp(obj2, "SurvivalModeParams", p);
				object obj3 = Activator.CreateInstance(lsType, nonPublic: true);
				G.M("ZX.ZXLevelState::smethod_1").Invoke(null, new object[1] { obj3 });
				G.M("ZX.ZXLevelState::vmethod_1").Invoke(obj3, null);
				sysProp.SetValue(game, dxLoad.Invoke(null, new object[1] { false }));
				usedSeed = fixedSeed ?? DXRandom.Global.NextSignedInt();
				SetProp(p, "Seed", usedSeed);
				SetProp(p, "Name", name);
				// 0.16.0: the map size (Config.MapScale: x1-x2 the vanilla area); 0.22.0: x colonies / 2 with 3 or 4 colonies.
				SetProp(p, "NCells", SeedBook.CellsFor(Cfg.MapScale, MultiColony.Count(Cfg)));
				// The game's difficulty is the lower of the duration and population steps.
				SetProp(p, "DifficultyType", Enum.ToObject(T("ZX.GameSystems.ZXSurvivalDifficultyType"), Math.Min(durIdx, popIdx)));
				SetProp(account, "LastRandomLevelParams", p);
				G.M("Class39::method_16").Invoke(game, new object[2] { true, true });
				// 0.19.1: zombies on larger maps: the theme's extras scaled for the making, the zombie layer after it.
				Action undoExtras = (MultiColony.On(Cfg) ? MultiColony.BeforeGenerate(p, Cfg) : ZombieScale.BeforeGenerate(p, Cfg));
				object obj4;
				try
				{
					obj4 = G.M("Class44::smethod_1", "ZX.GameSystems.ZXRandomLevelParams").Invoke(null, new object[1] { p });
				}
				finally
				{
					undoExtras?.Invoke();
				}
				if (MultiColony.On(Cfg))
				{
					MultiColony.AfterGenerate(obj4, p, usedSeed, Cfg);
				}
				else
				{
					ZombieScale.AfterGenerate(obj4, p, usedSeed, Cfg);
				}
				// 0.19.0: the zombie population report (map-report-*.txt beside the log; read-only).
				MapReport.Write(obj4, p, usedSeed);
				// the map's picture for the launcher (its recent maps, its preview); the preview run asks for one and closes
				string preview = SeedBook.PreviewPath(Cfg.ModDir, Cfg.NewTheme, usedSeed, Cfg.NewDuration, Cfg.NewPopulation, SeedBook.CellsFor(Cfg.MapScale, MultiColony.Count(Cfg)));
				MapPreview.Write(obj4, Cfg.NewTheme, string.IsNullOrEmpty(Cfg.MapPreview) ? preview : Cfg.MapPreview, overwrite: !string.IsNullOrEmpty(Cfg.MapPreview));
				if (Cfg.QuitAfterMap)
				{
					Log.Info("Quitting: the map is made and reported (--quit-after-map)");
					Environment.Exit(0);
				}
				G.M("Class54::method_5").Invoke(sysProp.GetValue(game), new object[1] { obj4 });
				Log.Info(string.Format("Game setup: new survival game \"{0}\": {1}, {2}, {3}, seed {4}{5}, map size {6}", name, Prop(theme, "Name"), SeedBook.DurationText(SeedBook.Durations[durIdx]), SeedBook.PopulationNames[popIdx], usedSeed, fixedSeed.HasValue ? " (chosen)" : " (random)", SeedBook.MapSizeText(Cfg.MapScale, MultiColony.Count(Cfg))));
			};
			Action action2 = delegate
			{
				G.M("Class54::vmethod_0").Invoke(sysProp.GetValue(game), null);
			};
			Log.Info("Game setup: starting a new survival game from the launcher's settings");
			ShowNotice(string.Format("Creating the map: {0}, {1}, {2}", Prop(theme, "Name"), SeedBook.DurationText(SeedBook.Durations[durIdx]), SeedBook.PopulationNames[popIdx]), 10000);
			methodInfo.Invoke(game, new object[5] { 20, action, action2, null, true });
		}
		catch (Exception ex)
		{
			Log.Error("Game setup: starting the new game failed", ex.InnerException ?? ex);
			Status = "Couldn't start the game - try again from the launcher";
			ShowNotice(Status);
		}
	}

	/// <summary>
	/// Host setup: starts the custom level named in the config (Config.CustomLevel: a .TABLevel file made in the game's
	/// editor, or a Steam Workshop item's), doing what the Play button of the game's own custom level window does
	/// (Class49::method_3): the level's header and the level are read from the file; then, inside the game's loading
	/// screen, a game state in custom level mode and a level state that knows the level's file are made, and the level
	/// is given to the level system - after a random map has been made for it when the level asks for one. From there
	/// it is a new game like any other: when the level is ready it is saved and sent to the other players, so only the
	/// host needs the file. A level has the one colony its author gave it, at the game's own map size.
	/// </summary>
	private void HostCustomLevel()
	{
		Ownership.Reset();
		Colonies.Reset();
		WaveSplit.Reset();
		ColonySaves.Clear();
		string path = Cfg.CustomLevel ?? "";
		try
		{
			if (path.Length == 0 || !File.Exists(path))
			{
				Log.Warn("Game setup: the custom level's file isn't there: \"" + path + "\"");
				Status = "Couldn't start: the custom level's file wasn't found - choose the level again in the launcher";
				ShowNotice(Status);
				return;
			}
			if (Cfg.Colonies > 1)
			{
				Log.Info($"Game setup: a custom level has its own single colony (the {Cfg.Colonies} colonies asked for are for a new survival map)");
				Cfg.Colonies = 1;
			}
			// The header (ZXFileInfo::smethod_0) and the level (ZXFile<ZXModFile>::smethod_0), read as the game's window reads them.
			object info = null;
			object modFile = null;
			try
			{
				info = G.M("ZX.ZXFileInfo::smethod_0").Invoke(null, new object[1] { path });
				modFile = T("ZX.ZXModFile").BaseType.GetMethod(G.OrigMethodName("ZX.ZXFile`1", "smethod_0"), BindingFlags.DeclaredOnly | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic).Invoke(null, new object[1] { path });
			}
			catch (Exception ex)
			{
				Log.Warn("Game setup: reading the custom level " + path + " failed: " + (ex.InnerException ?? ex).Message);
			}
			DXLevel level = (modFile != null && T("ZX.ZXModFileCustomLevel").IsInstanceOfType(modFile)) ? (Prop(modFile, "Level") as DXLevel) : null;
			object ext = level?.Extension;
			if (info == null || ext == null || !T("ZX.GameSystems.ZXLevelExtension").IsInstanceOfType(ext))
			{
				Log.Warn("Game setup: " + path + " isn't a custom level this game can read (damaged, renamed since it was made, or from another version of the game)");
				Status = "Couldn't start: the game can't read that custom level - choose another in the launcher";
				ShowNotice(Status);
				return;
			}
			// The header knows its file - the level's texts, pictures and sounds are looked for from it (ZXFileInfo.ContentPath:
			// a Workshop item's folder comes from Steam by its id, any other level's is its folder in CustomLevels) - but not
			// its preview picture: only the game's level list shows that, and it would be in every save sent to the players.
			SetProp(info, "FileName", path);
			SetProp(info, "PreviewImage", null);
			Func<bool> hasContent = delegate
			{
				try
				{
					string content = Prop(info, "ContentPath") as string;
					return !string.IsNullOrEmpty(content) && Directory.Exists(content);
				}
				catch
				{
					return false;
				}
			};
			ulong workshop = WorkshopItem(path);
			if (workshop != 0)
			{
				SetProp(info, "SteamID", workshop);
				if (!hasContent())
				{
					Log.Warn($"Game setup: Steam gives no folder for the Workshop item {workshop} (not subscribed, or Steam isn't running): the level's own texts, pictures and sounds won't show");
					SetProp(info, "SteamID", 0uL);
				}
			}
			else if (!hasContent())
			{
				Log.Info("Game setup: the custom level has no folder of its own in the game's CustomLevels folder (so no texts, pictures or sounds of its own)");
			}
			string title = null;
			try
			{
				title = G.M("ZX.ZXFileInfo::method_1").Invoke(info, new object[1] { G.F("Class39::dxlanguageType_0").GetValue(null) }) as string;
			}
			catch (Exception ex)
			{
				Log.Warn("Game setup: the custom level's title couldn't be looked up: " + (ex.InnerException ?? ex).Message);
			}
			if (string.IsNullOrWhiteSpace(title))
			{
				title = (Prop(info, "Title") as string) ?? Path.GetFileNameWithoutExtension(path);
			}
			string name = (string.IsNullOrWhiteSpace(Cfg.NewGameName) ? GameName.Auto(title) : Cfg.NewGameName.Trim());
			// The map theme: the level's own, or (a level without one: the game's window lets the player choose) the launcher's.
			Type themeEnum = T("ZX.ZXMapThemeType");
			int levelTheme = Convert.ToInt32(Prop(info, "MapThemeType"));
			int themeType = (levelTheme != 0) ? levelTheme : Cfg.NewTheme;
			object theme = null;
			foreach (DictionaryEntry item in Themes())
			{
				if (Convert.ToInt32(item.Key) == themeType)
				{
					theme = item.Value;
				}
			}
			if (theme == null)
			{
				Log.Warn($"Game setup: map theme {themeType} isn't in this game");
				Status = "Couldn't start: that custom level's map theme isn't available - choose another in the launcher";
				ShowNotice(Status);
				return;
			}
			bool randomMap = Prop(ext, "ForceRandomGeneration") is bool forced && forced;
			float score = (float)G.M("ZX.GameSystems.ZXRandomLevelParams::smethod_0").Invoke(null, new object[1] { (float)Convert.ToInt32(Prop(modFile, "Difficulty")) * Convert.ToSingle(Prop(theme, "ScoreFactor")) / 100f });
			int windows = ScriptWindows(ext);
			if (windows > 0)
			{
				Log.Warn($"Game setup: this level's event scripts have {windows} action(s) that open a window during the game. Co-op doesn't share script windows yet: every player gets their own and answers for their own game, so expect repairs or resyncs when they open");
			}
			level.Random = new DXRandom();
			level.Name = title;
			DXGame game = DXGame.Current;
			Type gsType = T("ZX.ZXGameState");
			Type lsType = T("ZX.ZXLevelState");
			Type paramsType = T("ZX.GameSystems.ZXRandomLevelParams");
			MethodInfo methodInfo = G.M("Class39::method_33");
			Type type2 = T("Class54");
			MethodInfo dxLoad = typeof(DXSystem).GetMethods(BindingFlags.Static | BindingFlags.Public).First((MethodInfo m) => m.Name == "Load" && m.IsGenericMethodDefinition && m.GetParameters().Length == 1).MakeGenericMethod(type2);
			PropertyInfo sysProp = T("Class39").GetProperty("CurrentGameSystem", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
			Action action = delegate
			{
				object gameState = Activator.CreateInstance(gsType, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, new object[1] { name }, null);
				G.M("ZX.ZXGameState::smethod_1").Invoke(null, new object[1] { gameState });
				SetProp(gameState, "GameMode", Enum.Parse(T("ZX.ZXGameModeType"), "CustomLevel"));
				int seed = DXRandom.Global.Next();
				object p = Activator.CreateInstance(paramsType, nonPublic: true);
				SetProp(p, "Seed", seed);
				SetProp(p, "NCells", 256);
				SetProp(p, "ThemeType", Enum.ToObject(themeEnum, themeType));
				SetProp(gameState, "SurvivalModeParams", p);
				object levelState = Activator.CreateInstance(lsType, nonPublic: true);
				G.M("ZX.ZXLevelState::smethod_1").Invoke(null, new object[1] { levelState });
				SetProp(levelState, "CustomLevelFileInfo", info);
				G.M("ZX.ZXLevelState::vmethod_1").Invoke(levelState, null);
				sysProp.SetValue(game, dxLoad.Invoke(null, new object[1] { false }));
				SetProp(p, "ScoreFactorFixed", score);
				DXLevel made = level;
				if (randomMap)
				{
					// The level has no map of its own: the game's generator makes one (with the level's infected population), and
					// the level's extension - its rules, events and scripts - takes the place of the made map's, keeping its drawer.
					SetProp(p, "FactorZombiePopulation", (float)Convert.ToInt32(Prop(modFile, "InfectedPopulation")) / 100f);
					made = (DXLevel)G.M("Class44::smethod_1", "ZX.GameSystems.ZXRandomLevelParams").Invoke(null, new object[1] { p });
					object madeExt = made.Extension;
					made.Extension = (DXLevelExtension)ext;
					made.Extension.Level = made;
					SetProp(ext, "MapDrawer", Prop(madeExt, "MapDrawer"));
				}
				else
				{
					SetProp(Prop(ext, "MapDrawer"), "ThemeType", Enum.ToObject(themeEnum, themeType));
				}
				G.M("Class54::method_5").Invoke(sysProp.GetValue(game), new object[1] { made });
				Log.Info(string.Format("Game setup: custom level \"{0}\" started as \"{1}\": {2}{3}, {4}, seed {5}", title, name, Prop(theme, "Name"), (levelTheme != 0) ? " (the level's own theme)" : " (chosen in the launcher)", randomMap ? "a random map made for it" : "the level's own map", seed));
			};
			Action action2 = delegate
			{
				G.M("Class54::vmethod_0").Invoke(sysProp.GetValue(game), null);
			};
			Log.Info("Game setup: starting the custom level \"" + title + "\" from " + path + ((workshop != 0) ? $" (Steam Workshop item {workshop})" : ""));
			ShowNotice("Loading the custom level " + title + "...", 10000);
			methodInfo.Invoke(game, new object[5] { 20, action, action2, null, true });
		}
		catch (Exception ex2)
		{
			Log.Error("Game setup: starting the custom level failed", ex2.InnerException ?? ex2);
			Status = "Couldn't start the custom level - choose another in the launcher";
			ShowNotice(Status);
		}
	}

	/// <summary>
	/// The Steam Workshop item a level file belongs to - Workshop levels are ...\644930\&lt;item id&gt;\CustomLevel.TABLevel
	/// (644930 is the game's Steam app id) - or 0 for any other file (a level in the player's CustomLevels folder).
	/// </summary>
	private static ulong WorkshopItem(string path)
	{
		try
		{
			if (!string.Equals(Path.GetFileName(path), "CustomLevel.TABLevel", StringComparison.OrdinalIgnoreCase))
			{
				return 0uL;
			}
			string item = Path.GetDirectoryName(path);
			string app = Path.GetDirectoryName(item);
			return (Path.GetFileName(app) == "644930" && ulong.TryParse(Path.GetFileName(item), out var id)) ? id : 0uL;
		}
		catch
		{
			return 0uL;
		}
	}

	/// <summary>
	/// How many actions of a custom level's event scripts (ZXLevelExtension.LevelEvents, each event's Script) open a
	/// window when they run: a choice (ZXAction_ChooseOption), a message (ZXAction_ShowWindow), or a gift of resources,
	/// units or technologies shown in a window (their ShowWindow). For the log: co-op doesn't share these windows yet.
	/// </summary>
	private static int ScriptWindows(object ext)
	{
		int n = 0;
		try
		{
			if (Prop(ext, "LevelEvents") is IEnumerable events)
			{
				foreach (object ev in events)
				{
					if (Prop(Prop(ev, "Script"), "AllActions") is IEnumerable actions)
					{
						foreach (object a in actions)
						{
							string kind = a.GetType().Name;
							if (kind == "ZXAction_ChooseOption" || kind == "ZXAction_ShowWindow" || (Prop(a, "ShowWindow") is bool shows && shows))
							{
								n++;
							}
						}
					}
				}
			}
		}
		catch (Exception ex)
		{
			Log.Warn("Game setup: the custom level's scripts couldn't be looked through: " + (ex.InnerException ?? ex).Message);
		}
		return n;
	}

	/// <summary>The current survival game's map (theme, seed, duration, population, name), or null if it isn't one.</summary>
	private static SeedEntry CurrentMap()
	{
		try
		{
			object obj = G.M("ZX.ZXGameState::smethod_0").Invoke(null, null);
			if (obj == null || Prop(obj, "GameMode")?.ToString() != "Survival")
			{
				return null;
			}
			object obj2 = Prop(obj, "SurvivalModeParams");
			if (obj2 == null)
			{
				return null;
			}
			int num = Convert.ToInt32(Prop(obj2, "ThemeType"));
			return new SeedEntry
			{
				When = DateTime.Now,
				Seed = Convert.ToInt32(Prop(obj2, "Seed")),
				Theme = num,
				ThemeName = ThemeName(num),
				Duration = Convert.ToSingle(Prop(obj2, "FactorGameDuration")),
				Population = Convert.ToSingle(Prop(obj2, "FactorZombiePopulation")),
				Cells = Convert.ToInt32(Prop(obj2, "NCells") ?? 256),
				GameName = ((Prop(obj, "Name") as string) ?? "")
			};
		}
		catch (Exception ex)
		{
			Log.Warn("Reading the map of this game failed: " + (ex.InnerException ?? ex).Message);
			return null;
		}
	}

	/// <summary>The current map for the status server, re-read at most every 5 s.</summary>
	private SeedEntry LobbyMap()
	{
		if (!InLevel())
		{
			return null;
		}
		if (Now - _lobbyMapAt > 5000.0)
		{
			_lobbyMapAt = Now;
			_lobbyMap = CurrentMap();
		}
		return _lobbyMap;
	}

	/// <summary>Adds the current map to the map list (<see cref="SeedBook"/>) so it can be played again.</summary>
	private void RecordSeed()
	{
		SeedEntry seedEntry = CurrentMap();
		if (seedEntry == null)
		{
			Log.Info("Map list: this game isn't a survival map (not added)");
			return;
		}
		SeedBook.Add(Cfg.ModDir, seedEntry);
		Log.Info($"Map list: {seedEntry.ThemeName}, {SeedBook.DurationText(seedEntry.Duration)}, {SeedBook.PopulationText(seedEntry.Population)}, seed {seedEntry.Seed} (\"{seedEntry.GameName}\") added");
	}

	/// <summary>A player's name (for this player's own slot, <see cref="MyName"/>), or null if unknown.</summary>
	public string PlayerNameOf(int slot)
	{
		if (slot != Me)
		{
			if (!_names.TryGetValue(slot, out var value))
			{
				return null;
			}
			return value;
		}
		return MyName;
	}

	/// <summary>
	/// The status server's answer (TABMP-STATUS 1): version, protocol, game exe MD5, players, state, map and the
	/// player list, as key=value lines. The launcher's lobby view and invite checks read it.
	/// </summary>
	private string StatusText()
	{
		if (_gameMd5 == null)
		{
			_gameMd5 = "";
			ThreadPool.QueueUserWorkItem(delegate
			{
				try
				{
					string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "TheyAreBillions.exe");
					using MD5 mD = MD5.Create();
					using FileStream inputStream = File.OpenRead(path);
					_gameMd5 = string.Concat(from b in mD.ComputeHash(inputStream)
						select b.ToString("x2"));
				}
				catch
				{
					_gameMd5 = "?";
				}
			});
		}
		string text = ((State == SessionState.Running) ? "in game" : ((_coopWait > 0) ? "starting a game" : (InLevel() ? "in a level" : "in the menu")));
		StringBuilder sb = new StringBuilder();
		L("TABMP-STATUS 1");
		L(("version=" + TABMP.ModInfo.Version));
		L("proto=" + Proto.Version);
		L("game=" + _gameMd5);
		L("mode=" + (Party ? Cfg.Players.ToString() : "2"));
		L("state=" + text);
		if (Secure.PasswordSet)
		{
			L("password=1");
		}
		SeedEntry seedEntry = LobbyMap();
		if (seedEntry != null)
		{
			L($"map={seedEntry.ThemeName}|{SeedBook.DurationText(seedEntry.Duration)}|{SeedBook.PopulationText(seedEntry.Population)}|{seedEntry.Seed}|{seedEntry.GameName}");
		}
		L("player=0|" + MyName + ("|" + TABMP.ModInfo.Version + "|host"));
		if (Party)
		{
			foreach (PartyPeer item in from p in _pp
				where p.Welcomed && p.P.Connected
				orderby p.Slot
				select p)
			{
				L(string.Format("player={0}|{1}|{2}|{3}", item.Slot, item.Name, item.Version, item.InGame ? "in game" : "connected"));
			}
		}
		else if (_peer != null && _peer.Connected && _helloDone)
		{
			L("player=1|" + (PlayerNameOf(1) ?? "?") + "|" + _peerVersion + "|" + ((State == SessionState.Running) ? "in game" : "connected"));
		}
		return sb.ToString();
		void L(string line)
		{
			sb.Append(line).Append('\n');
		}
	}

	/// <summary>Host of a 3+ player game: starts the listener that accepts the players.</summary>
	private void PartyInit()
	{
		Cfg.Players = Math.Min(Config.MaxPlayers, Cfg.Players);   // never more players than the mod supports
		if (Cfg.InputDelay < 3)
		{
			Cfg.InputDelay = 3;
		}
		try
		{
			_pl = PeerListener.Start(Cfg.Port);
			Status = $"Co-op host for {Cfg.Players} players on port {Cfg.Port}: starting the game";
			Log.Info("Co-op HOST (party, " + Cfg.Players + " players): " + Status);
		}
		catch (Exception ex)
		{
			_coopNetFailed = true;
			_coopNetRetryAt = Now + 10000.0;
			Status = "Co-op: network start failed: " + ex.Message;
			Log.Error("Co-op network start failed", ex);
		}
	}

	/// <summary>Sends a message to one player if it is connected.</summary>
	private void PartySendTo(PartyPeer pp, MsgType t, Action<BinaryWriter> w)
	{
		if (pp.P.Connected)
		{
			pp.P.Send(t, w);
		}
	}

	/// <summary>
	/// Sends a message to every player in the game (except <paramref name="skip"/>, usually its sender);
	/// <paramref name="welcomedToo"/> includes the players connected but not in the current game.
	/// </summary>
	private void PartyBroadcast(MsgType t, Action<BinaryWriter> w, PartyPeer skip = null, bool welcomedToo = false)
	{
		byte[] payload;
		using (MemoryStream memoryStream = new MemoryStream())
		{
			using BinaryWriter binaryWriter = new BinaryWriter(memoryStream);
			w(binaryWriter);
			binaryWriter.Flush();
			payload = memoryStream.ToArray();
		}
		foreach (PartyPeer item in _pp)
		{
			if (item != skip && item.P.Connected && (item.InGame || (welcomedToo && item.Welcomed)))
			{
				item.P.Send(t, payload);
			}
		}
	}

	/// <summary>
	/// Every frame on the host of a 3+ player game: accepts connections, handles messages and lost players, the planned
	/// resync and the resync key, sends the start state when enough players are connected (all, or Ctrl+Shift+Enter
	/// to start with those connected), begins when all have loaded, and pings.
	/// </summary>
	private void PartyPump()
	{
		if (_pl == null)
		{
			return;
		}
		Peer result;
		while (_pl.Accepted.TryDequeue(out result))
		{
			_pp.Add(new PartyPeer
			{
				P = result
			});
			Log.Info("Co-op: connection from " + result.Remote);
		}
		// PartyLost removes the current item. Keep the original seat order and advance only if it remains.
		for (int index = 0; index < _pp.Count;)
		{
			PartyPeer item = _pp[index];
			if (item.InGame) CheckHeartbeat(item.P);
			if (_coopWait == 2 && item.Sent && !item.Loaded && Now - item.SentAt > ReadyLimitMs)
			{
				item.P.Drop("no start confirmation in 3 minutes");
			}
			bool lost = item.P.Lost || (!item.P.Connected && item.Welcomed);
			while (item.P.TryReceive(out var type, out var data))
			{
				try
				{
					PartyHandle(item, type, new BinaryReader(new MemoryStream(data)));
				}
				catch (Exception e)
				{
					Log.Error($"Co-op message {type} from {item.Label} failed", e);
					if (type == MsgType.Up || type == MsgType.NetCommit || type == MsgType.Loaded)
					{
						item.P.Drop("incomplete " + type + " message");
						lost = true;
						break;
					}
				}
				if (type == MsgType.Bye) break;
			}
			if (index >= _pp.Count || _pp[index] != item) continue;
			if (lost)
			{
				item.P.Lost = false;
				PartyLost(item, "the connection was lost" + ((item.P.Error != null) ? (" (" + item.P.Error + ")") : ""));
			}
			// Like the 2-player host: a connection that isn't welcomed 15 s after it came (no hello, or a refused one) is dropped.
			else if (!item.Welcomed && item.P.Connected && Environment.TickCount - item.P.AttachedAt > 15000)
			{
				Log.Warn("Co-op: " + item.P.Remote + " connected but wasn't welcomed in 15 s (no hello, or refused) - dropping it");
				PartyLost(item, "not welcomed in 15 s");
			}
			else index++;
		}
		(Lock as NetNextLockstep)?.FlushBatch();
		if (_resyncAt > 0.0 && Now >= _resyncAt && !DesyncReportPending(_resyncAt))
		{
			_resyncAt = 0.0;
			HostResync($"the states differed from tick {CoopFirstDesync}");
		}
		bool flag = Replay.IsRealKeyDown(DXKeys.ControlKey) && Replay.IsRealKeyDown(DXKeys.ShiftKey);
		if (State == SessionState.Running && !EndGame.Active)
		{
			bool flag2 = flag && Replay.IsRealKeyDown(DXKeys.R);
			if (flag2 && !_resyncKey)
			{
				HostResync("requested (Ctrl+Shift+R)");
			}
			_resyncKey = flag2;
		}
		bool flag3 = flag && Replay.IsRealKeyDown(DXKeys.Enter);
		bool flag4 = flag3 && !_startKey;
		_startKey = flag3;
		if (_coopWait > 0 && !InLevel())
		{
			if (++_coopOutFrames > 60)
			{
				PartyBroadcast(MsgType.Bye, delegate(BinaryWriter w)
				{
					w.Write("the host left the level");
				}, null, welcomedToo: true);
				CoopAbort("left the level before the game started");
			}
		}
		else
		{
			_coopOutFrames = 0;
		}
		if (_coopWait > 0 && DXGame.Current != null && !DXGame.Current.Paused && InLevel())
		{
			SetLocalPaused(paused: true);
		}
		List<PartyPeer> list = _coopWait > 0 ? _pp.Where(p => p.Welcomed && p.P.Connected).ToList() : null;
		if (_coopWait == 1)
		{
			int num = PartyWaitTarget;
			if (list.Count > 0 && (list.Count >= num || _startIsResync || flag4))
			{
				_coopWait = 2;
				foreach (PartyPeer item2 in list)
				{
					if (!PartySendStartState(item2)) return;
				}
				Status = "Waiting for the players to load the game...";
			}
			else
			{
				string text = $"Waiting for players: {list.Count} of {num} connected (port {Cfg.Port})" + ((list.Count > 0) ? " - Ctrl+Shift+Enter starts with those connected" : "");
				if (text != Status)
				{
					Status = text;
					Log.Info("Co-op: " + text);
				}
			}
		}
		else if (_coopWait == 2)
		{
			foreach (PartyPeer item3 in list.Where((PartyPeer p) => !p.Sent))
			{
				if (!PartySendStartState(item3)) return;
			}
			if (list.Count == 0)
			{
				_coopWait = 1;
				Status = "Every player left - waiting for players";
			}
			else if (list.All(p => p.Loaded && p.P.Connected))
			{
				try
				{
					PartyBegin(list);
				}
				catch (Exception ex)
				{
					Log.Error("Starting party lockstep failed", ex);
					FailStart("couldn't start the shared simulation");
					return;
				}
			}
		}
		if (State != SessionState.Running)
		{
			return;
		}
		foreach (PartyPeer item4 in _pp)
		{
			if (item4.InGame && item4.P.Connected && Now - item4.LastPing > 500.0)
			{
				item4.LastPing = Now;
				float rate = TimingActive ? (float)_tickRate : -1f;
				PartySendTo(item4, MsgType.Ping, delegate(BinaryWriter w)
				{
					w.Write(Now);
					w.Write(0);   // only the host has a delay here, so its own waits aren't reported
					w.Write(0);
					w.Write(rate);
				});
			}
		}
	}

	/// <summary>
	/// Handles one message from a player in a 3+ player game. The host relays what the others need (inputs, pauses,
	/// ghosts, pings, votes) since the players are only connected to the host.
	/// </summary>
	private void PartyHandle(PartyPeer pp, MsgType type, BinaryReader r)
	{
		switch (type)
		{
		case MsgType.Hello:
		{
			int num2 = r.ReadInt32();
			string text = Secure.Str(r);
			string text2 = Secure.Str(r);
			string text3 = Secure.Str(r);
			int want = (num2 == Proto.Version) ? r.ReadInt32() : (-1);
			bool wantNetNext = r.BaseStream.Position < r.BaseStream.Length && r.ReadBoolean();
			pp.Version = text;
			pp.Name = PlayerName(text3);
			pp.Color = (want >= 0 && want < ColonyMap.Max) ? want : (-1);
			string reason = ((num2 != Proto.Version) ? $"protocol {num2} (host {Proto.Version})" : ((text != (TABMP.ModInfo.Version)) ? ("TABMP " + text + (" (host " + TABMP.ModInfo.Version + ")")) : ((wantNetNext != Cfg.NetNext) ? "network mode (netnext on/off)" : EngineRefusal(text2))));
			int slot = -1;
			if (reason == null)
			{
				int s;
				for (s = 1; s < Config.MaxPlayers; s++)
				{
					if (!_pp.Any((PartyPeer o) => o != pp && o.Slot == s && o.P.Connected))
					{
						slot = s;
						break;
					}
				}
				if (slot < 0)
				{
					reason = $"the game is full ({Config.MaxPlayers} players at most)";
				}
				else
				{
					reason = NoColonyFor(pp, slot);
				}
			}
			PartySendTo(pp, MsgType.Welcome, delegate(BinaryWriter w)
			{
				w.Write(reason == null);
				w.Write(reason ?? "");
				w.Write(MyName);
				w.Write(Math.Max(slot, 1));
				w.Write(value: true);
				w.Write(EngineTag());   // 0.14.0
				w.Write(Cfg.NetNext);
			});
			if (reason != null)
			{
				ShowNotice(text3 + " can't join: " + reason, 15000);
				Log.Warn("Co-op: refused " + text3 + ": " + reason);
				break;
			}
			pp.Slot = slot;
			pp.Welcomed = true;
			pp.P.Label = "P" + slot;
			NotePeerEngine(text2, pp.Label);
			_names[slot] = PlayerName(text3);
			_wantColors[slot] = pp.Color;
			Log.Info("Co-op: " + text3 + " welcomed as " + pp.Label + " (TABMP " + text + ", engine " + text2 + ", colour " + ColorText(pp.Color) + ")");
			GameLogsResend();
			ShowNotice(pp.Label + " connected (" + text3 + ")", 8000);
			// A player joining a running game gets in through a resync.
			if (State == SessionState.Running && InLevel() && !EndGame.Active)
			{
				HostResync(pp.Label + " joined");
			}
			break;
		}
		case MsgType.LoadFailed:
			if (pp.Welcomed && (pp.Sent || pp.Early != null || pp.InGame))
			{
				FailStart(pp.Label + " couldn't load the start state");
			}
			break;
		case MsgType.Loaded:
			if (_coopWait == 2 && pp.Sent && AcceptLoaded(r, pp.Label))
			{
				pp.Loaded = true;
				Log.Info("Co-op: " + pp.Label + " has loaded the start state");
			}
			break;
		// A player's new commands and the tick it is running: into the host's next frame (sent to every player from there).
		case MsgType.Up:
		{
			long ranTo = r.ReadInt64();
			List<NetCommand> cmds = NetCommand.ReadList(r);
			if (pp.InGame)
			{
				(Lock as LockstepHub)?.ReceiveFrom(pp.Slot, ranTo, cmds);
			}
			break;
		}
		// --netnext: this player's commit or watermark for a future tick, forwarded in the host's next batch.
		case MsgType.NetCommit:
		{
			NetNextLockstep net = Lock as NetNextLockstep;
			if (net != null && pp.InGame)
			{
				net.ReceiveCommit(pp.Slot, r);
			}
			break;
		}
		// 0.24.2: a player's game is over: ends here too if it hasn't (this host's own end goes to every player)
		case MsgType.GameOver:
		{
			long tick = r.ReadInt64();
			GameOverReason reason = (GameOverReason)r.ReadByte();
			int colony = r.ReadSByte();
			if (State == SessionState.Running)
			{
				EndGame.OnRemote(tick, reason, colony, pp.Label);
			}
			break;
		}
		case MsgType.PauseState:
			if (pp.InGame) ReceivePause(r.ReadBoolean(), pp.Label);
			break;
		case MsgType.Checksum:
		{
			if (!pp.InGame || State != SessionState.Running) break;
			long num = r.ReadInt64();
			ulong value = r.ReadUInt64();
			pp.Hashes[num] = value;
			PartyCompare(pp, num);
			break;
		}
		case MsgType.Ping:
		{
			double t = r.ReadDouble();
			int waits = 0;
			int ignored = 0;
			float rate = -1f;
			if (r.Remaining() >= 4)
			{
				waits = r.ReadInt32();
			}
			if (r.Remaining() >= 4)
			{
				ignored = r.ReadInt32();
			}
			if (r.Remaining() >= 4)
			{
				rate = r.ReadSingle();
			}
			float mine = pp.InGame && TimingActive && rate >= 0f ? (float)_tickRate : -1f;
			PartySendTo(pp, MsgType.Pong, delegate(BinaryWriter w)
			{
				w.Write(t);
				w.Write(mine);
			});
			// how often the player waited for the host's frames: one more tick of lead for them (unless the player was slow)
			if (mine >= 0f)
			{
				_auto?.OnPartnerWaits(waits, ignored, rate, Now);
			}
			break;
		}
		// The network panel shows the worst link; AutoDelay also accounts for a second leg for NetNext.
		case MsgType.Pong:
		{
			double sent = r.ReadDouble();
			float rate = r.ReadSingle();
			if (!pp.InGame || !TimingActive || rate < 0f || sent <= _autoQuietUntil) break;
			pp.Rtt = Now - sent;
			double worst = 0.0;
			foreach (PartyPeer q in InGame)
			{
				if (q.Rtt > worst)
				{
					worst = q.Rtt;
				}
			}
			_rttMs = worst;
			if (_auto != null) AutoDelayAdjust(pp.Rtt, pp.Slot);
			break;
		}
		case MsgType.Bye:
			PartyLost(pp, "left (" + Secure.Str(r) + ")");
			break;
		case MsgType.Resync:
			HostResync("requested by " + pp.Label);
			break;
		case MsgType.Ghost:
		{
			Ghosts.Read(r, out var _, out var gOn, out var gType, out var gArea, out var gValid, out var gB0, out var gB1);
			int gs = pp.Slot;
			if (State == SessionState.Running)
			{
				Ghosts.OnMessage(gs, gOn, gType, gArea, gValid, gB0, gB1);
			}
			PartyBroadcast(MsgType.Ghost, delegate(BinaryWriter w)
			{
				Ghosts.Write(w, gs, gOn, gType, gArea, gValid, gB0, gB1);
			}, pp);
			break;
		}
		case MsgType.Cursor:
		{
			Cursors.Read(r, out var _, out var cuOn, out var cuPoint);
			int cuSlot = pp.Slot;
			if (State == SessionState.Running)
			{
				Cursors.OnMessage(cuSlot, cuOn, cuPoint);
			}
			PartyBroadcast(MsgType.Cursor, delegate(BinaryWriter w)
			{
				Cursors.Write(w, cuSlot, cuOn, cuPoint);
			}, pp);
			break;
		}
		case MsgType.MapPing:
		{
			r.ReadByte();
			float x = r.ReadSingle();
			float y = r.ReadSingle();
			if (!float.IsNaN(x) && !float.IsNaN(y) && !float.IsInfinity(x) && !float.IsInfinity(y) && !(Math.Abs(x) > 1000000f) && !(Math.Abs(y) > 1000000f))
			{
				int slot4 = pp.Slot;
				if (State == SessionState.Running)
				{
					Pings.Show(slot4, new PointF(x, y), own: false);
				}
				PartyBroadcast(MsgType.MapPing, delegate(BinaryWriter w)
				{
					w.Write((byte)slot4);
					w.Write(x);
					w.Write(y);
				}, pp);
			}
			break;
		}
		case MsgType.MayorVote:
		{
			int round = r.ReadInt32();
			r.ReadByte();
			string id = Secure.Str(r);
			string name = Secure.Str(r);
			if (!pp.InGame || State != SessionState.Running) break;
			int slot3 = pp.Slot;
			Mayors.OnRemoteVote(round, slot3, id, name);
			PartyBroadcast(MsgType.MayorVote, delegate(BinaryWriter w)
			{
				w.Write(round);
				w.Write((byte)slot3);
				w.Write(id);
				w.Write(name);
			}, pp);
			break;
		}
		case MsgType.Chat:
			ShowNotice(pp.Label + ": " + Secure.Str(r));
			break;
		case MsgType.DesyncDump:
		{
			// 0.20.1: the desync report's material from the player the report compares with (others' are dropped; no
			// repairs in a 3+ player game)
			byte kind = r.ReadByte();
			long dtick = r.ReadInt64();
			int len = r.ReadInt32();
			if (len < 0 || len > 62914560)
			{
				break;
			}
			byte[] bytes = r.ReadBlock(len);
			if (pp.Slot != _reportSlot || (kind != DumpSnap && kind != DumpDeep))
			{
				Log.Info($"Desync report: {pp.Label}'s {(kind == DumpSnap ? "positions" : "field dump")} of tick {dtick} not used (the report compares with {_reportWho})");
				break;
			}
			OnDesyncMaterial(kind, dtick, bytes);
			break;
		}
		case MsgType.GameLog:
		{
			// a player's logs: kept here and passed on to the other players
			byte[] gl = r.ReadBytes((int)(r.BaseStream.Length - r.BaseStream.Position));
			GameLogs.OnMessage(gl, 0);
			PartyBroadcast(MsgType.GameLog, delegate(BinaryWriter w)
			{
				w.Write(gl);
			}, pp, welcomedToo: true);
			break;
		}
		}
	}

	/// <summary>A player's connection is gone: in a running game it is dropped after its last committed tick, and the others go on without it.</summary>
	private void PartyLost(PartyPeer pp, string why)
	{
		if (!_pp.Remove(pp))
		{
			return;
		}
		try
		{
			pp.P.Dispose();
		}
		catch
		{
		}
		if (!pp.Welcomed)
		{
			return;
		}
		Log.Info("Co-op: " + pp.Label + " " + why);
		_auto?.Forget(pp.Slot);
		Mayors.PlayerLeft(pp.Slot);
		if (pp.InGame && why.Contains("lost") && !EndGame.Active)
		{
			NetLog.Dump("connection-lost", pp.Label + " " + why);
		}
		if (pp.InGame && State == SessionState.Running && Lock is LockstepHub hub)
		{
			// the next frame tells every player the tick from which the game goes on without them
			hub.Leave(pp.Slot);
			long t = hub.NextTick;
			int slot = pp.Slot;
			PartyBroadcast(MsgType.Drop, delegate(BinaryWriter w)
			{
				w.Write((byte)slot);
				w.Write(t);
			});
			CoopNote($"{pp.Label} {why}: leaves after their last orders (host at tick {t}); {hub.Players.Length} players continue");
			ShowNotice(pp.Label + " " + why + " - the game continues without them (they can rejoin)", 12000);
		}
		else if (pp.InGame && State == SessionState.Running && Lock is NetNextLockstep net)
		{
			net.FlushBatch();
			long t = net.ForwardedThrough(pp.Slot);
			if (t < 0)
			{
				t = net.NextTick - 1;
			}
			net.Drop(pp.Slot, t);
			int slot = pp.Slot;
			PartyBroadcast(MsgType.Drop, delegate(BinaryWriter w)
			{
				w.Write((byte)slot);
				w.Write(t);
			});
			CoopNote($"{pp.Label} {why}: dropped after tick {t}; {net.Players.Length} players continue");
			ShowNotice(pp.Label + " " + why + " - the game continues without them (they can rejoin)", 12000);
		}
		else
		{
			ShowNotice(pp.Label + " " + why, 8000);
		}
	}

	/// <summary>Sends the start state to one player (just the rest if its save went early on this connection).</summary>
	private bool PartySendStartState(PartyPeer pp)
	{
		pp.Sent = true;
		pp.Loaded = pp.InGame = false;
		bool rest = pp.Early == pp.P;
		pp.Early = null;
		if (!SendStartFiles(pp.P, rest, pp.Label)) return false;
		pp.SentAt = Now;
		return true;
	}

	/// <summary>Every player has loaded: fixes the roster, begins the lockstep and sends the roster and Begin.</summary>
	private void PartyBegin(List<PartyPeer> players)
	{
		_coopWait = 0;
		_roster = (from x in new int[1].Concat(players.Select((PartyPeer p) => p.Slot))
			orderby x
			select x).ToArray();
		foreach (PartyPeer item in _pp)
		{
			item.InGame = players.Contains(item);
			item.Sent = false;
			item.Hashes.Clear();
			item.Compared = 0L;
			item.Rtt = -1.0;
			item.FirstDesync = -1L;
		}
		Log.Info("Co-op: all players have loaded the start state; beginning with " + string.Join(", ", _roster.Select((int p) => p + " " + PlayerNameOf(p))));
		BeginLockstep(_cSeed, _cNextId, _cDelay, paused: true, replay: false);
		int[] roster = _roster;
		PartyBroadcast(MsgType.Roster, delegate(BinaryWriter w)
		{
			w.Write(roster.Length);
			int[] array = roster;
			foreach (int num in array)
			{
				w.Write(num);
				w.Write(PlayerNameOf(num) ?? "");
				ColonyMap.WriteRosterEntry(w, num);
			}
		});
		PartyBroadcast(MsgType.Begin, delegate(BinaryWriter w)
		{
			w.Write(_cSeed);
			w.Write(_cNextId);
			w.Write(_cDelay);
			ColonyMap.Write(w);
		});
		HostBegan($"{roster.Length} players are in - press Space to play (anyone can pause)");
	}

	/// <summary>Compares a player's checksum with the host's; a difference plans a full resync in 3 s (no repair with 3+ players).</summary>
	private void PartyCompare(PartyPeer pp, long tick)
	{
		if (EndGame.Active || !_myHashes.TryGetValue(tick, out var value) || !pp.Hashes.TryGetValue(tick, out var value2))
		{
			return;
		}
		pp.Hashes.Remove(tick);
		pp.Compared++;
		CoopCompared = Math.Max(CoopCompared, pp.Compared);
		if (value == value2 || pp.FirstDesync >= 0)
		{
			return;
		}
		pp.FirstDesync = tick;
		if (CoopFirstDesync < 0)
		{
			CoopFirstDesync = tick;
			QuietAutoDelay();
			PartyDesyncDetected(pp, tick);
			string first = $"DESYNC: {pp.Label}'s state first differs from the host's at tick {tick} (the first difference this game)";
			NetLog.Note(first);
			NetLog.Dump("desync", first);
		}
		string text = (Cfg.ChecksumInterval > 1)
			? $"DESYNC: {pp.Label}'s state first differs from the host's at tick {tick} (checksums every {Cfg.ChecksumInterval} ticks, so they diverged somewhere in the {Cfg.ChecksumInterval} ticks up to it)"
			: $"DESYNC: {pp.Label}'s state first differs from the host's at tick {tick}";
		CoopNote(text);
		Log.Warn("Co-op: " + text);
		if (Cfg.AutoResync)
		{
			if (_resyncAt <= 0.0)
			{
				_resyncAt = Now + 3000.0;
			}
			ShowNotice("Out of sync - resyncing...", 10000, "sync");
		}
		else
		{
			ShowNotice("Out of sync - press Ctrl+Shift+R to resync", 12000, "sync");
		}
	}

	/// <summary>
	/// 0.20.1: the desync report in a 3+ player game (host). Before, a 3+ player game wrote none, so a desync there left
	/// nothing to find its cause with. The host keeps its snapshot of the desync tick and takes its field dump
	/// <see cref="DumpLag"/> ticks later, as in a 2-player game; the first player whose checksum differed sends theirs
	/// (DesyncDetected on their side), and the resync waits for them (<see cref="DesyncReportPending"/>).
	/// </summary>
	private void PartyDesyncDetected(PartyPeer pp, long tick)
	{
		if (_desyncTick >= 0)
		{
			return;
		}
		_reportSlot = pp.Slot;
		_reportWho = pp.Label;
		_desyncTick = tick;
		long val = Lock?.NextTick ?? tick;
		_dumpTick = Math.Max(tick + DumpLag, val);
		Checksum.Snapshot snapshot = Checksum.Get(tick);
		if (snapshot != null)
		{
			_mySnapD = Checksum.Serialize(snapshot);
		}
		else
		{
			Log.Warn($"Desync report: this machine no longer has its snapshot of tick {tick}");
		}
		Log.Info($"Desync report: compared with {_reportWho}; positions of tick {tick} kept; field dump at the end of tick {_dumpTick}");
	}

	/// <summary>Read-only display order. Lockstep publishes sorted snapshots as membership changes.</summary>
	internal int[] ListedPlayers => Lock?.Players ?? (Party ? _roster : DirectPlayers);

	private static readonly int[] DirectPlayers = { 0, 1 };

	internal string RosterStatus
	{
		get
		{
			if (CoopFirstDesync >= 0) return "OUT OF SYNC";
			foreach (var p in _pp)
				if (p.InGame && p.FirstDesync >= 0) return "OUT OF SYNC";
			if (State != SessionState.Running) return "NOT STARTED";
			return CoopCompared > 0 ? "IN SYNC" : "VERIFYING";
		}
	}

	/// <summary>A player's link state as this PC sees it (round trip, not connected, or "via the host" for another client).</summary>
	internal string Link(int slot)
	{
		if (HostMode && Party)
		{
			PartyPeer partyPeer = _pp.FirstOrDefault((PartyPeer p) => p.Slot == slot && p.Welcomed);
			if (partyPeer == null || !partyPeer.P.Connected)
			{
				return "NOT CONNECTED";
			}
			return ((partyPeer.Rtt >= 0.0) ? $"{partyPeer.Rtt:0} ms" : "connected") + ((partyPeer.FirstDesync >= 0) ? ", DESYNC" : "");
		}
		if (HostMode || slot == 0)
		{
			if (_peer != null && _peer.Connected)
			{
				if (!(_rttMs >= 0.0))
				{
					return "connected";
				}
				return $"{_rttMs:0} ms";
			}
			return "NOT CONNECTED";
		}
		return "via the host";
	}

	/// <summary>
	/// Creates the session for the configured mode: starts the network for co-op, finds the recording for a replay.
	/// Multi-core (tiles) is the default update order for a host or recording when --multicore is on; a replay or
	/// client takes it from the recording / host instead (<see cref="AdoptSimulationMode"/>).
	/// </summary>
	public Session(Config cfg)
	{
		Cfg = cfg;
		if (cfg.MultiCore && (cfg.Mode == Mode.Host || cfg.Mode == Mode.Record) && string.IsNullOrEmpty(cfg.UpdateOrder))
		{
			cfg.UpdateOrder = "tiles";
		}
		_orderExplicit = cfg.UpdateOrder ?? "";
		_tileCellsExplicit = cfg.TileCells;
		_tileColoursExplicit = cfg.TileColours;
		// 0.25.1: a co-op game compares checksums every 10 ticks (Config.ChecksumInterval; the host's choice - the
		// others take it from the start state's header in StartReplayLoad). A recording hashes every tick for the
		// replay tests unless the command line says otherwise, and a replay takes the recording's value.
		if (!cfg.ChecksumIntervalForced && cfg.Mode == Mode.Record)
		{
			cfg.ChecksumInterval = 1;
		}
		// 0.25.18: a new game hashes every unit's life (a replay or a client takes the start state header's word)
		Checksum.HashLife = true;
		// The host and the client hand out local (non-shared) ids from different bands, so they can never collide.
		SimContext.SetRole(Replaying || IsClient);
		Instance = this;
		NetLog.Snapshot = NetLogSnapshot;
		if (Coop)
		{
			CoopInit();
		}
		else if (Replaying)
		{
			_recDir = ResolveRecording(cfg.Recording);
			Status = ((_recDir == null) ? ("Recording not found: " + cfg.Recording) : "Replay: waiting for the main menu");
			Log.Info("Replay of " + (_recDir ?? ("(missing) " + cfg.Recording)));
		}
		else
		{
			Status = "Recording: start a new game or load a save";
		}
	}

	/// <summary>The runs folder (recordings, co-op start states, reports) in the mod folder.</summary>
	private string RunsDir()
	{
		return Path.Combine(Cfg.ModDir, "runs");
	}

	/// <summary>A recording folder: "latest" (the newest rec-* with ticks), or a path / name in the runs or mod folder.</summary>
	private string ResolveRecording(string r)
	{
		if (string.IsNullOrEmpty(r) || r == "latest")
		{
			DirectoryInfo directoryInfo = new DirectoryInfo(RunsDir());
			if (!directoryInfo.Exists)
			{
				return null;
			}
			return (from x in directoryInfo.GetDirectories("rec-*")
				where File.Exists(Path.Combine(x.FullName, "hashes.bin"))
				orderby x.Name descending
				select x).FirstOrDefault()?.FullName;
		}
		string[] array = new string[3]
		{
			r,
			Path.Combine(RunsDir(), r),
			Path.Combine(Cfg.ModDir, r)
		};
		foreach (string text in array)
		{
			if (Directory.Exists(text) && File.Exists(Path.Combine(text, "header.txt")))
			{
				return Path.GetFullPath(text);
			}
		}
		return null;
	}

	/// <summary>A player-facing event: logged only - the game screen shows no log text. (<paramref name="ms"/> and
	/// <paramref name="key"/> were the on-screen notice's time and replace key; callers still pass them.)</summary>
	public void ShowNotice(string text, int ms = 6000, string key = null)
	{
		Log.Info("NOTICE: " + text);
	}

	/// <summary>A diagnostic event: logged only.</summary>
	public void DiagNotice(string text, int ms = 6000)
	{
		Log.Info("NOTICE (diagnostic): " + text);
	}

	/// <summary>
	/// Called every frame from the game's update: the network, pending loads and setup, level readiness, and while a
	/// game runs the per-frame helpers (end-game keys, pings, markers, ghosts) and the replay's end.
	/// </summary>
	public void Pump()
	{
		Diag.Heartbeat();
		if (SimulationError != null) return;
		if (Bench.Enabled)
		{
			Bench.Frame();
		}
		RenderHealthy();
		if (Coop)
		{
			long tn = Perf.T;
			CoopPump();
			// The previous tick has joined, and the network pump has processed any resync or
			// disconnect. Don't make local orders wait for the next playable simulation tick.
			if (IsClient && State == SessionState.Running && SimulationError == null && !RepairHolding &&
				_peer?.Connected == true && Lock is LockstepHub hub && hub.TryFlushInput(out long progress, out var orders))
			{
				CoopSendInput(progress, orders);
			}
			Perf.Add(Perf.F.Network, tn);
			if (SimulationError != null) return;
		}
		PumpPendingLoad();
		LoadWatchdog();
		HostSetupPump();
		BackToLauncherPump();
		if (Cfg.NoFog && InLevel())
		{
			NoFog.Frame();
		}
		if (Cfg.ShowFullMap && InLevel())
		{
			NoFog.FullMapFrame();
		}
		if (InLevel())
		{
			long tc = Perf.T;
			MultiColony.InGameFrame(Cfg);
			Telescope.Frame();
			Perf.Add(Perf.F.Colonies, tc);
		}
		if (_levelShownPending)
		{
			CheckLevelReady();
		}
		if (Replaying && State == SessionState.Idle && !_replayLoadStarted && MenuShown && _recDir != null)
		{
			StartReplayLoad();
		}
		if (Recording && !string.IsNullOrEmpty(Cfg.Continue) && State == SessionState.Idle && !_replayLoadStarted && MenuShown)
		{
			StartContinueLoad();
		}
		if (State != SessionState.Running)
		{
			return;
		}
		if (!InLevel())
		{
			End("left the level");
			return;
		}
		if (HostLeftPump())
		{
			return;
		}
		EndGame.Frame();
		Mayors.ForceKeyFrame();
		Fallen.KeyFrame();
		long t = Perf.T;
		Supplies.Frame();
		Perf.Add(Perf.F.Supplies, t);
		t = Perf.T;
		Pings.Frame();
		Perf.Add(Perf.F.Pings, t);
		t = Perf.T;
		OrderMarkers.Frame();
		Perf.Add(Perf.F.Markers, t);
		if (Coop && !Replaying)
		{
			t = Perf.T;
			Ghosts.Frame(this);
			Perf.Add(Perf.F.Ghosts, t);
			t = Perf.T;
			Cursors.Frame(this);
			Perf.Add(Perf.F.Cursors, t);
			t = Perf.T;
			CoopHud.Frame(this);
			Perf.Add(Perf.F.CoopHud, t);
			Bot.Frame(this);
		}
		t = Perf.T;
		AutoSavePump();
		Perf.Add(Perf.F.AutoSave, t);
		if (Replaying)
		{
			if (DXGame.Current.Paused)
			{
				SetLocalPaused(paused: false);
			}
			if (Cfg.CameraJitter > 0.0 && Now >= _nextCamera)
			{
				_nextCamera = Now + Cfg.CameraJitter * 1000.0;
				MoveCamera();
			}
			long num = Math.Min(_lastTick, _stopAt);
			// The replay ends once the last recorded tick (or the stop tick) has fully run, deferred work included.
			if (Driver.DeferredRanFor > num)
			{
				FinishReplay((_stopAt < _lastTick) ? "stopped 2 snapshots after the divergence" : "end of the recording");
			}
		}
	}

	/// <summary>Called after the game's update (nothing to do at present).</summary>
	public void LateUpdate()
	{
	}

	/// <summary>A level is loaded and shown (there is a level state and the scene is the isometric map).</summary>
	private static bool InLevel()
	{
		if (Hud.LevelState() != null)
		{
			return DXScene.Current?.RootObject is DXIsometricGridObject;
		}
		return false;
	}

	/// <summary>Called by the game patches when a level is shown: ends a running game and starts waiting for the level to be ready.</summary>
	public void OnLevelShown()
	{
		if (State == SessionState.Running)
		{
			End("another level was shown");
		}
		// A level after the game that ended (e.g. the host loaded a save in the game): that one is played, not the launcher.
		_launcherDue = false;
		_loadRequestedAt = -1.0;
		SaveFilter.Enforce = false;
		_levelShownPending = true;
		_framesSinceShown = 0;
		_stableFrames = 0;
		_lastEntityCount = -1;
		WaitingForOpening = false;
		Log.Info("Level shown (expecting our load: " + _expectingLoad + ")");
	}

	/// <summary>
	/// Every frame after a level is shown: the level is ready when the scene isn't changing, the setup is done, any intro
	/// has finished (or been skipped), a custom level's opening dialog has been answered (<see cref="WaitingForOpening"/>)
	/// and the entity count has been stable for 15 frames.
	/// </summary>
	private void CheckLevelReady()
	{
		_framesSinceShown++;
		if (_changingScene == null)
		{
			_changingScene = G.F("Class39::bool_7");
		}
		bool flag = (bool)_changingScene.GetValue(DXGame.Current);
		int count = Engine.Entities(DXGame.Current).Count;
		bool flag2 = !_expectingLoad && IntroRunning() && _framesSinceShown < 1200;
		if (flag2 && Recording && Cfg.SkipIntro)
		{
			SkipIntro();
		}
		// A level of the player's own (not the session's load): its start script runs when the intro ends, and a save made
		// while one of its windows is open would lose the rest of the script - the host answers it first.
		bool script = HostMode && !_expectingLoad && Cfg.HostGame == "custom" && DXVision.GUI.DXModalScreen.IsInModal;
		if (script && !WaitingForOpening)
		{
			Log.Info("Level start: waiting for the host to answer the custom level's opening window before sending the game");
		}
		WaitingForOpening = script;
		if (flag || !LevelSetupDone || flag2 || script || count == 0 || count != _lastEntityCount)
		{
			_stableFrames = 0;
			_lastEntityCount = count;
		}
		else
		{
			_stableFrames++;
		}
		if (_framesSinceShown % 600 == 0)
		{
			Log.Info($"Waiting for level to settle: changingScene={flag} setupDone={LevelSetupDone} intro={flag2} script={script} entities={count}");
		}
		if (_stableFrames >= 15)
		{
			_levelShownPending = false;
			Log.Info($"Level ready after {_framesSinceShown} frames, {count} entities" + ResyncT);
			try
			{
				var groups = Engine.Entities(DXGame.Current)
					.Where((DXEntity e) => e != null && !e.Disposed && !Engine.FreeingToPool(e))
					.Where((DXEntity e) => !(Hud.ZXEntityType.IsInstanceOfType(e) && !SimContext.IsPrivate(e.ID)))
					.GroupBy((DXEntity e) => G.ReadableTypeName(e.GetType()) ?? e.GetType().Name)
					.OrderByDescending((IGrouping<string, DXEntity> g) => g.Count())
					.Take(8)
					.Select((IGrouping<string, DXEntity> g) => g.Key + " " + g.Count());
				Log.Info("Local entities by type: " + string.Join(", ", groups));
			}
			catch (Exception e)
			{
				Log.Warn("Local entities by type: " + e.Message);
			}
			OnLevelReady();
		}
	}

	/// <summary>
	/// 0.22.0, multi-colony; teams: why this joining player can't join a new game - its map has no colony for their colour:
	/// every colony is played by a team of another colour - or null. Never on a loaded save: a newcomer there joins a team
	/// (ColonyMap.SaveNewcomers), also before the save's teams are read. In a level: by its command centers; before one: the
	/// colonies a new map gets.
	/// </summary>
	private string NoColonyFor(PartyPeer joiner, int slot)
	{
		int colonies;
		if (Colonies.On)
		{
			colonies = Colonies.Players;
		}
		else if (DXGame.Current != null && InLevel())
		{
			if (ColonySaves.LoadPending)
			{
				return null;
			}
			colonies = Engine.Entities(DXGame.Current).Count((DXEntity e) => e != null && !e.Disposed && e.GetType().Name == "CommandCenter");
		}
		else
		{
			colonies = MultiColony.Count(Cfg);
		}
		if (colonies < 2)
		{
			return null;
		}
		List<ColonyMap.Seat> seats = new List<ColonyMap.Seat> { new ColonyMap.Seat(Me, ColonyMap.Norm(MyName), Cfg.Color) };
		seats.AddRange(from p in _pp
			where p != joiner && p.Welcomed && p.P.Connected && p.Slot > 0
			select new ColonyMap.Seat(p.Slot, ColonyMap.Norm(p.Name), p.Color));
		seats.Add(new ColonyMap.Seat(slot, ColonyMap.Norm(joiner.Name), joiner.Color));
		if (!ColonyMap.WithoutColony(seats, colonies, Colonies.On).Any())
		{
			return null;
		}
		return $"teams: this new game has {colonies} colonies and every one is taken by a team of another colour - pick the colour of a team already here";
	}

	/// <summary>Host: this game's players for the teams' decision (slot, name, the colour picked in the lobby).</summary>
	private List<ColonyMap.Seat> MapSeats()
	{
		int[] players = Lock?.Players ?? (Coop ? new int[2] { 0, 1 } : new int[1] { Me });
		return players.Select((int p) => new ColonyMap.Seat(p, ColonyMap.Norm(PlayerNameOf(p)), (p == Me) ? Cfg.Color : (_wantColors.TryGetValue(p, out var c) ? c : (-1)))).ToList();
	}

	/// <summary>The colonies the level has: its command centers, or the carried owners' (a fallen colony has no command center).</summary>
	private static int LevelColonies()
	{
		int ccs = Engine.Entities(DXGame.Current).Count((DXEntity e) => e != null && !e.Disposed && e.GetType().Name == "CommandCenter");
		return Math.Max(ccs, Ownership.CarrySeats);
	}

	private static string ColorText(int color)
	{
		if (color < 0 || color >= ColonyMap.Max)
		{
			return "automatic";
		}
		return Pings.ColorNames[color];
	}

	/// <summary>The intro of the current map has been skipped (once per start).</summary>
	private bool _introSkipped;

	/// <summary>0.13.0: a new map's intro (6 s camera flight, Class54.OnSetCamera) is ended at once when the game is
	/// recorded or hosted: its start time (int_6) is moved 6 s back, so the next frame finishes it. Presentation only;
	/// the map is saved right after anyway.</summary>
	private void SkipIntro()
	{
		if (_introSkipped)
		{
			return;
		}
		try
		{
			object hud = Hud.Current();
			var f = G.F("Class54::int_6");
			if (hud == null || f == null || DXScene.Current == null)
			{
				return;
			}
			f.SetValue(hud, DXScene.Current.VirtualTimeInt - 6100);
			_introSkipped = true;
			Log.Info("Level intro: skipped (the map is saved straight away)");
		}
		catch (Exception e)
		{
			_introSkipped = true;
			Log.Warn("Level intro: couldn't skip it: " + e.Message);
		}
	}

	/// <summary>Let the host see and answer a custom level's opening dialog through the loading screen.</summary>
	internal bool WaitingForOpening { get; private set; }

	/// <summary>The level's intro camera flight is running (the HUD's flag, or game input still disabled).</summary>
	private static bool IntroRunning()
	{
		try
		{
			object obj = Hud.Current();
			if (obj == null)
			{
				return false;
			}
			if (_introFlag == null)
			{
				_introFlag = G.F("Class54::bool_8");
			}
			return (bool)_introFlag.GetValue(obj) || !DXGame.Current.InputEnabled;
		}
		catch
		{
			return false;
		}
	}

	/// <summary>Turns the game's input back on if a load or intro left it off.</summary>
	private static void EnsureInputEnabled(string where)
	{
		DXGame current = DXGame.Current;
		if (current != null && !current.InputEnabled)
		{
			Log.Info("Re-enabling game input (" + where + ")");
			current.InputEnabled = true;
		}
	}

	/// <summary>Clears the game's busy cursor (its nesting counter), which a load can leave behind.</summary>
	private static void ResetWaitCursor()
	{
		try
		{
			FieldInfo fieldInfo = G.F("Class39::int_4");
			if ((int)fieldInfo.GetValue(DXGame.Current) > 0)
			{
				fieldInfo.SetValue(DXGame.Current, 1);
				G.M("Class39::method_35").Invoke(DXGame.Current, null);
			}
		}
		catch (Exception ex)
		{
			Log.Warn("ResetWaitCursor: " + ex.Message);
		}
	}

	/// <summary>
	/// The level is ready. After the session's own load: checksums the loaded state, then (replay preloads aside) starts
	/// the recording or applies the start state. After any other level (the player started or loaded a game): makes a
	/// start state from it when recording or hosting.
	/// </summary>
	private void OnLevelReady()
	{
		// Steam build: the physics world was just created, so the physics DLL's integrity check has run.
		string steamPhysics = SteamPhysicsPath.StateLine();
		if (steamPhysics != null)
		{
			Log.Info(steamPhysics);
		}
		// 0.20.0 (issue #3): saved units the game left out are logged. Lost horde generators are put back only by the host
		// (or a recording) on a level of its own, before it saves the start state for the other player - never on the
		// session's own load, which both PCs make from the same save.
		try
		{
			SavedUnits.CheckReady(!_expectingLoad && Recording && !Replaying && !IsClient && Cfg.RestoreGenerators);
		}
		catch (Exception ex)
		{
			Log.Warn("Level load: checking the saved units failed: " + ex.Message);
		}
		if (_expectingLoad)
		{
			_expectingLoad = false;
			SimContext.DeterministicLoad = false;
			SimContext.MarkLoadReady();
			ResetWaitCursor();
			EnsureInputEnabled("harness load");
			_loadIds = SimContext.LoadIdsAllocated;
			SetLocalPaused(paused: true);
			Checksum.Snapshot snapshot = Checksum.Take(-1L);
			_loadHash = snapshot.Hash;
			(_census, _censusText) = StateDump.Census();
			Log.Info($"Harness save loaded: hash {_loadHash:X16}, {snapshot.Count} game entities, {_loadIds} ids allocated while loading");
			Log.Info($"Census {_census:X16}: {_censusText}");
			if (!Recording && _preloadsLeft > 0)
			{
				_preloadsLeft--;
				Log.Info($"Preload: leaving this level and loading the start state again ({_preloadsLeft} more after this)");
				State = SessionState.Loading;
				LoadHarnessSave();
			}
			else
			{
				PrepareStart();
			}
		}
		else if (Recording && State != SessionState.Saving && State != SessionState.Loading)
		{
			StartRecordingSave();
		}
	}

	// Both the ordinary load and a delayed SyncRest must refuse a partial start. A standalone replay can
	// still open an older recording without the current protocol's grid and header fields.
	private void PrepareStart()
	{
		try
		{
			if (Recording)
			{
				GenTestAfter();
				BeginRecording();
			}
			else
			{
				BeginReplay();
			}
		}
		catch (Exception ex) when (Coop && State != SessionState.Running)
		{
			Log.Error("Preparing the synchronized start failed", ex);
			FailStart(IsClient ? "couldn't verify the host's start state" : "couldn't capture the start state");
		}
	}

	/// <summary>The game's save folder.</summary>
	public static string SaveDir()
	{
		return (string)G.M("Class39::smethod_13").Invoke(null, null);
	}

	/// <summary>
	/// Makes a start state from the current game: saves it as TABMP_Rec (copied to a new run folder), sends the save
	/// early to the other player(s), then reloads it (or, with --two-process, restarts the game to load it) so this game
	/// starts from exactly what the others load. The quick-start resources and the map test happen before the save.
	/// </summary>
	private void StartRecordingSave()
	{
		Driver.SettlePhysics();
		if (!InLevel())
		{
			return;
		}
		State = SessionState.Saving;
		_introSkipped = false;
		Lock = null;
		SimContext.Active = false;
		Deferred.Clear();
		Paths.Clear();
		Checksum.Clear();
		Mayors.Reset();
		EndGame.Reset();
		Fallen.Reset();
		string text = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
		_runDir = Path.Combine(RunsDir(), "rec-" + text + (string.IsNullOrEmpty(Cfg.Instance) ? "" : ("-" + Cfg.Instance)));
		Directory.CreateDirectory(_runDir);
		Status = (Coop ? "Preparing the game for the other players..." : "Recording: saving the start state...");
		Log.Info("Recording into " + _runDir);
		try
		{
			SetLocalPaused(paused: true);
			Engine.WaitForGameLogic.Invoke(DXGame.Current, null);
			Cheat.Active = Cfg.QuickStart;
			if (Cfg.QuickStart && !_resync)
			{
				Cheat.ApplyAtStart();
			}
			if (Cfg.EndTest && !_resync)
			{
				GenTestBefore();
			}
			// 0.20.0: a new game (a new map or a loaded save; not a resync) gets a log folder of its own
			if (!_resync)
			{
				GameLogs.NewGame(CurrentMap()?.ThemeName);
			}
			// mc14: the owners by type and position (entity ids change with the save and load)
			Ownership.SnapshotForSave();
			Colonies.SnapshotForSave();
			WaveSplit.SnapshotForSave();
			TeamHud.SnapshotForSave(_resync);
			// mc42: a loaded save's colonies and owners (its .tabmp) on the session's first start
			if (!_resync)
			{
				ColonySaves.TakePending();
			}
			G.M("Class39::method_25").Invoke(DXGame.Current, new object[4] { RecSave, null, false, true });
			string path = SaveDir();
			File.Copy(Path.Combine(path, RecSave + ".zxsav"), Path.Combine(_runDir, "session.zxsav"), overwrite: true);
			File.Copy(Path.Combine(path, RecSave + ".zxcheck"), Path.Combine(_runDir, "session.zxcheck"), overwrite: true);
			Log.Info(string.Format("Start save: {0} KB", new FileInfo(Path.Combine(_runDir, "session.zxsav")).Length / 1024) + ResyncT);
			_earlyPeer = null;
			foreach (PartyPeer item in _pp)
			{
				item.Early = null;
			}
			if (Coop && HostMode && !Cfg.TwoProcess)
			{
				CoopSendEarly();
			}
		}
		catch (Exception ex)
		{
			Log.Error("Saving the start state failed", ex.InnerException ?? ex);
			if (HostMode)
			{
				FailStart("couldn't save the game");
				return;
			}
			Status = "Recording failed: couldn't save the game (" + (ex.InnerException ?? ex).Message + ")";
			ShowNotice(Status, 15000);
			State = SessionState.Idle;
			return;
		}
		if (Cfg.TwoProcess)
		{
			RestartToContinue();
			return;
		}
		State = SessionState.Loading;
		Status = (Coop ? "Loading the game..." : "Recording: reloading the start state...");
		LoadHarnessSave();
	}

	/// <summary>--two-process: starts a new game process with --continue and this run folder (passing on the settings), then exits.</summary>
	private void RestartToContinue()
	{
		Config cfg = Cfg;
		List<string> list = new List<string>
		{
			"--auto",
			"--engine",
			cfg.Engine,
			"--continue",
			"\"" + _runDir + "\"",
			"--instance",
			"live"
		};
		if (cfg.QuickStart)
		{
			list.Add("--quick-start");
		}
		if (cfg.MultiCore)
		{
			list.Add("--multicore");
		}
		if (cfg.Parallel > 0)
		{
			list.Add("--parallel");
			list.Add(cfg.Parallel.ToString(CultureInfo.InvariantCulture));
		}
		if (cfg.Dx11) list.Add("--dx11");
		if (!string.IsNullOrEmpty(cfg.Window))
		{
			list.Add("--window");
			list.Add(cfg.Window);
		}
		if (cfg.Monitor > 0)
		{
			list.Add("--monitor");
			list.Add(cfg.Monitor.ToString(CultureInfo.InvariantCulture));
		}
		if (cfg.HarmonyEngine)
		{
			list.Add("--harmony-engine");
		}
		if (!cfg.SerializeTicks)
		{
			list.Add("--overlap");
		}
		if (cfg.ClearPoolsForced)
		{
			list.Add(cfg.ClearPools ? "--clear-pools" : "--keep-pools");
		}
		if (cfg.FieldsActive)
		{
			list.Add("--fields-active");
		}
		else if (cfg.FieldsPlayer)
		{
			list.Add("--fields-player");
		}
		else if (cfg.Fields)
		{
			list.Add("--fields");
		}
		else if (cfg.Verbose)
		{
			list.Add("--verbose");
		}
		if (cfg.FieldsEvery > 1)
		{
			list.Add("--fields-every");
			list.Add(cfg.FieldsEvery.ToString(CultureInfo.InvariantCulture));
		}
		if (cfg.DetailFrom >= 0 || cfg.DetailTo >= 0)
		{
			list.Add("--detail-window");
			list.Add(cfg.DetailFrom.ToString(CultureInfo.InvariantCulture));
			list.Add(cfg.DetailTo.ToString(CultureInfo.InvariantCulture));
		}
		string text = TABMP.ModInfo.LauncherPath(cfg.ModDir);
		string text2 = string.Join(" ", list);
		Log.Info("Start state saved; continuing the recording in a new game process: \"" + text + "\" " + text2);
		ShowNotice("Start state saved - the game restarts and loads it; keep playing there.", 10000);
		try
		{
			Process.Start(new ProcessStartInfo(text, text2)
			{
				UseShellExecute = true,
				WorkingDirectory = cfg.ModDir
			});
		}
		catch (Exception e)
		{
			Log.Error("Starting the new game process failed - reloading here instead", e);
			State = SessionState.Loading;
			LoadHarnessSave();
			return;
		}
		Diag.Shutdown("recording continues in a new process");
		Environment.Exit(0);
	}

	/// <summary>--continue: the new process loads the start state saved by the previous one and records on.</summary>
	private void StartContinueLoad()
	{
		_replayLoadStarted = true;
		try
		{
			_runDir = Cfg.Continue;
			Cheat.Active = Cfg.QuickStart;
			string path = SaveDir();
			CopyStartFile(Path.Combine(_runDir, "session.zxsav"), Path.Combine(path, RecSave + ".zxsav"));
			CopyStartFile(Path.Combine(_runDir, "session.zxcheck"), Path.Combine(path, RecSave + ".zxcheck"));
			Log.Info("Recording continues in this process: loading the start state of " + _runDir);
		}
		catch (Exception ex)
		{
			Log.Error("Continuing the recording failed", ex);
			Status = "Recording failed: " + ex.Message;
			ShowNotice(Status, 15000);
			return;
		}
		State = SessionState.Loading;
		Status = "Recording: loading the start state...";
		QueueMenuLoad();
	}

	/// <summary>
	/// After the start save has been reloaded: captures the start state (static walls of the physics world, the shared
	/// entities' state into start.bin, the world grid into grid.bin), writes the header with a new random seed and the
	/// next id, and begins the lockstep (record) or waits for the other player (host).
	/// </summary>
	private void BeginRecording()
	{
		if (Cheat.Active && !_resync)
		{
			Engine.WaitForGameLogic.Invoke(DXGame.Current, null);
			Cheat.ApplyAtStart();
		}
		_startIsResync = _resync;
		_resync = false;
		// 0.25.15: this game's tick rate, the host's (or the recording's) game rule; it goes in the header for the others.
		Driver.SetTickRate(Cfg.TickRate);
		// The session seed: any value will do, as long as every player gets the same one (it is in the header and Begin).
		ulong seed = (ulong)(DateTime.UtcNow.Ticks * 6364136223846793005L + 1442695040888963407L);
		long nextId = Math.Max(SimContext.NextId, SimContext.NextIdAfter(Engine.Entities(DXGame.Current)));
		// the starting input delay is in ticks at 30 a second: as many milliseconds at any tick rate
		int delay = Math.Max(1, (int)Math.Ceiling(Cfg.InputDelay * Driver.TickRate / 30.0));
		int num = 0;
		int num2 = 0;
		try
		{
			Stopwatch sw = Stopwatch.StartNew();
			Engine.WaitForGameLogic.Invoke(DXGame.Current, null);
			PhysicsRebuild.RunQueue("recording start");
			long tQueue = sw.ElapsedMilliseconds;
			List<PhysicsRebuild.StaticRect> list = PhysicsRebuild.StaticWalls();
			long tWalls = sw.ElapsedMilliseconds;
			byte[] array = StateSync.Capture();
			long tState = sw.ElapsedMilliseconds;
			using (BinaryWriter binaryWriter = new BinaryWriter(File.Create(Path.Combine(_runDir, "start.bin"))))
			{
				binaryWriter.Write(list.Count);
				foreach (PhysicsRebuild.StaticRect item in list)
				{
					binaryWriter.Write(item.X);
					binaryWriter.Write(item.Y);
					binaryWriter.Write(item.W);
					binaryWriter.Write(item.H);
					binaryWriter.Write(item.Mass);
					binaryWriter.Write(item.Cat);
					binaryWriter.Write(item.Col);
				}
				binaryWriter.Write(array.Length);
				binaryWriter.Write(array);
				Ownership.Write(binaryWriter);
				Colonies.Write(binaryWriter);
				WaveSplit.Write(binaryWriter);
				TeamHud.Write(binaryWriter);
			}
			num = list.Count;
			num2 = array.Length / 1024;
			long tWrite = sw.ElapsedMilliseconds;
			File.WriteAllBytes(Path.Combine(_runDir, "grid.bin"), GridSync.Capture());
			// From here the grid's resource cells must change only inside the simulation.
			GridSync.FreezeResources("captured for the recording");
			// 0.20.1: the host's crops are made again from the map it sends, like the other players' (a load leaves crops
			// under buildings for a few ticks, which the others' rebuilt fields don't have)
			TABMP.Sim.Crops.Rebuild("the host's map, as sent", required: HostMode);
			if (HostMode)
			{
				_startDigest = Checksum.StartDigest(nextId);
				Log.Info($"Co-op: captured start state {_startDigest:X16}");
			}
			// 0.11.2: where the start state's capture spends its time (a resync waits for it)
			Log.Info($"Start state captured in {sw.ElapsedMilliseconds} ms: physics queue {tQueue}, static walls {tWalls - tQueue}, entity state {tState - tWalls}, start.bin {tWrite - tState}, grid {sw.ElapsedMilliseconds - tWrite}" + ResyncT);
		}
		catch (Exception e) when (!HostMode)
		{
			Log.Error("Capturing the start state failed", e);
			Status = "Recording failed: couldn't capture the start state";
			State = SessionState.Idle;
			return;
		}
		string text = GridHash();
		Log.Info("World grid hash at the start: " + text);
		WriteHeader(_runDir, seed, nextId, delay, new Dictionary<string, string>
		{
			{
				"walls",
				num.ToString()
			},
			{
				"startstate_kb",
				num2.ToString()
			},
			{ "gridhash", text },
			{ "startdigest", HostMode ? _startDigest.ToString("X16") : "" },
			{
				"resync",
				_startIsResync ? "1" : "0"
			},
			{
				"quickwave",
				Cheat.WaveName ?? ""
			},
			{
				"updateorder",
				Cfg.UpdateOrder ?? ""
			},
			{
				"tilecells",
				(Cfg.UpdateOrder == "tiles") ? ((Cfg.TileCells > 0) ? Cfg.TileCells : 16).ToString() : ""
			},
			{
				"tilecolours",
				(Cfg.UpdateOrder == "tiles") ? ((Cfg.TileColours > 1) ? Cfg.TileColours : 3).ToString() : ""
			},
			{
				"tickrate",
				Driver.TickRate.ToString(CultureInfo.InvariantCulture)
			},
			{
				// 0.25.16: the host's game rule (drawing only): the players' units at the frame rate, move orders at the click
				"clientsim",
				Cfg.ClientSim ? "1" : "0"
			}
		});
		_w = new RunWriter(_runDir, commands: true);
		TraceDump.Fields = Cfg.Fields;
		if (Cfg.Verbose)
		{
			TraceDump.Open(_runDir);
		}
		if (Cfg.DrawTrace)
		{
			DrawTrace.Open(_runDir);
		}
		Profiler.Reset();
		Profiler.On = Cfg.Profile;
		Engine.Fast = Cfg.FastPaths;
		SimContext.FastReseed = Cfg.FastPaths;
		if (HostMode)
		{
			CoopHostReady(seed, nextId, delay);
			return;
		}
		BeginLockstep(seed, nextId, delay, paused: true, replay: false);
		Status = "";
		ShowNotice("TABMP RECORDING - press Space to unpause and play. Quit to the menu or exit the game to finish.", 15000);
	}

	/// <summary>Writes header.txt: the version, settings and start parameters a replay or client needs, plus the load checksums.</summary>
	private void WriteHeader(string dir, ulong seed, long nextId, int delay, Dictionary<string, string> extra)
	{
		List<KeyValuePair<string, string>> list = new List<KeyValuePair<string, string>>
		{
			new KeyValuePair<string, string>("version", (TABMP.ModInfo.Version)),
			new KeyValuePair<string, string>("mode", Cfg.Describe()),
			new KeyValuePair<string, string>("created", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)),
			new KeyValuePair<string, string>("engine", Embedded.DXVisionSource + " " + Embedded.DXVisionMd5),
			new KeyValuePair<string, string>("cores", Environment.ProcessorCount.ToString()),
			new KeyValuePair<string, string>("seed", seed.ToString("X16")),
			new KeyValuePair<string, string>("nextid", nextId.ToString(CultureInfo.InvariantCulture)),
			new KeyValuePair<string, string>("delay", delay.ToString()),
			new KeyValuePair<string, string>("checksum", Cfg.ChecksumInterval.ToString(CultureInfo.InvariantCulture)),
			new KeyValuePair<string, string>("checksumlife", Checksum.HashLife ? "1" : "0"),
			new KeyValuePair<string, string>("loadhash", _loadHash.ToString("X16")),
			new KeyValuePair<string, string>("loadids", _loadIds.ToString()),
			new KeyValuePair<string, string>("census", _census.ToString("X16")),
			new KeyValuePair<string, string>("censustext", _censusText),
			new KeyValuePair<string, string>("verbose", Cfg.Verbose ? "1" : "0"),
			new KeyValuePair<string, string>("tickstats", Cfg.TickStats ? "1" : "0"),
			new KeyValuePair<string, string>("quickstart", Cheat.Active ? "1" : "0"),
			new KeyValuePair<string, string>("quicktechs", Cfg.QuickTechs ? "1" : "0"),
			new KeyValuePair<string, string>("enginefixes", EngineHooks.Active ? "hooks" : "harmony"),
			new KeyValuePair<string, string>("pools", Cfg.ClearPools ? "cleared" : "kept"),
			new KeyValuePair<string, string>("lean", Cfg.Lean ? "1" : "0"),
			new KeyValuePair<string, string>("serializeticks", Cfg.SerializeTicks ? "1" : "0"),
			new KeyValuePair<string, string>("drawtrace", Cfg.DrawTrace ? "1" : "0"),
			new KeyValuePair<string, string>("watch", Cfg.Watch ? "1" : "0"),
			new KeyValuePair<string, string>("betweenflush", Cfg.BetweenFlush ? "1" : "0"),
			new KeyValuePair<string, string>("reload", (!Recording) ? "" : (_seamless ? "seamless" : "menu"))
		};
		if (extra != null)
		{
			list.AddRange(extra);
		}
		RunFiles.WriteHeader(dir, list);
	}

	/// <summary>
	/// Replay / client: reads the recording (header, checksums, commands, camera; or a reference run's checksums to
	/// compare with instead) and loads its save: from the level directly for a client's resync, else from the menu.
	/// </summary>
	private void StartReplayLoad()
	{
		_replayLoadStarted = true;
		_preloadsLeft = Math.Max(0, Cfg.Preload);
		try
		{
			_ref = RunFiles.ReadHeader(_recDir);
			// 0.25.1: the checksum interval is the host's (or the recording's) choice, in the start state's header, so
			// every PC hashes the same ticks; a recording made before the header carried it hashed every tick, and a
			// value the snapshots can't follow (it must divide 30) is ignored.
			Cfg.ChecksumInterval = 1;
			if (int.TryParse(Get("checksum"), out int ci) && ci != 1)
			{
				if (Config.ValidChecksumInterval(ci))
				{
					Cfg.ChecksumInterval = ci;
				}
				else
				{
					Log.Warn($"The checksum interval {ci} in the start state's header doesn't divide 30 - hashing every tick");
				}
			}
			// 0.25.18: life is in the checksum when the header says so (a recording made before has none in its checksums)
			Checksum.HashLife = Get("checksumlife") == "1";
			if (!Checksum.HashLife)
			{
				Log.Info("Checksums: without life, as this recording was made (before 0.25.18)");
			}
			if (!Cfg.TickStatsForced)
			{
				Cfg.TickStats = !_ref.TryGetValue("tickstats", out var value) || value != "0";
			}
			Cheat.Active = _ref.TryGetValue("quickstart", out var value2) && value2 == "1";
			// mc21: whether the quick start researched every technology is the host's choice (it was taken from this PC's
			// own settings, so a client granted every technology the host had left to research)
			Cfg.QuickTechs = !_ref.TryGetValue("quicktechs", out var valueQt) || valueQt != "0";
			if (Cheat.Active)
			{
				Log.Info("Quick-start recording: storage held at " + 999 + " as in the recording");
			}
			if (!Cfg.BetweenFlushForced)
			{
				Cfg.BetweenFlush = !_ref.TryGetValue("betweenflush", out var value3) || value3 != "0";
			}
			if (!Cfg.ClearPoolsForced)
			{
				Cfg.ClearPools = _ref.TryGetValue("pools", out var value4) && value4 == "cleared";
			}
			Cfg.Lean = (_ref.TryGetValue("lean", out var value5) ? (value5 == "1") : (_ref.TryGetValue("mode", out var value6) && value6.Contains("every=")));
			Log.Info("Colony stats: " + (Cfg.TickStats ? "recomputed once per tick (driver)" : "recomputed every frame (HUD, original)"));
			_refHashes = RunFiles.ReadHashes(_recDir, requireComplete: Replaying && string.IsNullOrEmpty(Cfg.Reference));
			_refTraces = RunFiles.ReadTraces(_recDir);
			_refSnaps = RunFiles.ReadSnaps(_recDir);
			_refCmds = RunWriter.ReadCommands(_recDir);
			_refCamera = RunWriter.ReadCamera(_recDir);
			_refGlobals = RunWriter.ReadGlobals(_recDir);
			if (!string.IsNullOrEmpty(Cfg.Reference) && !Directory.Exists(Cfg.Reference))
			{
				string text = Directory.GetDirectories(_recDir, "replay-*-" + Cfg.Reference).OrderBy((string x) => x, StringComparer.Ordinal).LastOrDefault();
				if (text != null)
				{
					Cfg.Reference = text;
				}
				else
				{
					throw new InvalidDataException("Reference run not found: " + Cfg.Reference);
				}
			}
			if (!string.IsNullOrEmpty(Cfg.Reference) && Directory.Exists(Cfg.Reference))
			{
				_refHashes = RunFiles.ReadHashes(Cfg.Reference, requireComplete: true);
				_refTraces = RunFiles.ReadTraces(Cfg.Reference);
				_refSnaps = RunFiles.ReadSnaps(Cfg.Reference);
				_refGlobals = RunWriter.ReadGlobals(Cfg.Reference);
				Log.Info($"Comparing against the reference run {Path.GetFileName(Cfg.Reference)} ({_refHashes.Count} ticks), not the recording");
			}
			_lastTick = ((_refHashes.Count == 0) ? (-1) : _refHashes.Keys.Max());
			// The file can also end cleanly one or more rows too soon. The recorder writes
			// the last completed simulation tick, which may fall between two checksum ticks.
			if (Replaying && long.TryParse(Get("lasttick"), out long end) && end >= 0)
			{
				if (Cfg.MaxTicks > 0) end = Math.Min(end, Cfg.MaxTicks - 1);
				long lastCheck = end - end % Cfg.ChecksumInterval;
				if (_lastTick < lastCheck) throw new InvalidDataException($"Missing final checksum at tick {lastCheck}");
			}
			if (Cfg.MaxTicks > 0 && _lastTick > Cfg.MaxTicks - 1)
			{
				_lastTick = Cfg.MaxTicks - 1;
				Log.Info($"Replay limited to ticks 0..{_lastTick} (--max-ticks)");
			}
			int num = _refCmds.Values.Sum((List<NetCommand>[] a) => a.Sum((List<NetCommand> l) => l.Count));
			Log.Info($"Recording {Path.GetFileName(_recDir)}: {_refHashes.Count} ticks (last {_lastTick}), {num} commands, {_refSnaps.Count} snapshots, {_refTraces.Count} trace hashes; " + "recorded with " + (_ref.TryGetValue("engine", out var value7) ? value7 : "?") + ", " + (_ref.TryGetValue("mode", out var value8) ? value8 : "?"));
			if (IsClient)
			{
				// A client has no recorded ticks: it runs for as long as the host does.
				_lastTick = long.MaxValue;
			}
			if (_lastTick < 0)
			{
				throw new InvalidDataException("The recording has no ticks");
			}
			if (!_ref.ContainsKey("globals") && !Coop)   // 0.11.4: a co-op start state has no recorded ticks yet
			{
				Log.Warn("The recording was made before TABMP 0.2.11 (smaller checksum): every tick will differ. Make a new recording.");
			}
			string value9;
			bool flag = _ref.TryGetValue("verbose", out value9) && value9 == "1";
			string value10;
			string text2 = (_ref.TryGetValue("mode", out value10) ? value10 : "");
			bool flag2 = text2.Contains("playerfields") || text2.Contains("activefields");
			bool flag3 = text2.Contains("activefields");
			_traceCmp = Cfg.Verbose && flag && flag2 == Cfg.FieldsPlayer && flag3 == Cfg.FieldsActive;
			if (Cfg.Verbose && !_traceCmp)
			{
				Log.Warn("Verbose detail differs from the recording's: trace hashes can't be compared (checksums still are)");
			}
			string path = SaveDir();
			CopyStartFile(Path.Combine(_recDir, "session.zxsav"), Path.Combine(path, RecSave + ".zxsav"));
			CopyStartFile(Path.Combine(_recDir, "session.zxcheck"), Path.Combine(path, RecSave + ".zxcheck"));
		}
		catch (Exception ex)
		{
			Log.Error("Reading the recording failed", ex);
			if (IsClient)
			{
				FailStart("couldn't read the host's save");
				return;
			}
			Status = "Replay failed: " + ex.Message;
			ShowNotice(Status, 15000);
			if (Replaying && Cfg.QuitAtEnd) Environment.Exit(2);
			return;
		}
		State = SessionState.Loading;
		Status = "Replay: loading the recording's start state...";
		if (IsClient && InLevel())
		{
			Status = "Co-op: loading the host's game...";
			LeaveLevelThenLoad(RecSave);
		}
		else
		{
			QueueMenuLoad();
		}
	}

	/// <summary>Loads the start save once the main menu has settled (<see cref="PumpPendingLoad"/>).</summary>
	private void QueueMenuLoad()
	{
		_expectingLoad = true;
		_levelShownPending = false;
		_pendingLoad = RecSave;
		_menuFrames = 0;
		_pendingSince = -1.0;
		_gpuWaitSince = -1.0;
		Log.Info("Waiting for the main menu to settle before loading");
	}

	/// <summary>Retries a load the game ignored (no level 45 s after the request), up to 3 attempts.</summary>
	private void LoadWatchdog()
	{
		if (State != SessionState.Loading || _loadRequestedAt < 0.0 || _levelShownPending || _pendingLoad != null || Now - _loadRequestedAt < 45000.0)
		{
			return;
		}
		_loadRequestedAt = -1.0;
		if (_loadRetries++ >= 2)
		{
			if (Coop)
			{
				FailStart("the game ignored the load 3 times");
				return;
			}
			Status = "Loading the start state failed (the game ignored the load 3 times)";
			ShowNotice(Status, 30000);
			Log.Error(Status);
			return;
		}
		Log.Warn($"No level 45 s after the load request - retrying (attempt {_loadRetries + 1})");
		if (InLevel())
		{
			LeaveLevelThenLoad(RecSave);
		}
		else
		{
			QueueMenuLoad();
		}
	}

	/// <summary>
	/// Replay / client, after the start save is loaded: applies the recorded start state (walls, entity states, grid),
	/// opens the replay's run folder and report, and begins the lockstep (replay) or tells the host it is ready (client).
	/// A client whose save came early waits here for the rest of the start state.
	/// </summary>
	private void BeginReplay()
	{
		if (IsClient && !_coopRestReady)
		{
			_beginPending = true;
			Status = "Loaded - waiting for the host to finish loading...";
			Log.Info("Co-op: loaded the host's save before the rest of its start state - waiting for it");
			return;
		}
		if (IsClient && _coopEarly)
		{
			_ref = RunFiles.ReadHeader(_recDir);
		}
		if (IsClient && (Get("checksumlife") != "1" || !Checksum.HashLife))
		{
			throw new InvalidDataException("Missing unit life checks in the start state");
		}
		if (Cfg.Affinity != 0L)
		{
			Boot.ApplyAffinity(Cfg.Affinity);
		}
		Cheat.WaveName = Get("quickwave");
		Cfg.QuickTechs = Get("quicktechs") != "0";
		AdoptSimulationMode();
		if (Cheat.Active && Get("resync") != "1")
		{
			Engine.WaitForGameLogic.Invoke(DXGame.Current, null);
			Cheat.ApplyAtStart();
		}
		string text = (IsClient ? "coop-client" : Cfg.Describe().Replace("replay ", "").Replace(' ', '_')
			.Replace("=", "")
			.Replace("0x", ""));
		char[] invalidFileNameChars = Path.GetInvalidFileNameChars();
		foreach (char oldChar in invalidFileNameChars)
		{
			text = text.Replace(oldChar, '-');
		}
		_runDir = Path.Combine(_recDir, "replay-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" + text + (string.IsNullOrEmpty(Cfg.Instance) ? "" : ("-" + Cfg.Instance)));
		Directory.CreateDirectory(_runDir);
		_report.Clear();
		_report.AppendLine(("TABMP " + TABMP.ModInfo.Version + " replay of ") + Path.GetFileName(_recDir));
		_report.AppendLine($"  this run:  {Cfg.Describe()}, engine {Embedded.DXVisionSource} {Embedded.DXVisionMd5}, {Environment.ProcessorCount} cores");
		_report.AppendLine("  recording: " + Get("mode") + ", engine " + Get("engine") + ", " + Get("created"));
		string text2 = ((Get("loadhash") == _loadHash.ToString("X16")) ? "the same" : string.Format("DIFFERENT (recording {0}, here {1:X16})", Get("loadhash"), _loadHash));
		_report.AppendLine(string.Format("  state after loading: {0}; census {1}; ids allocated while loading {2} (recording {3})", text2, (Get("census") == _census.ToString("X16")) ? "the same" : "DIFFERENT", _loadIds, Get("loadids")));
		if (Get("census") != _census.ToString("X16"))
		{
			_report.AppendLine("    census here:      " + _censusText + "\n    census recording: " + Get("censustext"));
		}
		try
		{
			Engine.WaitForGameLogic.Invoke(DXGame.Current, null);
			PhysicsRebuild.RunQueue("replay start");
			using (BinaryReader binaryReader = new BinaryReader(File.OpenRead(Path.Combine(_recDir, "start.bin"))))
			{
				int num = binaryReader.ReadInt32();
				List<PhysicsRebuild.StaticRect> list = new List<PhysicsRebuild.StaticRect>();
				for (int j = 0; j < num; j++)
				{
					list.Add(new PhysicsRebuild.StaticRect
					{
						X = binaryReader.ReadSingle(),
						Y = binaryReader.ReadSingle(),
						W = binaryReader.ReadSingle(),
						H = binaryReader.ReadSingle(),
						Mass = binaryReader.ReadSingle(),
						Cat = binaryReader.ReadUInt32(),
						Col = binaryReader.ReadUInt32()
					});
				}
				byte[] data = binaryReader.ReadBlock();
				Ownership.Read(binaryReader);
				Colonies.Read(binaryReader);
				WaveSplit.Read(binaryReader);
				TeamHud.Read(binaryReader);
				Stopwatch sw = Stopwatch.StartNew();
				PhysicsRebuild.ReconcileWalls(list);
				long tWalls = sw.ElapsedMilliseconds;
				string text3 = IsClient ? StateSync.ApplyRequired(data) : StateSync.Apply(data);
				Log.Info("Recorded start state applied: " + text3 + $" (walls {tWalls} ms, entity state {sw.ElapsedMilliseconds - tWalls} ms)" + ResyncT);
				_report.AppendLine("  recorded start state applied: " + text3);
			}
			_gridLoaded = GridHash();
			string path = Path.Combine(_recDir, "grid.bin");
			string text4 = IsClient ? GridSync.ApplyRequired(File.ReadAllBytes(path))
				: File.Exists(path) ? GridSync.CompareAndApply(File.ReadAllBytes(path), Cfg.GridFix)
				: "the recording has no grid.bin (recorded by TABMP before 0.2.5) - not compared";
			Log.Info("World grid vs the recording: " + text4);
			_report.AppendLine("  world grid (hash after loading " + _gridLoaded + ", recording " + Get("gridhash") + "): " + text4);
		}
		catch (Exception ex) when (!IsClient)
		{
			_replayFailure = "couldn't apply the recorded start state";
			Log.Error("Applying the recorded start state failed", ex);
			_report.AppendLine("  applying the recorded start state FAILED: " + ex.Message);
		}
		ulong seed = ulong.Parse(Get("seed"), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
		long nextId = long.Parse(Get("nextid"), CultureInfo.InvariantCulture);
		int delay = int.Parse(Get("delay"), CultureInfo.InvariantCulture);
		if (IsClient)
		{
			if (SimContext.NextIdAfter(Engine.Entities(DXGame.Current)) > nextId)
				throw new InvalidDataException("A loaded entity exceeds the agreed next ID");
			_startDigest = Checksum.StartDigest(nextId);
			if (!ulong.TryParse(Get("startdigest"), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong expected)
				|| expected != _startDigest)
				throw new InvalidDataException($"Start state differs after application: host {expected:X16}, here {_startDigest:X16}");
		}
		WriteHeader(_runDir, seed, nextId, delay, new Dictionary<string, string>
		{
			{ "recording", _recDir },
			{ "gridhash_loaded", _gridLoaded },
			{
				"gridhash",
				GridHash()
			},
			{
				"gridfix",
				Cfg.GridFix ? "1" : "0"
			}
		});
		_w = new RunWriter(_runDir, commands: false);
		TraceDump.Fields = Cfg.Fields;
		if (Cfg.Verbose)
		{
			TraceDump.Open(_runDir);
		}
		if (Cfg.DrawTrace)
		{
			DrawTrace.Open(_runDir);
		}
		Profiler.Reset();
		Profiler.On = Cfg.Profile;
		Engine.Fast = Cfg.FastPaths;
		SimContext.FastReseed = Cfg.FastPaths;
		if (IsClient)
		{
			CoopClientReady(seed, nextId, delay);
			return;
		}
		BeginLockstep(seed, nextId, delay, paused: false, replay: true);
		Lock.Preload(_refCmds.Where((KeyValuePair<long, List<NetCommand>[]> kv) => kv.Value[0].Count > 0).ToDictionary((KeyValuePair<long, List<NetCommand>[]> kv) => kv.Key, (KeyValuePair<long, List<NetCommand>[]> kv) => kv.Value[0]), _lastTick);
		_ticksAtStart = 0L;
		_startedAt = Now;
		_camTickDone = -1L;
		_camFollowed = (_camOverridden = 0);
		string text5 = ((_refCamera == null || _refCamera.Count == 0) ? "not recorded (recording made before TABMP 0.2.8)" : (CameraFollow ? $"following the recorded camera ({_refCamera.Count} ticks)" : ((Cfg.CameraJitter > 0.0) ? $"camera jitter every {Cfg.CameraJitter:0.#} s (recorded camera ignored)" : "camera left where the load put it (--camera-base)")));
		Log.Info("Camera: " + text5);
		_report.AppendLine("  camera: " + text5);
		if (_refCamera != null && _refCamera.TryGetValue(0L, out var value) && CameraFollow)
		{
			DXScene.Current.CameraArea = new RectangleF(value[0], value[1], value[2], value[3]);
		}
		_nextCamera = Now + Math.Max(1.0, Cfg.CameraJitter) * 1000.0;
		Status = "";
		ShowNotice($"TABMP REPLAY of {Path.GetFileName(_recDir)} ({_lastTick + 1} ticks). Don't click in this window - input is ignored.", 10000);
	}

	/// <summary>The world grid's hash (for the header and the log).</summary>
	private static string GridHash()
	{
		try
		{
			return GridSync.Hash().ToString("X16");
		}
		catch (Exception ex)
		{
			return "? " + ex.Message;
		}
	}

	/// <summary>A value from the recording's header, or "".</summary>
	private string Get(string k)
	{
		if (_ref == null || !_ref.TryGetValue(k, out var value))
		{
			return "";
		}
		return value;
	}

	/// <summary>The game's window (from the renderer, else the first open form).</summary>
	private static Form MainForm()
	{
		try
		{
			IDXRenderer iDXRenderer = DXPlatform.Current?.GetRenderer();
			if (iDXRenderer?.GetType().GetField("_MainWin", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(iDXRenderer) is Control control)
			{
				return control.FindForm() ?? (control as Form);
			}
		}
		catch
		{
		}
		IEnumerator enumerator = Application.OpenForms.GetEnumerator();
		try
		{
			if (enumerator.MoveNext())
			{
				return (Form)enumerator.Current;
			}
		}
		finally
		{
			IDisposable disposable = enumerator as IDisposable;
			if (disposable != null)
			{
				disposable.Dispose();
			}
		}
		return null;
	}

	/// <summary>The Direct3D device's cooperative level (e.g. Ok, DeviceLost), for the log.</summary>
	public static string GpuState()
	{
		try
		{
			IDXRenderer iDXRenderer = DXPlatform.Current?.GetRenderer();
			object obj = iDXRenderer?.GetType().GetField("_D3DDevice")?.GetValue(iDXRenderer);
			if (obj == null)
			{
				return "no device";
			}
			object obj2 = obj.GetType().GetMethod("TestCooperativeLevel")?.Invoke(obj, null);
			return (obj2?.GetType().GetProperty("Name")?.GetValue(obj2) as string) ?? obj2?.ToString() ?? "?";
		}
		catch (Exception ex)
		{
			return "? " + (ex.InnerException ?? ex).Message;
		}
	}

	/// <summary>False while rendering errors keep coming (20 or more a second): the graphics device is lost.</summary>
	private bool RenderHealthy()
	{
		if (Now - _renderErrAt >= 1000.0)
		{
			long num = Interlocked.Read(ref Diag.RenderErrors);
			bool flag = Now - _renderErrAt < 2500.0;
			_renderOk = !flag || num - _renderErrPrev < 20;
			_renderErrPrev = num;
			_renderErrAt = Now;
		}
		return _renderOk;
	}

	/// <summary>Reloads the start save (TABMP_Rec), after the level's intro if one is running.</summary>
	private void LoadHarnessSave()
	{
		Lock = null;
		SimContext.Active = false;
		Deferred.Clear();
		Paths.Clear();
		Mayors.Reset();
		EndGame.Reset();
		Fallen.Reset();
		if (InLevel() && IntroRunning())
		{
			Log.Info("Waiting for the level intro to finish before loading");
			_waitIntroFor = RecSave;
			_waitIntroFrames = 0;
		}
		else
		{
			LeaveLevelThenLoad(RecSave);
		}
	}

	/// <summary>
	/// The save slot the start state goes through (the game's save folder\TABMP_Rec.zxsav). It can't be renamed: the
	/// game ties a save's password to its file name, so the host's TABMP_Rec only loads as TABMP_Rec (0.14.2 tried a slot
	/// per game; the client couldn't load the host's save under another name).
	/// </summary>
	public static string RecSave => RunFiles.SaveName;

	/// <summary>
	/// 0.14.3: copies a start-state file into the save folder unless an identical file is already there. With two games
	/// on one PC (e.g. GOG and Steam, which share the save folder) the host has just written that very file and is
	/// reloading it; overwriting it then made the host's load fail ("the process cannot access the file"). A locked
	/// file is retried for up to 2 s.
	/// </summary>
	private static void CopyStartFile(string src, string dst)
	{
		for (int attempt = 0; ; attempt++)
		{
			try
			{
				if (File.Exists(dst) && new FileInfo(dst).Length == new FileInfo(src).Length && SameBytes(src, dst))
				{
					Log.Info("Start state: " + Path.GetFileName(dst) + " is already in the save folder (another game on this PC wrote it) - not copied");
					return;
				}
				File.Copy(src, dst, overwrite: true);
				return;
			}
			catch (IOException e) when (attempt < 20)
			{
				if (attempt == 0)
				{
					Log.Info("Start state: " + Path.GetFileName(dst) + " is busy (" + e.Message + ") - retrying");
				}
				System.Threading.Thread.Sleep(100);
			}
		}
	}

	private static bool SameBytes(string a, string b)
	{
		using (FileStream fa = new FileStream(a, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
		using (FileStream fb = new FileStream(b, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
		{
			using (var md5 = MD5.Create())
			{
				byte[] ha = md5.ComputeHash(fa);
				byte[] hb = md5.ComputeHash(fb);
				return ha.SequenceEqual(hb);
			}
		}
	}

	/// <summary>
	/// Loads a save from a level: seamlessly (without the main menu) when possible, otherwise by returning to the main
	/// menu first (<see cref="PumpPendingLoad"/> loads it there).
	/// </summary>
	private void LeaveLevelThenLoad(string name)
	{
		_expectingLoad = true;
		_levelShownPending = false;
		// 0.11.4: the joining player's resync loads seamlessly too (it went round the main menu: about 6 s more)
		if (InLevel() && (Recording || (IsClient && Coop && _incomingResync)) && name == RecSave && Cfg.SeamlessReload && SeamlessReload.Available && RenderHealthy())
		{
			Log.Info("Reloading the start state from the level (seamless: no main menu)" + ResyncT);
			_seamless = true;
			MenuShown = false;
			SeamlessReload.Armed = true;
			ResetWaitCursor();
			DoLoad(name);
			if (State == SessionState.Idle)
			{
				SeamlessReload.Armed = false;
			}
			return;
		}
		_seamless = false;
		if (InLevel())
		{
			Log.Info("Returning to the main menu before loading");
			MenuShown = false;
			_pendingLoad = name;
			_menuFrames = 0;
			_pendingSince = -1.0;
			_gpuWaitSince = -1.0;
			try
			{
				// a load is coming: not the end screen's Continue (EndGame.ContinueToLauncher)
				EndGame.LeavingForLoad = true;
				try
				{
					G.M("Class39::method_41").Invoke(DXGame.Current, new object[2] { null, true });
				}
				finally
				{
					EndGame.LeavingForLoad = false;
				}
				return;
			}
			catch (Exception ex)
			{
				Log.Error("Return to menu failed", ex.InnerException ?? ex);
				_pendingLoad = null;
				DoLoad(name);
				return;
			}
		}
		DoLoad(name);
	}

	/// <summary>
	/// Every frame: starts a pending load once the intro has finished, the graphics device is healthy (it is nudged by
	/// minimising and restoring the window; up to 60 s) and the main menu has been steady for 45 frames (up to 20 s).
	/// </summary>
	private void PumpPendingLoad()
	{
		if (_waitIntroFor != null)
		{
			if (!IntroRunning() || ++_waitIntroFrames >= 1200)
			{
				string waitIntroFor = _waitIntroFor;
				_waitIntroFor = null;
				LeaveLevelThenLoad(waitIntroFor);
			}
		}
		else
		{
			if (_pendingLoad == null)
			{
				return;
			}
			if (_gpuWaitSince < 0.0)
			{
				_gpuWaitSince = Now;
			}
			if (!RenderHealthy() && Now - _gpuWaitSince < 60000.0)
			{
				if (Now - _gpuLastLog > 5000.0)
				{
					_gpuLastLog = Now;
					Log.Warn($"Load of {_pendingLoad} waits: the graphics device is lost (rendering errors {Diag.RenderErrors}, device {GpuState()}) - waiting for it to be restored");
					ShowNotice("The game's graphics were reset by Windows - click on this game window to continue loading");
					try
					{
						Form form = MainForm();
						if (form != null)
						{
							if (Now - _gpuWaitSince > 4000.0 && Now - _gpuLastKick > 15000.0)
							{
								_gpuLastKick = Now;
								Log.Info("Graphics device: minimising and restoring the game window to get the device back");
								form.WindowState = FormWindowState.Minimized;
								form.WindowState = FormWindowState.Normal;
							}
							form.Activate();
							form.BringToFront();
						}
					}
					catch (Exception ex)
					{
						Log.Warn("Graphics device recovery: " + ex.Message);
					}
				}
				_pendingSince = Now;
				return;
			}
			if (!_renderOk)
			{
				Log.Warn("Load: the graphics device still reports errors after 60 s - loading anyway");
			}
			if (_changingScene == null)
			{
				_changingScene = G.F("Class39::bool_7");
			}
			bool flag = (bool)_changingScene.GetValue(DXGame.Current);
			if (_pendingSince < 0.0)
			{
				_pendingSince = Now;
			}
			if (flag || InLevel() || !MenuShown)
			{
				_menuFrames = 0;
				if (Now - _pendingLastLog > 5000.0)
				{
					_pendingLastLog = Now;
					Log.Info($"Load of {_pendingLoad} waiting for the main menu: changingScene={flag} inLevel={InLevel()} menuShown={MenuShown} ({(Now - _pendingSince) / 1000.0:0} s)");
				}
				if (!(Now - _pendingSince > 20000.0) || InLevel())
				{
					return;
				}
				Log.Warn("Load: the main menu never settled - loading anyway");
			}
			else if (++_menuFrames < 45)
			{
				return;
			}
			_pendingSince = -1.0;
			_gpuWaitSince = -1.0;
			ResetWaitCursor();
			string pendingLoad = _pendingLoad;
			_pendingLoad = null;
			DoLoad(pendingLoad);
		}
	}

	/// <summary>Loads a save with the game's own load (Class39::method_30); a client's load goes through the save filter.</summary>
	private void DoLoad(string name)
	{
		Log.Info("Loading " + name);
		SaveFilter.Enforce = IsClient && Cfg.SaveFilter;
		// The load counter restarts at 0, so the ids handed out while loading are the same on every PC.
		SimContext.StartLoad();
		LevelSetupDone = false;
		_expectingLoad = true;
		_loadRequestedAt = Now;
		try
		{
			G.M("Class39::method_30").Invoke(DXGame.Current, new object[1] { name });
		}
		catch (Exception ex)
		{
			Log.Error("Loading failed", ex.InnerException ?? ex);
			if (Coop)
			{
				FailStart("couldn't load the saved game");
				return;
			}
			Status = "Loading failed: " + (ex.InnerException ?? ex).Message;
			ShowNotice(Status, 15000);
			_expectingLoad = false;
			SimContext.DeterministicLoad = false;
			State = SessionState.Idle;
		}
	}

	/// <summary>Replay / client: the tick rate of the recording / host (a game rule), and its update order and tile layout
	/// unless given on the command line.</summary>
	private void AdoptSimulationMode()
	{
		// 0.25.15: a recording made before the tick rate was a setting ran at 30
		Driver.SetTickRate(int.TryParse(Get("tickrate"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int rate) ? rate : Config.DefaultTickRate);
		if (Driver.TickRate != Config.DefaultTickRate)
		{
			Log.Info($"Tick rate: {Driver.TickRate} a second, as {(IsClient ? "the host" : "the recording")}");
		}
		// 0.25.16: the client simulation, the host's / recording's rule (a recording made before it was one: this PC's)
		string clientSim = Get("clientsim");
		if (!string.IsNullOrEmpty(clientSim))
		{
			Cfg.ClientSim = clientSim != "0";
			if (!Cfg.ClientSim)
			{
				Log.Info($"Client simulation: off, as {(IsClient ? "the host" : "the recording")}");
			}
		}
		if (!string.IsNullOrEmpty(_orderExplicit))
		{
			Cfg.UpdateOrder = _orderExplicit;
			Cfg.TileCells = _tileCellsExplicit;
			Cfg.TileColours = _tileColoursExplicit;
			return;
		}
		string text = Get("updateorder") ?? "";
		Cfg.UpdateOrder = (text.StartsWith("tiles") ? "tiles" : "");
		int.TryParse(Get("tilecells") ?? "", out Cfg.TileCells);
		int.TryParse(Get("tilecolours") ?? "", out Cfg.TileColours);
		if (Cfg.UpdateOrder != "")
		{
			Log.Info(string.Format("Simulation: multi-core (tiles), as {0} - {1}x{2} tiles", IsClient ? "the host" : "the recording", Cfg.TileCells, Cfg.TileColours));
		}
	}

	/// <summary>
	/// Starts the lockstep: the session seed and next id, clears every per-game cache (deferred work, paths, checksums,
	/// pools) so all players start equal, creates the lockstep (2 players or a 3+ player roster) and starts the driver.
	/// </summary>
	private void BeginLockstep(ulong seed, long nextId, int delay, bool paused, bool replay)
	{
		Driver.ResetOrder();
		Watch.Reset();
		SimContext.SessionSeed = seed;
		long num = SimContext.NextIdAfter(Engine.Entities(DXGame.Current));
		if (num > nextId)
		{
			Log.Warn($"Simulation ids in use up to {num - 1}, above the agreed next id {nextId}");
		}
		SimContext.NextId = Math.Max(nextId, num);
		EnsureInputEnabled("lockstep begin");
		Deferred.Clear();
		Paths.Clear();
		Checksum.Clear();
		Mayors.Reset();
		EndGame.Reset();
		Fallen.Reset();
		Cheat.ResetSession();
		if (Cfg.ClearPools)
		{
			Pools.Clear();
		}
		else
		{
			Log.Info("Object pools kept as they are (--keep-pools, or a recording made before TABMP 0.3.7)");
		}
		Log.Info($"Before the session: sim path cache resets from outside the simulation {Paths.CacheResetsIgnored}, outside path requests {Paths.OutsideRequests} (counters restart now)");
		Log.Info($"Checksums: every {Cfg.ChecksumInterval} tick{((Cfg.ChecksumInterval == 1) ? "" : "s")}" + ((Cfg.ChecksumInterval > 1) ? " (a desync is found within that many ticks of the divergence)" : ""));
		Paths.CacheHits = (Paths.CacheResets = (Paths.CacheResetsIgnored = (Paths.OutsideRequests = 0L)));
		OutsideTouch.Reset();
		ILockstep @lock;
		if (!Coop || !Party)
		{
			ILockstep lockstep = new Lockstep(Me, delay, 0L, !Coop, replay);
			@lock = lockstep;
		}
		else
		{
			ILockstep lockstep = Cfg.NetNext
				? new NetNextLockstep(this, Me, HostMode, delay, 0L, _roster)
				: (ILockstep)new LockstepHub(Me, HostMode, delay, 0L, _roster);
			if (Cfg.NetNext)
			{
				Log.Info("NetNext lockstep: " + (HostMode ? "host" : "player") + " " + Me + ", " + _roster.Length + " players, delay " + delay + " ticks");
			}
			@lock = lockstep;
		}
		Lock = @lock;
		CoopBegin();
		if (Coop)
		{
			RecordSeed();
		}
		// teams: which colony each player plays (the host decides, from the players here and the level's table)
		ColonyMap.Begin(IsClient, replay, Get("colonymap"), IsClient || replay ? null : MapSeats(), IsClient || replay ? 0 : LevelColonies(), (Recording && !replay) ? _runDir : null);
		Ownership.Begin(DXGame.Current);
		Colonies.Begin(DXGame.Current);
		WaveSplit.Begin(DXGame.Current);
		TeamHud.Begin();
		Driver.Begin(DXGame.Current);
		Driver.DeferredRanFor = -1L;
		State = SessionState.Running;
		Replay.ResetPlacements();
		_betweenSeq = 0u;
		_betweenDone = -1L;
		_betweenPhaseDone = 0;
		_firstDiff = (_firstTraceDiff = -1L);
		_stopAt = long.MaxValue;
		_compared = 0L;
		_snapReports = 0;
		SetLocalPaused(paused);
		Log.Info(string.Format("Lockstep begin ({0}): seed {1:X} nextId {2} delay {3}", replay ? "replay" : "record", seed, nextId, delay));
		NetLog.Note(string.Format("lockstep begin ({0}): seed {1:X}, next id {2}, input delay {3}, {4} players", replay ? "replay" : "record", seed, nextId, delay, PlayerCount));
		if (Coop && !replay)
		{
			StartFramePulse();
			LoadScreen.Done();
		}
	}

	/// <summary>Returns this player's actual command sequence, or null if no input was accepted.</summary>
	public uint? QueueCommand(CmdKind kind, byte[] data)
	{
		ILockstep ls = Lock;
		if (ls == null || Replaying || State != SessionState.Running) return null;
		int seat = Party ? Array.IndexOf(_roster, Me) : Me;
		long key = NetCommand.IssueKey(ls.NextTick, seat, Party ? _roster.Length : 2);
		return ls.Queue((ushort)kind, data, key);
	}

	/// <summary>The lockstep committed this player's commands for a tick: sends them to the other player(s).</summary>
	public void SendCommit(long tick, List<NetCommand> cmds)
	{
		if (Coop)
		{
			CoopSendInput(tick, cmds);
		}
	}

	/// <summary>The commands that run in tick <paramref name="n"/>: written to the recording.</summary>
	public void OnTickCommands(long n, List<NetCommand> cmds)
	{
		if (Recording)
		{
			_w?.Commands(n, 0, cmds);
		}
	}

	/// <summary>
	/// Runs an event between two ticks instead of in one (e.g. a single player's recording of the mayor choice),
	/// recording it with its position:
	/// before tick N, phase 1 (before tick N's deferred work has run) or phase 2 (after it).
	/// Co-op choices always go through the lockstep, not the recording's between-tick path.
	/// </summary>
	public void RecordBetweenTicks(CmdKind kind, byte[] data, int player = 0)
	{
		if (!Coop && Recording && Lock != null)
		{
			long nextTick = Lock.NextTick;
			byte b = (byte)((Driver.DeferredRanFor != nextTick) ? 1 : 2);
			NetCommand netCommand = new NetCommand
			{
				Player = (byte)player,
				Kind = (ushort)kind,
				Data = data,
				IssueTime = nextTick,
				Seq = _betweenSeq++
			};
			try
			{
				_w?.Commands(nextTick, b, new List<NetCommand> { netCommand });
				Log.Info($"Between-ticks event {kind} before tick {nextTick}, phase {b}");
				ExecuteBetween(netCommand);
			}
			catch (Exception e)
			{
				SimulationFailed(nextTick, e);
			}
		}
	}

	/// <summary>Runs a between-ticks event inside the simulation scope with its own random seed, then (BetweenFlush) the deferred work it made.</summary>
	private void ExecuteBetween(NetCommand c)
	{
		Driver.WaitForSimulation();
		Engine.WaitForGameLogic.Invoke(DXGame.Current, null);
		long num = Lock?.NextTick ?? (SimContext.Tick + 1);
		SimContext.Tick = num;
		SimContext.IdTraceUntil = Math.Max(SimContext.IdTraceUntil, num);
		Log.Info($"Between-ticks event {(CmdKind)c.Kind}: NextId {SimContext.NextId} before");
		using (SimContext.Enter())
		{
			SimContext.Reseed(199688192uL + (ulong)c.Seq, 0uL);
			Replay.Execute(c, Me);
		}
		if (Cfg.BetweenFlush)
		{
			Deferred.RunDue(num);
		}
		Log.Info(string.Format("Between-ticks event {0}: NextId {1} after (deferred {2}, {3} pending)", (CmdKind)c.Kind, SimContext.NextId, Cfg.BetweenFlush ? "run" : "left", Deferred.Count));
	}

	/// <summary>Called by the driver between ticks: records / follows the camera, and in a replay runs the recorded events for this point.</summary>
	public void BetweenTicks(long n, int phase)
	{
		if (phase == 2)
		{
			CameraTick(n);
		}
		if (!Replaying || _refCmds == null || (_betweenDone == n && _betweenPhaseDone >= phase))
		{
			return;
		}
		_betweenDone = n;
		_betweenPhaseDone = phase;
		if (!_refCmds.TryGetValue(n, out var value))
		{
			return;
		}
		foreach (NetCommand item in value[phase])
		{
			Log.Info($"Replaying between-ticks event {(CmdKind)item.Kind} before tick {n}, phase {phase}");
			ExecuteBetween(item);
		}
	}

	/// <summary>Recording: writes the camera position of each tick. Replay with camera follow: moves the camera as recorded.</summary>
	private void CameraTick(long n)
	{
		if (_camTickDone == n)
		{
			return;
		}
		_camTickDone = n;
		DXScene current = DXScene.Current;
		if (current == null)
		{
			return;
		}
		if (Recording)
		{
			RectangleF cameraArea = current.CameraArea;
			_w?.Camera(n, cameraArea.X, cameraArea.Y, cameraArea.Width, cameraArea.Height);
		}
		else
		{
			if (!Replaying || !CameraFollow || _refCamera == null)
			{
				return;
			}
			if (_refCamera.TryGetValue(n, out var value))
			{
				RectangleF cameraArea2 = current.CameraArea;
				if (Math.Abs(cameraArea2.X - value[0]) > 0.01f || Math.Abs(cameraArea2.Y - value[1]) > 0.01f || Math.Abs(cameraArea2.Width - value[2]) > 0.01f)
				{
					_camOverridden++;
				}
			}
			if (_refCamera.TryGetValue(n + 1, out var value2))
			{
				current.CameraArea = new RectangleF(value2[0], value2[1], value2[2], value2[3]);
				_camFollowed++;
			}
		}
	}

	/// <summary>Whether a world point was on the recorded screen at a tick (to tell if a divergence could come from the view).</summary>
	private string OnScreenInRecording(float wx, float wy, long tick)
	{
		if (_refCamera == null || _refCamera.Count == 0)
		{
			return "camera not recorded";
		}
		if (!_refCamera.TryGetValue(tick, out var value))
		{
			return "no camera for that tick";
		}
		float nCellsDiv2F = DXWorldGrid.NCellsDiv2F;
		// World to scene coordinates (the isometric projection).
		float num = (wx - wy) * 0.70710677f + nCellsDiv2F;
		float num2 = (wx + wy) * 0.5f;
		float num3 = Math.Max(0f, Math.Max(value[0] - num, num - (value[0] + value[2])));
		float num4 = Math.Max(0f, Math.Max(value[1] - num2, num2 - (value[1] + value[3])));
		if (num3 != 0f || num4 != 0f)
		{
			return $"off screen in the recording ({Math.Sqrt(num3 * num3 + num4 * num4):0.0} scene units outside)";
		}
		return "ON SCREEN in the recording";
	}

	/// <summary>Part of the lockstep's callbacks; no per-tick state is kept, so always false.</summary>
	public bool HasTickState(long tick)
	{
		return false;
	}

	/// <summary>Handlers for the reserved command kinds SyncState, Correct and DebugDump: ignored (see <see cref="CmdKind"/>).</summary>
	public void OnSyncStateCommand()
	{
	}

	public void OnCorrection(byte[] data)
	{
	}

	public void OnDebugDump()
	{
	}

	/// <summary>The checksum split into 64 buckets by entity id (FNV-1a), so a difference can be narrowed to some ids.</summary>
	private static ulong[] Buckets(Checksum.Snapshot s)
	{
		ulong[] array = new ulong[64];
		for (int i = 0; i < array.Length; i++)
		{
			array[i] = 1469598103934665603uL;
		}
		bool life = Checksum.HashLife;
		Checksum.Row[] buf = s.Buf;
		for (int j = 0; j < s.Count; j++)
		{
			Checksum.Row row = buf[j];
			int num = (int)(row.Id % 64);
			ulong num2 = array[num];
			num2 = (num2 ^ row.Id) * 1099511628211L;
			num2 = (num2 ^ (uint)row.Type) * 1099511628211L;
			num2 = (num2 ^ row.X) * 1099511628211L;
			num2 = (num2 ^ row.Y) * 1099511628211L;
			if (life)
			{
				num2 = (num2 ^ (uint)row.Life) * 1099511628211L;
			}
			array[num] = num2;
		}
		return array;
	}

	/// <summary>
	/// After every checksummed tick (every <see cref="Config.ChecksumInterval"/> ticks: 10 in co-op, 1 when recording
	/// or replaying): records the checksum (with buckets, colony numbers and every 30th tick's snapshot), compares it
	/// with the other player(s) in co-op, and in a replay with the recording: the first difference is reported with
	/// the differing buckets, colony numbers and entity positions, and the replay stops two snapshots later. The
	/// interval must divide 30 and 300 (10 does), which is where the snapshots and the types file are written.
	/// </summary>
	public void OnChecksum(long tick, ulong hash)
	{
		if (_w == null || State != SessionState.Running)
		{
			return;
		}
		Checksum.Snapshot snap = Checksum.Get(tick);
		ulong[] buckets = ((snap != null) ? Buckets(snap) : new ulong[64]);
		_w.Hash(tick, hash, buckets);
		if (snap != null)
		{
			_w.Globals(tick, snap.Globals);
		}
		bool flag = tick % 30 == 0;
		if (flag && snap != null)
		{
			_w.Snap(tick, Checksum.Serialize(snap));
		}
		if (tick % 300 == 0L)
		{
			WriteTypes();
		}
		if (Coop)
		{
			CoopChecksum(tick, hash);
			DesyncAfterTick(tick);
		}
		if (!Replaying)
		{
			return;
		}
		if (!_refHashes.TryGetValue(tick, out var refRow))
		{
			_replayFailure ??= $"missing recording checksum at tick {tick}";
			return;
		}
		_compared++;
		if (_firstPrivDiff < 0 && snap != null && _refGlobals != null && _refGlobals.TryGetValue(tick, out var rgp) && rgp.Length == snap.Globals.Length)
		{
			string[] names = Checksum.GlobalNames;
			List<int> list = (from i in Enumerable.Range(Checksum.HashedGlobals, Math.Max(0, rgp.Length - Checksum.HashedGlobals))
				where rgp[i] != snap.Globals[i]
				select i).ToList();
			if (list.Count > 0)
			{
				_firstPrivDiff = tick;
				string text = $"Level-state private fields first differ at tick {tick}: " + string.Join(", ", from i in list.Take(8)
					select string.Format("{0} recording {1} replay {2}", (names != null && i < names.Length) ? names[i] : ("#" + i), rgp[i], snap.Globals[i]));
				Log.Warn(text);
				_report.AppendLine(text);
			}
		}
		if (refRow.Hash != hash && _firstDiff < 0)
		{
			_firstDiff = tick;
			List<int> list2 = (from i in Enumerable.Range(0, 64)
				where refRow.Buckets[i] != buckets[i]
				select i).ToList();
			string text2 = string.Format("DIVERGED at tick {0} (the first checksummed tick that differs; {1} checks agreed before it, so the states diverged somewhere in the {2} ticks up to it). Differing id buckets: {3}", tick, _compared - 1, Cfg.ChecksumInterval, (list2.Count == 0) ? "none (globals: next id or resources)" : string.Join(",", list2));
			Log.Warn(text2);
			_report.AppendLine(text2);
			if (snap != null)
			{
				if (_refGlobals != null && _refGlobals.TryGetValue(tick, out var value))
				{
					_report.AppendLine("  at that tick: " + RunWriter.DiffGlobals(value, snap.Globals, Checksum.GlobalNames, "recording", "replay"));
				}
				else
				{
					_report.AppendLine("  here at that tick: globals " + string.Join(",", snap.Globals));
				}
			}
			if (!Cfg.NoStop)
			{
				_stopAt = (tick / 30 + 2) * 30;
			}
			ShowNotice($"Replay DIVERGED at tick {tick}", 8000);
		}
		if (!(_firstDiff >= 0 && flag) || snap == null || _snapReports >= 2 || !_refSnaps.TryGetValue(tick, out var value2))
		{
			return;
		}
		_snapReports++;
		RunFiles.Snap snap2 = RunFiles.ParseSnap(RunFiles.Inflate(value2));
		RunFiles.Snap snap3 = RunFiles.ParseSnap(Checksum.Serialize(snap));
		Dictionary<int, string> dictionary = Checksum.TypeNames();
		foreach (KeyValuePair<int, string> item in RunFiles.ReadTypes(_recDir))
		{
			if (!dictionary.ContainsKey(item.Key))
			{
				dictionary[item.Key] = item.Value;
			}
		}
		string text3 = RunFiles.DiffSnaps(snap2, snap3, dictionary, "recording", "replay", 40, Checksum.GlobalNames);
		Log.Warn(text3);
		_report.Append(text3);
		if (_snapReports != 1)
		{
			return;
		}
		Dictionary<ulong, RunFiles.SnapRow> dictionary2 = snap3.Rows.ToDictionary((RunFiles.SnapRow r) => r.Id);
		int num = 0;
		RunFiles.SnapRow[] rows = snap2.Rows;
		for (int j = 0; j < rows.Length; j++)
		{
			RunFiles.SnapRow snapRow = rows[j];
			if (!dictionary2.TryGetValue(snapRow.Id, out var value3) || value3.X != snapRow.X || value3.Y != snapRow.Y)
			{
				float num2 = BitConverter.ToSingle(BitConverter.GetBytes(snapRow.X), 0);
				float num3 = BitConverter.ToSingle(BitConverter.GetBytes(snapRow.Y), 0);
				string text4 = $"  {snapRow.Id:X16} at ({num2:0.#}, {num3:0.#}) at tick {_firstDiff}: {OnScreenInRecording(num2, num3, _firstDiff)}";
				Log.Warn(text4);
				_report.AppendLine(text4);
				if (++num >= 10)
				{
					break;
				}
			}
		}
	}

	/// <summary>Verbose mode: records the tick's trace hash and, in a replay, compares it with the recording's.</summary>
	public void OnTraceHash(long tick, ulong hash)
	{
		if (_w == null || State != SessionState.Running)
		{
			return;
		}
		_w.Trace(tick, hash);
		if (!Replaying || !_traceCmp || _firstTraceDiff >= 0 || !_refTraces.TryGetValue(tick, out var value) || value == hash)
		{
			return;
		}
		_firstTraceDiff = tick;
		string text = $"Trace hash (positions, angles, animation, random draws) first differs at tick {tick}";
		Log.Warn(text);
		_report.AppendLine(text);
		TABMP.Sim.Trace.TickTrace t = TABMP.Sim.Trace.Get(tick);
		if (t != null)
		{
			string value2;
			IEnumerable<string> values = from k in t.DrawCounts.OrderByDescending((KeyValuePair<ulong, int> k) => k.Value).Take(5)
				select (t.Names.TryGetValue(k.Key, out value2) ? value2 : "ctx") + "#" + k.Key.ToString("X") + "=" + k.Value;
			_report.AppendLine("  (this run's random draws at that tick, busiest contexts: " + string.Join(", ", values) + ")");
		}
	}

	/// <summary>Writes types.txt: the checksum's type ids and names (to read snapshots).</summary>
	private void WriteTypes()
	{
		if (_runDir == null)
		{
			return;
		}
		try
		{
			File.WriteAllLines(Path.Combine(_runDir, "types.txt"), from k in Checksum.TypeNames()
				select k.Key.ToString("X8") + "\t" + k.Value);
		}
		catch
		{
		}
	}

	/// <summary>Replay with camera jitter: centres the camera on a random entity (to test that the view doesn't affect the simulation).</summary>
	private void MoveCamera()
	{
		try
		{
			DXScene current = DXScene.Current;
			List<DXEntity> list = Engine.Entities(DXGame.Current);
			if (current == null || list.Count == 0)
			{
				return;
			}
			List<DXEntity> list2 = new List<DXEntity>();
			foreach (DXEntity item in list)
			{
				if (item != null && !item.Disposed && Hud.ZXEntityType.IsInstanceOfType(item))
				{
					list2.Add(item);
				}
			}
			if (list2.Count == 0)
			{
				Log.Warn("Camera jitter: no game entities");
				return;
			}
			list2.Sort((DXEntity a, DXEntity b) => a.ID.CompareTo(b.ID));
			DXEntity dXEntity = list2[_camRng.Next(list2.Count)];
			RectangleF cameraArea = current.CameraArea;
			string text = ((!_camSet.HasValue) ? "first move" : ((Math.Abs(cameraArea.X - _camSet.Value.X) < 1f && Math.Abs(cameraArea.Y - _camSet.Value.Y) < 1f) ? "held" : $"MOVED BACK to {cameraArea.Location}"));
			RectangleF cameraArea2 = new RectangleF(dXEntity.Position.X - cameraArea.Width / 2f, dXEntity.Position.Y - cameraArea.Height / 2f, cameraArea.Width, cameraArea.Height);
			current.CameraArea = cameraArea2;
			_camSet = current.CameraArea;
			if (_camMoves++ < 40)
			{
				Log.Info($"Camera jitter: last position {text}; now centred on {dXEntity.GetType().Name} at {dXEntity.Position} (tick {Lock?.NextTick})");
			}
		}
		catch (Exception ex)
		{
			Log.Warn("Camera move: " + ex.Message);
		}
	}

	/// <summary>Main thread only. Never advance, save or resync from the middle of a failed tick.</summary>
	internal void SimulationFailed(long tick, Exception error)
	{
		if (SimulationError != null) return;
		RecordSimulationError(tick, error);
		if (DXGame.Current != null) SetLocalPaused(true);
		if (Replaying) FinishReplay(SimulationError);
		else End(SimulationError);
	}

	private void RecordSimulationError(long tick, Exception error)
	{
		SimulationError = SimulationStopped + tick + ". Return to the launcher and load the last good save.";
		Log.Error(SimulationError, error);
		Status = SimulationError;
	}

	/// <summary>The replay is over: with --quit-at-end only a complete verified replay exits successfully.</summary>
	private void FinishReplay(string why)
	{
		if (State != SessionState.Running)
		{
			return;
		}
		double num = (Now - _startedAt) / 1000.0;
		long nextTick = Driver.TicksRun;
		if (_closing) _replayFailure ??= why;
		if (_compared == 0) _replayFailure ??= "no checksums compared";
		if (nextTick <= Math.Min(_lastTick, _stopAt)) _replayFailure ??= "replay ended early";
		_report.AppendLine($"  ran {nextTick} ticks in {num:0.0} s ({(double)nextTick / Math.Max(0.001, num):0} ticks/s), {why}");
		if (CameraFollow)
		{
			_report.AppendLine($"  camera set from the recording on {_camFollowed} ticks; found moved by the game on {_camOverridden}");
		}
		_report.AppendLine($"  effect entities given local ids instead of sim ids: {SimContext.EffectIdsRebanded} ({SimContext.EffectIdsNotRolledBack} of them couldn't give their sim id back)");
		_report.AppendLine(string.Format("  colony stats: {0}, driver recomputes {1}, key-press recomputes suppressed {2}", Cfg.TickStats ? "per tick" : "per frame (original)", LevelStats.Recomputes, LevelStats.Suppressed));
		_report.AppendLine($"  building supply recomputes from outside the simulation (tooltips) skipped: {Patches.SupplyRecomputesSkipped}");
		_report.AppendLine($"  build-mode reads inside the simulation answered 'not in build mode': {Patches.BuildModeReadsInSim}");
		if (DrawTrace.On)
		{
			_report.AppendLine($"  draw trace: {DrawTrace.Ticks} ticks, {DrawTrace.Entries} context entries ({((DrawTrace.Ticks > 0) ? (DrawTrace.Entries / DrawTrace.Ticks) : 0)} per tick)");
		}
		_report.AppendLine($"  resource-cell checks that ignored this machine's local scenery: {Patches.LocalSceneryIgnored}");
		_report.AppendLine($"  simulation path cache: {Paths.CacheHits} hits, {Paths.CacheResets} resets, {Paths.CacheResetsIgnored} resets from outside the simulation ignored; {Paths.OutsideRequests} path requests made outside the simulation");
		_report.Append(EngineHooks.Active ? OutsideTouch.Summary() : "  touches from outside the simulation: not watched (Harmony engine patches)\n");
		if (Cfg.LiveInput)
		{
			_report.AppendLine("  " + LiveInput.Summary);
		}
		if (!string.IsNullOrEmpty(Cfg.Reference))
		{
			_report.AppendLine("  compared against the reference run " + Path.GetFileName(Cfg.Reference) + " (not the recording)");
		}
		_report.AppendLine($"  enhancer lists built fresh for the HUD (cache left to the simulation): {Enhancers.FreshLists}");
		_report.AppendLine($"  sprite animation progress (walk cycle, jumps) computed in the tick: {SpriteAnim.Reads} reads ({SpriteAnim.Sites} call sites: {SpriteAnim.SiteNames})");
		_report.AppendLine($"  placement checks in the tick that saw the HUD's build command: {Patches.PlacementHudReads} (in a Build placement: {Patches.PlacementHudReadsInBuild})");
		_report.AppendLine($"  energy checks from the paused frame loop skipped: {Patches.PausedEnergyChecksSkipped}");
		_report.AppendLine($"  path finders reset for the session: {Paths.FindersReset} (the rebuilt engine also clears them when their markers wrap)");
		_report.AppendLine(string.Format("  on-screen effect blocks run in visual scope: {0} ({1})", Patches.GatesOpened, string.Join(", ", Patches.GateMethods)));
		_report.AppendLine("  instant order feedback (marker and voice at the click): " + (Cfg.InstantFeedback ? $"{Feedback.Count} orders" : "off"));
		_report.AppendLine("  players' units drawn between ticks (client simulation): " + ClientSim.Summary);
		_report.AppendLine("  move prediction (this player's move orders drawn at the click): " + ClientSim.PredictSummary);
		if (OrderFree.On || !string.IsNullOrEmpty(Cfg.UpdateOrder))
		{
			_report.AppendLine("  update order: " + (string.IsNullOrEmpty(Cfg.UpdateOrder) ? "by id" : Cfg.UpdateOrder) + ((Driver.TilesUsed > 0) ? $" ({Driver.TileCells}-cell tiles: {Driver.TilesUsed} with units on the last tick, most in one tile {Driver.TileMax}; {TilePhase.Threads} worker thread(s), {TilePhase.ParallelColours} of {TilePhase.ColoursRun} colours run on more than one; {TilePhase.OpsCaptured} writes done in tile order after their colour)" : "") + "; order-free " + (OrderFree.On ? $"on: {OrderFree.Recorded} hits/heals from other entities during the update phase, {OrderFree.Hidden} held back from the target's update of the same tick; {OrderFree.NoiseReads} noise-layer reads from the tick's copy" : "off"));
		}
		_report.AppendLine($"  shots run without the camera's visible cells: {HitEffects.Shots} (hit effects re-spawned for this camera: {HitEffects.Spawned})");
		if (Cfg.Watch)
		{
			_report.AppendLine($"  watch: {Watch.MethodsHit} watched methods called from outside the simulation, {Watch.TotalCalls} calls (watch.txt)");
		}
		End(why);
		string failure = SimulationError ?? _replayFailure;
		bool matched = failure == null && _firstDiff < 0;
		string text = failure != null ? "FAILED: " + failure
			: _firstDiff >= 0 ? $"DIVERGED at tick {_firstDiff} (the replay stops 2 snapshots after a divergence)"
			: $"MATCH: all {_compared} compared ticks (0..{nextTick - 1}) have the recording's state checksum" + ((_firstTraceDiff >= 0) ? $" (but the trace hash differs from tick {_firstTraceDiff})" : "");
		_report.Insert(0, "RESULT: " + text + "\r\n\r\n");
		try
		{
			File.WriteAllText(Path.Combine(_runDir, "report.txt"), _report.ToString());
		}
		catch (Exception e)
		{
			matched = false;
			text = "FAILED: couldn't write the replay report";
			Log.Error("Writing the report failed", e);
		}
		Log.Info("Replay finished: " + text);
		Log.Info("Report: " + Path.Combine(_runDir, "report.txt") + "\r\n" + _report);
		ShowNotice("Replay finished: " + text, 30000);
		if (!Cfg.QuitAtEnd)
		{
			return;
		}
		if (Cfg.ResultDialog)
		{
			try
			{
				MessageBox.Show(text + "\n\nReport: " + Path.Combine(_runDir, "report.txt") + "\n\nThe game closes when you press OK.", "TABMP replay", MessageBoxButtons.OK, matched ? MessageBoxIcon.Asterisk : MessageBoxIcon.Exclamation);
			}
			catch
			{
			}
		}
		Log.Info("Quitting (replay done)");
		Diag.Shutdown("replay done");
		Environment.Exit(matched ? 0 : 2);
	}

	/// <summary>
	/// Ends the running game: co-op summary, statistics and diagnostics files, the recording's header lines, closes the
	/// writers and stops the lockstep. The session goes back to idle (a replay to finished).
	/// </summary>
	private void End(string why)
	{
		_framePulse?.Dispose();
		_framePulse = null;
		Exception fault = Driver.StopSimulation(_closing);
		if (fault != null && SimulationError == null)
		{
			RecordSimulationError(Driver.TicksRun, fault);
			why = SimulationError;
		}
		if (Cfg.Bot) Bot.StopClock();
		string steamPhysics = SteamPhysicsPath.StateLine();
		if (steamPhysics != null)
		{
			Log.Info(steamPhysics + " (game end)");
		}
		Ghosts.Reset();
		Cursors.Reset();
		CoopHud.Reset();
		SyncHintView.Reset();
		_hintResync = why.StartsWith("resync");
		TeamHud.End(why);
		Supplies.Reset();
		NetLog.Note("session ended: " + why);
		// 0.24.2: after the game over the players leave as they please: no dump
		if (Coop && State != SessionState.Idle && !EndGame.Active && ErrorEnd(why))
		{
			NetLog.Dump(why.Contains("lost") ? "connection-lost" : "session-error", "The session ended: " + why);
		}
		if (Coop)
		{
			CoopEnd(why);
		}
		if (State == SessionState.Running)
		{
			long num = Driver.TicksRun - 1;
			Log.Info($"Session ended ({why}) after tick {num}; effect ids moved out of the sim band: {SimContext.EffectIdsRebanded} ({SimContext.EffectIdsNotRolledBack} without rollback); building supply recomputes from tooltips skipped: {Patches.SupplyRecomputesSkipped}; build-mode reads in the sim neutralised: {Patches.BuildModeReadsInSim}; resource-cell checks that ignored local scenery: {Patches.LocalSceneryIgnored}; sim path cache {Paths.CacheHits} hits, {Paths.CacheResets} resets, {Paths.CacheResetsIgnored} outside resets ignored, {Paths.OutsideRequests} outside path requests");
			LevelStats.End();
			if (EngineHooks.Active)
			{
				string text = OutsideTouch.Summary();
				Log.Info("Outside the simulation during the session (0.3.6 diagnostics):\r\n" + text);
				if (_runDir != null)
				{
					try
					{
						File.WriteAllText(Path.Combine(_runDir, "touches.txt"), text);
					}
					catch
					{
					}
				}
			}
			if (_runDir != null)
			{
				try
				{
					File.AppendAllText(Path.Combine(_runDir, "header.txt"), "globals=" + string.Join(",", Checksum.GlobalNames) + "\r\n");
				}
				catch
				{
				}
			}
			if (Recording && _runDir != null)
			{
				try
				{
					File.AppendAllText(Path.Combine(_runDir, "header.txt"), $"lasttick={num}\r\nended={why}\r\n");
					ShowNotice($"Recording saved: {Path.GetFileName(_runDir)} ({num + 1} ticks)", 10000);
				}
				catch
				{
				}
			}
		}
		WriteTypes();
		// During a process exit the game's logic loop may never run again; waiting for it here deadlocks the exit.
		if (!_closing && DXGame.Current != null)
		{
			try
			{
				Engine.WaitForGameLogic.Invoke(DXGame.Current, null);
			}
			catch
			{
			}
		}
		if (Cfg.Watch)
		{
			Watch.Write(_runDir);
			Log.Info($"Paused-frame energy checks skipped: {Patches.PausedEnergyChecksSkipped}");
			Log.Info($"Watch: {Watch.MethodsHit} watched methods called from outside the simulation, {Watch.TotalCalls} calls (watch.txt)");
			foreach (string item in Watch.Top(15))
			{
				Log.Info("  watch: " + item);
			}
		}
		if (Profiler.On)
		{
			Profiler.Write(_runDir);
			Profiler.On = false;
		}
		TraceDump.Close();
		DrawTrace.Close();
		try
		{
			_w?.Dispose();
		}
		catch
		{
		}
		_w = null;
		Lock = null;
		SimContext.Active = false;
		// 0.20.0: the run's text files and the game's own log go into the game's log folder (and to the other players)
		GameLogs.OnSessionEnd(IsClient ? _recDir : _runDir);
		// mc15: between sessions every PC sees player 0's colony state (the states are kept for the resync's carry-over)
		Colonies.On = false;
		State = (Replaying ? SessionState.Finished : SessionState.Idle);
		Volatile.Write(ref NetLog.Tick, -1L);
		// The co-op game is over (not for a resync, not because the game is closing): back to the launcher from the main menu.
		if (Coop && Cfg.LauncherAfterGame && !_closing && !why.StartsWith("resync"))
		{
			_launcherDue = true;
			_launcherSettle = 0;
		}
	}

	/// <summary>This player paused or unpaused: sent to the other player(s); a pending automatic resume is cancelled.</summary>
	public void OnLocalPauseChanged(bool paused)
	{
		if (_autoResumeAt > 0.0) { _autoResumeAt = 0.0; Log.Info("Co-op: the automatic resume is off (a player paused or unpaused)"); }
		if (Coop)
		{
			ResetNetworkTiming();
			if (HostMode) RequestPause(paused);
		}
	}

	/// <summary>Pauses or unpauses this game without sending it to the others (<see cref="ApplyingRemotePause"/>).</summary>
	public void SetLocalPaused(bool paused)
	{
		ApplyingRemotePause = true;
		try
		{
			if (DXGame.Current.Paused != paused)
			{
				if (Coop && Lock != null) ResetNetworkTiming();
				DXGame.Current.Paused = paused;
			}
		}
		finally
		{
			ApplyingRemotePause = false;
		}
	}

	/// <summary>
	/// Closes the listening socket now (the current connection stays for the final flush and the goodbye). Called at
	/// the start of the shutdown so the port is free even if the rest of the process exit blocks.
	/// </summary>
	public void ReleaseListener()
	{
		try
		{
			_peer?.StopListening();
		}
		catch
		{
		}
		try
		{
			_pl?.StopListening();
		}
		catch
		{
		}
	}

	/// <summary>The game is closing: finishes a running replay (writing its report) or ends the game.</summary>
	public void Shutdown(string reason)
	{
		if (_shutdownDone)
		{
			return;
		}
		_shutdownDone = true;
		// 0.24.6: release the port before anything that can block; a session that already ended (the usual
		// "back to the main menu" path) must not run End a second time (that hung the process on exit).
		ReleaseListener();
		// 0.20.0: the last of this PC's game logs go to the other players before the goodbye
		_closing = true;
		if (Coop && !Replaying)
		{
			try
			{
				GameLogs.FinalFlush(HostMode, GameLogSend);
			}
			catch
			{
			}
		}
		if (State == SessionState.Running && Replaying)
		{
			FinishReplayNoExit(reason);
		}
		else if (State != SessionState.Idle && State != SessionState.Finished)
		{
			End(reason);
		}
		// Flush enqueues only; the writers get a bounded chance to deliver the last logs and goodbye.
		Peer.FlushAll();
		_peer?.Dispose();
		foreach (PartyPeer player in _pp) player.P.Dispose();
	}

	/// <summary>Finishes the replay without exiting (the game is already closing).</summary>
	private void FinishReplayNoExit(string why)
	{
		bool quitAtEnd = Cfg.QuitAtEnd;
		Cfg.QuitAtEnd = false;
		try
		{
			FinishReplay("interrupted: " + why);
		}
		finally
		{
			Cfg.QuitAtEnd = quitAtEnd;
		}
	}
}
