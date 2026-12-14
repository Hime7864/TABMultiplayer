namespace TABMP.Net;

/// <summary>The network protocol version, checked in the handshake (players must also run the same mod version).</summary>
public static class Proto
{
	public const int Version = 16;   // 16: the hint sync's commands carry the host's tick, HintAck; 15: the hint sync (HintCmd, Hints; Begin carries the host's sync mode); 13: 3+ players - the host sequences: Up (a player's commands) and Frame (every player's commands per tick) replace InputN, automatic input delay on the host; 12: GameOver - a fallen command center ends the game for everyone; 11: teams - the colour in the hello, colours and colonies in Roster and Begin
}
