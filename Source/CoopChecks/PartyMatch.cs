#if COLONY_CHECK
using System;
using System.Collections.Concurrent;
using System.IO;
using System.IO.Pipes;
using System.Threading;
using System.Threading.Tasks;
using DXVision;
using Steamworks;

// Only the carrier and Steam membership source change. Exercise the real staging
// protocol, including host authentication/relay, with one duplex pipe per guest.
internal static partial class ZXParty
{
    internal static readonly int CheckCount = int.Parse(Environment.GetEnvironmentVariable("TAB_CHECK_PLAYERS") ?? "2");
    private static readonly byte checkSeat = byte.Parse(Environment.GetEnvironmentVariable("TAB_CHECK_SEAT") ?? "0");
    private static readonly BinaryWriter[] links = new BinaryWriter[CoopSetup.MaxPlayers];
    private static readonly CoopCheckpoint[] results = new CoopCheckpoint[CoopSetup.MaxPlayers];
    private static readonly BlockingCollection<(byte Seat, byte[] Data)> packets = new BlockingCollection<(byte, byte[])>();
    private static CountdownEvent completed;
    private static volatile string pipeError;
    private static bool access = true, requestedColor;
    private static long startAt;
    private static CSteamID CheckId(int seat) => new CSteamID(0x0110000100000001UL + (uint)seat);

    private static bool SetCheckAccess(bool enabled)
    {
        if (access == enabled) throw new InvalidDataException("Unexpected lobby lock transition");
        access = enabled;
        return true;
    }

