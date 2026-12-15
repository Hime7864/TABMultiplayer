namespace TABMP.Net;

/// <summary>The network protocol version, checked in the handshake (players must also run the same mod version).</summary>
public static class Proto
{
	// 17: Loaded also confirms the next entity ID and commit horizon before the host starts.
	public const int Version = 17;
}
