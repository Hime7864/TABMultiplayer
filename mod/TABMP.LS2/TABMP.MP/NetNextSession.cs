using System;
using System.IO;
using TABMP.Net;

namespace TABMP.MP;

/// <summary>
/// The session-side plumbing for the optional NetNext 3+ path (--netnext). The lockstep itself is
/// <see cref="NetNextLockstep"/>; this keeps the wire sends in the session where the existing Peer/party code lives.
/// </summary>
public sealed partial class Session
{
	/// <summary>Player: sends one commit or watermark to the host.</summary>
	internal void NetNextSendCommit(Action<BinaryWriter> write)
	{
		_peer?.Send(MsgType.NetCommit, write);
	}

	/// <summary>Host: sends the tick's new commits/watermarks to every player in one message.</summary>
	internal void NetNextSendBatch(Action<BinaryWriter> write)
	{
		PartyBroadcast(MsgType.NetBatch, write);
	}
}