    internal static void ConnectCheck(string pipe, CoopSetup draft)
    {
        if (CheckCount < 1 || CheckCount > CoopSetup.MaxPlayers || checkSeat >= CheckCount)
            throw new InvalidDataException("Invalid test roster");
        IsHost = checkSeat == 0;
        checkPipe = pipe;
        completed = new CountdownEvent(IsHost ? CheckCount - 1 : 1);
        if (IsHost)
        {
            for (byte i = 1; i < CheckCount; ++i)
            {
                var server = new NamedPipeServerStream(pipe + i, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                if (!server.WaitForConnectionAsync().Wait(60000)) throw new IOException("Missing seat " + i);
                Listen(i, server);
            }
            Setup = draft;
        }
        else
        {
            var client = new NamedPipeClientStream(".", pipe + checkSeat + (Returning ? "-return" : ""), PipeDirection.InOut, PipeOptions.Asynchronous);
            client.Connect(60000);
            Listen(0, client);
        }
        BeginParty(CheckId(checkSeat), CheckId(0));
        if (IsHost)
        {
            Members[0] = CheckId(0);
            for (int i = 1; i < CheckCount; ++i)
            {
                Members[i] = CheckId(i);
                SyncRoster(i + 1, Clock.ElapsedMilliseconds);
                if (PlayerCount != i + 1 || CanInvite != (i + 1 < CoopSetup.MaxPlayers) || State != Phase.Connected)
                    throw new InvalidDataException("Incorrect invite or readiness state after join");
            }
        }
    }

    private static void Listen(byte peer, PipeStream stream)
    {
        links[peer] = new BinaryWriter(stream);
        Task.Run(() =>
        {
            var reader = new BinaryReader(stream);
            try
            {
                while (true)
                {
                    int size = reader.ReadInt32();
                    if (size == -2 && IsHost)
                    {
                        System.Threading.Interlocked.Increment(ref aligned);
                        continue;
                    }
                    if (size == -1 && IsHost)
                    {
                        checkedOut = peer;
                        stream.Dispose();
                        return;
                    }
                    if (size == 0)
                    {
                        if (reader.ReadBoolean()) results[peer] = CoopCheckpoint.Read(reader);
                        completed.Signal();
                        return;
                    }
                    if (size < HeaderSize || size > MaxPacket) throw new InvalidDataException("Invalid test packet size");
                    byte[] packet = reader.ReadBytes(size);
                    if (packet.Length != size) throw new EndOfStreamException();
                    packets.Add((peer, packet));
                }
            }
            catch (Exception ex) when (ex is IOException || ex is InvalidDataException)
            {
                pipeError = "Seat " + peer + ": " + ex.Message;
            }
        });
    }

    private static bool SendCheck(byte seat, byte[] data, int size)
    {
        if (seat != 0 && (seat == checkedOut || seat == gone && returnLink != null)) return true;
        var writer = links[seat];
        writer.Write(size);
        writer.Write(data, 0, size);
        // A native send may leave directed rounding enabled on one machine.
        if (seat == 0 && ZXCoop.Active) ZXCoop.CheckRounding();
        return true;
    }

    internal static void PumpCheck(CoopLockstep session = null)
    {
        if (pipeError != null) throw new IOException(pipeError);
        ServiceCheck();
        SendSaveChunk();
        // In batched mode wait on the pipe instead of forcing all clients to
        // draw another frame each time one is a fraction of a tick behind.
        while ((!Playing || ZXCoop.Active && !ZXCoop.Rebuilding) &&
            packets.TryTake(out var packet, session?.WaitingOnFrame == true ? 10 : 0))
        {
            int link = Link(CheckId(packet.Seat));
            if (link < 0) throw new InvalidDataException("Packet from outside the party");
            Receive((byte)link, packet.Data, packet.Data.Length);
            if (State == Phase.Idle) throw new InvalidDataException(TakeError() ?? "Party closed");
        }
    }

    internal static void StageCheck(CoopSetup actual, ZXPartyMenu menu)
    {
        PumpCheck();
        if (State == Phase.Idle) throw new InvalidDataException(TakeError() ?? "Party closed");
        if (menu?.CheckMapError != null) throw new InvalidDataException(menu.CheckMapError);
        if (Returning || PlayerCount != CheckCount) return;
        if (LocalSeat != checkSeat) throw new InvalidDataException("Incorrect local seat");
        if (CanStart && menu?.StagePreviewReady == true)
        {
            if (Setup.Revision == 1)
            {
                Configure(actual);
                if (_ready != 0 || State != (CheckCount == 1 ? Phase.Hosting : Phase.Connected))
                    throw new InvalidDataException("Stale readiness after map edit");
                startAt = Clock.ElapsedMilliseconds + int.Parse(Environment.GetEnvironmentVariable("TAB_CHECK_SHOW_MS") ?? "0");
            }
            else if (Clock.ElapsedMilliseconds >= startAt) Ready();
        }
        else if (!IsHost && State == Phase.Connected && !PickingColor)
        {
            if (!requestedColor) { requestedColor = true; CycleColor(1); }
            else if (menu?.StagePreviewReady == true) Ready();
        }
        if (!Playing) return;
        if (_ready != GuestMask || IsHost && (access || _acks != GuestMask) ||
            Setup.Revision != actual.Revision || !Setup.SameMap(actual))
            throw new InvalidDataException("Unconfirmed game start");
        for (byte i = 0; i < CheckCount; i++)
            if (Players[i] != CheckId(i) || Taken(i, ColorIndex(i))) throw new InvalidDataException("Incorrect seat or duplicate color");
    }

    internal static string CompleteCheck(CoopCheckpoint final)
    {
        void Finish(byte peer)
        {
            links[peer].Write(0);
            links[peer].Write(final != null);
            final?.Write(links[peer]);
        }
        // Guests report first. No process can exit before the host has checked
        // every final checkpoint, even when a peer lags by a few turns.
        if (!IsHost) Finish(0);
        if (!completed.Wait(15000)) return pipeError ?? "A seat did not finish";
        for (byte i = 0; i < CheckCount; i++)
            if (links[i] != null && final != null && (results[i] == null || !final.Matches(results[i])))
                return "Final checkpoint mismatch with seat " + i;
        if (IsHost) for (byte i = 1; i < CheckCount; i++) Finish(i);
        return null;
    }
}
#endif
