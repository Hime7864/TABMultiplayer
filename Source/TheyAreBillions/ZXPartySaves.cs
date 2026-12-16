using System;
using System.IO;

internal static partial class ZXParty
{
	internal static string SaveDirectory => Path.Combine(ZXGame.GetText542(), "Multiplayer saves");
	internal static CoopSave Resume { get; private set; }
	internal static CoopSeats Seats => Resume?.Seats ?? CoopSeats.Identity;
	internal static byte HostSeat => Seats.Colony(0);
	internal static byte LocalSeat => Seats.Colony(LocalLink);
	internal static bool CanLoad => IsHost && Staging && Setup != null;
	internal static bool ReceivingSave => incomingSave != null;
	private static CoopSetup newGame;
	private static int newColors;
	private static byte[] incomingSave;
	private static int transferOffset;
	private const int Chunk = 32 * 1024, ChunkHeader = HeaderSize + 2 * sizeof(int);

	internal static ulong[] SteamRoster()
	{
		var result = new ulong[PlayerCount];
		for (int i = 0; i < result.Length; i++) result[i] = Players[i].m_SteamID;
		return result;
	}

	internal static void StageSave(string path)
	{
		if (!CanLoad) return;
		CheckMembers(Clock.ElapsedMilliseconds);
		if (!CanLoad) return;
		var save = CoopSave.Open(path, SteamRoster());
		if (Resume == null) { newGame = Setup; newColors = Colors; }
		Resume = save;
		Setup = save.Header.Setup.WithRevision(Setup.Revision + 1);
		Colors = save.Header.Colors;
		PublishStage();
	}

	internal static void NewGame()
	{
		if (!CanLoad || Resume == null) return;
		RestoreDraft();
		PublishStage();
	}

	private static void RestoreDraft()
	{
		Setup = newGame.WithRevision(Setup.Revision + 1);
		Colors = newColors;
		ResetSave();
	}

	private static void ResetSave()
	{
		Resume = null;
		incomingSave = null;
		transferOffset = 0;
		newGame = null;
	}

	// Reliable packets on the same channel cannot overtake a replacement stage.
	// Pace the stream rather than filling Steam's send queue in one menu frame.
	private static void SendSaveChunk()
	{
		if (!IsHost || PlayerCount == 1) return;
		var source = recovery == Recovery.Transferring ? syncWorld : Staging ? Resume : null;
		if (source == null || transferOffset >= source.Data.Length) return;
		int bytes = Math.Min(Chunk, source.Data.Length - transferOffset);
		if (_outgoing.Length < ChunkHeader + bytes) _outgoing = new byte[ChunkHeader + Chunk];
		WriteHeader(_outgoing, Message.SaveChunk, 0);
		for (int i = 0; i < sizeof(int); i++)
		{
			_outgoing[HeaderSize + i] = (byte)((Recovering ? epoch : _lobbyRevision) >> (8 * i));
			_outgoing[HeaderSize + 4 + i] = (byte)(transferOffset >> (8 * i));
		}
		Buffer.BlockCopy(source.Data, transferOffset, _outgoing, ChunkHeader, bytes);
		transferOffset += bytes;
		if (!Dispatch(_outgoing, ChunkHeader + bytes, 0)) Fail("Steam could not transfer the multiplayer save.");
	}

	private static void ReceiveSaveChunk(byte[] data, int size)
	{
		int count = size - ChunkHeader;
		if (incomingSave == null || count <= 0 || count > Chunk || count > incomingSave.Length - transferOffset ||
			BitConverter.ToInt32(data, HeaderSize) != (Recovering ? epoch : _lobbyRevision) || BitConverter.ToInt32(data, HeaderSize + 4) != transferOffset)
		{
			Fail("Invalid multiplayer save transfer.");
			return;
		}
		Buffer.BlockCopy(data, ChunkHeader, incomingSave, transferOffset, count);
		transferOffset += count;
		if (transferOffset != incomingSave.Length) return;
		try
		{
			var save = CoopSave.Decode(incomingSave, SteamRoster());
			if (Recovering)
			{
				incomingSave = null;
				AcceptHistory(save);
				return;
			}
			if (!Setup.SameMap(save.Header.Setup) || save.Header.Colors != Colors)
				throw new InvalidDataException("The save does not match the staged map.");
			Resume = save;
			incomingSave = null;
			RosterRevision++;
		}
		catch (Exception ex) when (CoopSave.FileError(ex)) { Fail("Cannot load multiplayer save: " + ex.Message); }
	}
}
