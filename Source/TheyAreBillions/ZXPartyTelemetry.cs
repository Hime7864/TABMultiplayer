using System;
using Steamworks;

internal static partial class ZXParty
{
	private const int SignalChannel = Channel + 1, SignalLimit = 64;
	private static readonly byte[] signalOut = new byte[HeaderSize + SignalLimit];
	private static readonly byte[] signalIn = new byte[HeaderSize + SignalLimit];
	private static CoopLatency latency;
	private static long nextProbe;
	private static int hostWait = -1, guestPing = -1;
	internal static int PingMs => IsHost ? latency?.Ping ?? -1 : guestPing;
	internal static int SuggestedLead => latency?.Lead ?? CoopLockstep.OpeningLead;

	internal static string WaitingFor(int missing)
	{
		if (missing < 0 || missing >= PlayerCount) return string.Empty;
		if (!IsHost) missing = hostWait >= 0 && hostWait < PlayerCount && hostWait != LocalLink ? hostWait : 0;
		return "Waiting for " + Names[missing];
	}

	private static void ResetTelemetry()
	{
		latency = null;
		nextProbe = 0;
		hostWait = guestPing = -1;
		ZXCoopSignals.Reset();
	}

	private static void ProbeLinks(long now)
	{
		if (!IsHost || !Playing || PlayerCount == 1 || !ZXCoop.Started || Recovering || ZXCoop.Restoring || now < nextProbe) return;
		nextProbe = now + 1000;
		latency ??= new CoopLatency(PlayerCount);
		latency.Update();
		byte waiting = (byte)(ZXCoop.MissingLink + 1);
		for (byte link = 1; link < PlayerCount; link++)
			SendValue(link, Message.Probe, latency.Probe(link, now), waiting);
	}

	// Keep camera traffic out of the reliable command stream. It is better to
	// miss one camera update than to delay a turn behind old screen positions.
	internal static void SendSignal(byte[] payload, int count)
	{
		if (!Playing || PlayerCount <= 1 || !ZXCoop.Started || Recovering || ZXCoop.Restoring ||
			count <= 0 || count > SignalLimit || count > payload.Length) return;
		WriteHeader(signalOut, Message.Signal, LocalLink);
		Buffer.BlockCopy(payload, 0, signalOut, HeaderSize, count);
		ForwardSignal(signalOut, HeaderSize + count, LocalLink);
	}

	private static void ForwardSignal(byte[] packet, int size, byte source)
	{
		for (byte link = (byte)(IsHost ? 1 : 0); link < (IsHost ? PlayerCount : 1); link++)
		{
			if (IsHost && link == source) continue;
#if COLONY_CHECK
			if (ZXCoop.CheckRequested) { SendCheck(link, packet, size); continue; }
#endif
			SteamNetworking.SendP2PPacket(Players[link], packet, (uint)size, EP2PSend.k_EP2PSendUnreliableNoDelay, SignalChannel);
		}
	}

	private static void ReadSignals()
	{
		for (int i = 0; i < 32 && SteamNetworking.IsP2PPacketAvailable(out _, SignalChannel); i++)
		{
			if (!SteamNetworking.ReadP2PPacket(signalIn, (uint)signalIn.Length, out uint size, out CSteamID sender, SignalChannel)) break;
			int link = Link(sender);
			if (link < 0 || size < HeaderSize || size > signalIn.Length || (Message)signalIn[8] != Message.Signal ||
				BitConverter.ToUInt64(signalIn, 0) != _lobby.m_SteamID || BitConverter.ToInt32(signalIn, 10) != epoch) continue;
			ReceiveSignal((byte)link, signalIn, (int)size);
		}
	}

	private static void ReceiveSignal(byte link, byte[] packet, int size)
	{
		byte source = packet[9];
		if (!Playing || !ZXCoop.Started || Recovering || ZXCoop.Restoring || source >= PlayerCount || source == LocalLink ||
			(IsHost ? source != link : link != 0) || size <= HeaderSize || size > HeaderSize + SignalLimit) return;
		if (ZXCoopSignals.Receive(Seats.Colony(source), packet, HeaderSize, size - HeaderSize) && IsHost && PlayerCount > 2)
			ForwardSignal(packet, size, source);
	}
}
