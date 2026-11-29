using System.Net.Sockets;

namespace TABMP.Net;

public static class StatusServer
{
	public static volatile string Text = "TABMP-STATUS 1\nstate=starting\n";

	private static TcpListener _l;

	public static void Start(int gamePort)
	{
		Log.Info($"Lobby status answers on the game port {gamePort}");
	}

	public static string Query(string host, int gamePort, int timeoutMs, out string error)
	{
		return Secure.QueryStatus(host, gamePort, timeoutMs, out error);
	}
}
