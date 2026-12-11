namespace TABMP.Net;

/// <summary>The network protocol version, checked in the handshake (players must also run the same mod version).</summary>
public static class Proto
{
	public const int Version = 12;   // 12: GameOver - a fallen command center ends the game for everyone; 11: teams - the colour in the hello, colours and colonies in Roster and Begin
}
