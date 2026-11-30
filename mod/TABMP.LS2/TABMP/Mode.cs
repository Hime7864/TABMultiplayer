namespace TABMP;

/// <summary>What the mod does in this game process.</summary>
public enum Mode
{
	/// <summary>The plain game: the mod only loads the engine (smoke test).</summary>
	Off,
	/// <summary>Single player, recorded: every command and checksum goes into a run folder (runs\rec-...).</summary>
	Record,
	/// <summary>Plays a recording back and compares every tick's checksum with it (determinism test).</summary>
	Replay,
	/// <summary>Co-op host: makes or loads the game and sends it to the other player(s).</summary>
	Host,
	/// <summary>Co-op client: connects to a host and plays the host's game.</summary>
	Join,
	/// <summary>The game's own main menu with a multiplayer entry; the harness is installed when a game is hosted or joined.</summary>
	Menu
}
