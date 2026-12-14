namespace TABMP.Net;

/// <summary>
/// The co-op message types (the first byte of every message). The values are the protocol: never renumber them.
/// Several are kept only so old numbers stay reserved (the session ignores them): SyncChunk, StartState, TickState,
/// DiagNote, DeepDump and the Trace* messages belonged to the 2-process prototype's diagnostics.
/// </summary>
public enum MsgType : byte
{
	/// <summary>Client to host on connect: version, engine, name (after the secure handshake).</summary>
	Hello = 1,
	/// <summary>Host's answer: accepted (player number, settings) or refused.</summary>
	Welcome = 2,
	/// <summary>Round-trip measurement (the sender's clock, echoed in Pong) plus how often the sender waited (auto delay).</summary>
	Ping = 3,
	Pong = 4,
	/// <summary>Start state: begins a transfer (the run folder name, whether it is a resync); then File messages, then SyncEnd.</summary>
	SyncStart = 10,
	SyncChunk = 11,
	SyncEnd = 12,
	/// <summary>Client to host: the start state is loaded and applied.</summary>
	Loaded = 13,
	/// <summary>Host to client: start the lockstep (seed, next id, input delay).</summary>
	Begin = 14,
	StartState = 15,
	TickState = 16,
	DiagNote = 17,
	/// <summary>A player's commands for a tick (2-player mode).</summary>
	Input = 20,
	/// <summary>A player paused or unpaused (at which tick).</summary>
	PauseState = 21,
	/// <summary>A tick's state checksum, compared with this PC's.</summary>
	Checksum = 22,
	/// <summary>Desync report data and the repair's messages (by kind byte, see Session.Repair).</summary>
	DesyncDump = 23,
	/// <summary>Start a resync (host: now; client: asks the host).</summary>
	Resync = 24,
	DeepDump = 25,
	TraceHash = 26,
	TraceDump = 27,
	TraceFieldsReq = 28,
	TraceFields = 29,
	/// <summary>A note shown to the other player.</summary>
	Chat = 30,
	/// <summary>Leaving (with the reason), so the other side doesn't wait for a timeout.</summary>
	Bye = 31,
	/// <summary>A between-ticks event (e.g. the mayor choice) that runs at a fixed point on every PC.</summary>
	Between = 32,
	/// <summary>A map ping (presentation only).</summary>
	MapPing = 35,
	/// <summary>Reserved: before protocol 13, a player's commands for a tick in the 3+ player mode, relayed by the host to every other player.</summary>
	InputN = 37,
	/// <summary>3+ player mode: the players and their numbers.</summary>
	Roster = 38,
	/// <summary>3+ player mode: a player left (the notice; the lockstep learns it from the host's <see cref="Frame"/>).</summary>
	Drop = 39,
	/// <summary>A player's vote in the mayor window.</summary>
	MayorVote = 34,
	/// <summary>One file of the start state (name, bytes).</summary>
	File = 33,
	/// <summary>The rest of the start state after the save was sent early (the client loads the save meanwhile).</summary>
	SyncRest = 40,
	/// <summary>Another player's building placement preview (presentation only).</summary>
	Ghost = 41,
	/// <summary>0.20.0: the game's log folder and the players' logs for it (by kind byte, see TABMP.MP.GameLogs).</summary>
	GameLog = 42,
	/// <summary>Another player's mouse cursor on the map (presentation only, see TABMP.MP.Cursors).</summary>
	Cursor = 43,
	/// <summary>0.24.2: the game is over after a tick (tick, reason, colony; see TABMP.MP.EndGame): host to every player, a player to the host.</summary>
	GameOver = 44,
	/// <summary>3+ player mode, player to host: its new commands and the tick it is running (the host's flow control).</summary>
	Up = 45,
	/// <summary>3+ player mode, host to every player: the final commands of a tick (every player's) and who leaves at it.</summary>
	Frame = 46,
	/// <summary>--netnext: a player's commit or watermark for a future tick, to the host.</summary>
	NetCommit = 47,
	/// <summary>--netnext: the host's batch of new commits/watermarks for every player.</summary>
	NetBatch = 48,
	/// <summary>0.26.0, the hint sync: a player's command (player to host), or a command the host relays to every player.</summary>
	HintCmd = 49,
	/// <summary>0.26.0, the hint sync, host to every player: what changed in the host's game (see TABMP.MP.HintSync).</summary>
	Hints = 50,
	/// <summary>0.26.0, the hint sync, a player to the host: the tick its game is at (twice a second).</summary>
	HintAck = 51
}
