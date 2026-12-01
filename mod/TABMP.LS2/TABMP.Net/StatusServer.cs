using System.Net.Sockets;

namespace TABMP.Net;

/// <summary>
/// The lobby status: the host answers status queries ("TABMP-STATUS" text: state, map, players) on the game port
/// itself (see <see cref="Secure.QueryStatus"/>), so the launcher can show a host's game before joining.
/// </summary>
public static class StatusServer
{
	/// <summary>The status text the host gives out; updated by the session.</summary>
	/// <para>0.14.7: the version is there from the start; before the session's first status update a joining player's
	/// launcher read "version ?" and showed "update first" in red for a few seconds.</para>
	public static volatile string Text = "TABMP-STATUS 1\nversion=" + TABMP.ModInfo.Version + "\nstate=starting\n";

	// Unused: the status used to have its own port.
	private static TcpListener _l;

	public static void Start(int gamePort)
	{
		Log.Info($"Lobby status answers on the game port {gamePort}");
	}

	/// <summary>Asks a host for its status (null and an error text if it doesn't answer).</summary>
	public static string Query(string host, int gamePort, int timeoutMs, out string error)
	{
		return Secure.QueryStatus(host, gamePort, timeoutMs, out error);
	}
}
