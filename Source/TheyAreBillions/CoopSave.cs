using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;

// Steam transport link zero is always the *current* host. A colony index is
// permanent for the life of the world, including when another party hosts it.
internal sealed class CoopSeats
{
	internal static readonly CoopSeats Identity = new CoopSeats();
	private readonly byte[] colonies = { 0, 1, 2, 3 }, links = { 0, 1, 2, 3 };
	internal byte Colony(byte link) => colonies[link];
	internal byte Link(byte colony) => links[colony];

	internal static CoopSeats Match(ulong[] saved, ulong[] current)
	{
		if (saved.Length < 1 || saved.Length > CoopSetup.MaxPlayers || saved.Length != current.Length) return null;
		var result = new CoopSeats();
		int used = 0;
		for (byte link = 0; link < current.Length; link++)
		{
			int seat = Array.IndexOf(saved, current[link]);
			if (current[link] == 0 || seat < 0 || (used & (1 << seat)) != 0) return null;
			used |= 1 << seat;
			result.colonies[link] = (byte)seat;
			result.links[seat] = link;
		}
		return result;
	}
}

// Store one record per non-empty sealed seat, not one snapshot per tick. The
// host appends only after execution. A second save includes its entire ancestry.
internal sealed class CoopJournal
{
	private readonly MemoryStream stream = new MemoryStream();
	private readonly BinaryWriter writer;
	private readonly int previous;
	internal CoopCheckpoint Verified { get; set; }

	internal CoopJournal(CoopSave resume = null)
	{
		writer = new BinaryWriter(stream);
		if (resume == null) return;
		previous = resume.Header.Turns;
		var history = resume.History;
		stream.Write(history.Array, history.Offset, history.Count);
	}

	internal void Append(int turn, byte colony, CoopLockstep.Order[] orders)
	{
		if (stream.Length > CoopSave.MaxBytes) return;
		writer.Write(previous + turn);
		writer.Write(colony);
		CoopLockstep.WriteOrders(writer, orders);
	}

	internal int TotalTurns(int turn) => previous + turn;

	// Append never seeks or rewrites bytes. A captured prefix is immutable even
	// when the stream subsequently grows into a new backing array.
	internal ArraySegment<byte> History => new ArraySegment<byte>(stream.GetBuffer(), 0, (int)stream.Length);
}

internal sealed class CoopSave
{
	private const uint LegacyMagic = 0x31534354, V2Magic = 0x32534354, Magic = 0x33534354; // TCS1 / TCS2 / TCS3
	internal const int RecoverySlots = 3;
	private const int DigestSize = 32;
	internal const int MaxBytes = 16 * 1024 * 1024;
	private const int MaxTurns = 30 * 60 * 60 * 48;
	private const string Extension = ".tabcoop";
	internal sealed class Info
	{
		internal string Path;
		internal CoopSetup Setup;
		internal ulong[] Owners;
		internal int Colors, Turns, Day, Hour;
		internal DateTime Utc;
		internal bool Automatic;
		internal string Time => $"Day {Day}, {Hour:D2}:00";
	}

	internal readonly Info Header;
	internal readonly CoopCheckpoint Proof;
	internal readonly CoopSeats Seats;
	internal readonly byte[] Data;
	internal readonly ArraySegment<byte> History;

	private CoopSave(byte[] bytes, Info info, CoopSeats seats, CoopCheckpoint proof, int offset)
	{
		Header = info;
		Proof = proof;
		Seats = seats;
		Data = bytes;
		History = new ArraySegment<byte>(bytes, offset, bytes.Length - DigestSize - offset);
	}

	private static void Validate(Info info)
	{
		if (info.Turns <= 0 || info.Turns > MaxTurns || (uint)info.Day > 10000 || (uint)info.Hour >= 24)
			throw new InvalidDataException("Invalid multiplayer save time.");
		int used = 0;
		for (int i = 0; i < CoopSetup.MaxPlayers; ++i)
		{
			int index = (info.Colors >> (i * 8)) & 255;
			if (index >= CoopSetup.ColorCount || (used & (1 << index)) != 0)
				throw new InvalidDataException("Invalid multiplayer save colors.");
			used |= 1 << index;
		}
	}

	private static int HeaderSize(Info info, ArraySegment<byte> history)
	{
		Validate(info);
		if (CoopSeats.Match(info.Owners, info.Owners) == null) throw new InvalidDataException("Missing Steam identity.");
		int size = 4 + CoopSetup.WireSize + 4 * sizeof(int) + 8 + 2 + info.Owners.Length * sizeof(ulong) + CoopCheckpoint.Size;
		if (size + history.Count + DigestSize > MaxBytes) throw new InvalidDataException("This match exceeds the multiplayer save size limit.");
		return size;
	}

	private static void WriteHeader(BinaryWriter writer, Info info, CoopCheckpoint proof)
	{
		writer.Write(Magic);
		writer.Write(info.Setup.Encode());
		writer.Write(info.Colors);
		writer.Write(info.Turns);
		writer.Write(info.Day);
		writer.Write(info.Hour);
		writer.Write(info.Utc.Ticks);
		writer.Write(info.Automatic);
		writer.Write((byte)info.Owners.Length);
		foreach (ulong owner in info.Owners) writer.Write(owner);
		proof.Write(writer);
	}

	internal static byte[] Encode(Info info, CoopCheckpoint proof, CoopJournal journal)
	{
		var history = journal.History;
		int length = HeaderSize(info, history) + history.Count + DigestSize;
		var bytes = new byte[length];
		using var writer = new BinaryWriter(new MemoryStream(bytes));
		WriteHeader(writer, info, proof);
		writer.Write(history.Array, history.Offset, history.Count);
		using var hash = SHA256.Create();
		writer.Write(hash.ComputeHash(bytes, 0, length - DigestSize));
		return bytes;
	}

	private static Info ReadHeader(BinaryReader reader)
	{
		int size = reader.ReadUInt32() switch {
			Magic => CoopSetup.WireSize,
			V2Magic => CoopSetup.V2WireSize,
			LegacyMagic => CoopSetup.LegacyWireSize,
			_ => throw new InvalidDataException("Unsupported multiplayer save format.")
		};
		var info = new Info {
			Setup = CoopSetup.Decode(reader.ReadBytes(size), 0, size),
			Colors = reader.ReadInt32(), Turns = reader.ReadInt32(), Day = reader.ReadInt32(), Hour = reader.ReadInt32()
		};
		long ticks = reader.ReadInt64();
		if (ticks < 0 || ticks > DateTime.MaxValue.Ticks) throw new InvalidDataException("Invalid save date.");
		info.Utc = new DateTime(ticks, DateTimeKind.Utc);
		info.Automatic = reader.ReadBoolean();
		int count = reader.ReadByte();
		if (count < 1 || count > CoopSetup.MaxPlayers) throw new InvalidDataException("Invalid multiplayer save roster.");
		info.Owners = new ulong[count];
		for (int i = 0; i < count; i++) info.Owners[i] = reader.ReadUInt64();
		Validate(info);
		return info;
	}

	internal static CoopSave Decode(byte[] bytes, ulong[] roster)
	{
		if (bytes.Length <= DigestSize || bytes.Length > MaxBytes) throw new InvalidDataException("Invalid multiplayer save size.");
		int end = bytes.Length - DigestSize;
		using var hash = SHA256.Create();
		byte[] digest = hash.ComputeHash(bytes, 0, end);
		for (int i = 0; i < digest.Length; i++)
			if (digest[i] != bytes[end + i]) throw new InvalidDataException("Multiplayer save is damaged or incomplete.");
		using var reader = new BinaryReader(new MemoryStream(bytes, 0, end, false));
		var info = ReadHeader(reader);
		var seats = CoopSeats.Match(info.Owners, roster);
		if (seats == null) throw new InvalidDataException("All original Steam players, and only those players, must be in the party.");
		var proof = CoopCheckpoint.Read(reader);
		if (proof[CoopCheckpoint.Part.Tick] > (ulong)info.Turns) throw new InvalidDataException("Invalid save checkpoint.");
		var save = new CoopSave(bytes, info, seats, proof, (int)reader.BaseStream.Position);
		// Validate the complete stream before anyone can ready up or execute a command.
		using var replay = new Playback(save);
		while (replay.Next < info.Turns) replay.Apply(replay.Next, null);
		return save;
	}

	internal sealed class Playback : IDisposable
	{
		private readonly BinaryReader reader;
		private readonly int players, turns;
		internal int Next { get; private set; }

		internal Playback(CoopSave save)
		{
			players = save.Header.Owners.Length;
			turns = save.Header.Turns;
			var data = save.History;
			reader = new BinaryReader(new MemoryStream(data.Array, data.Offset, data.Count, false));
			Advance();
		}

		private void Advance()
		{
			if (reader.BaseStream.Position == reader.BaseStream.Length) { Next = turns; return; }
			int next = reader.ReadInt32();
			if (next < Next || next >= turns) throw new InvalidDataException("Invalid saved input turn.");
			Next = next;
		}

		internal void Apply(int turn, CoopLockstep session)
		{
			int last = -1;
			while (Next == turn && turn < turns)
			{
				byte seat = reader.ReadByte();
				if (seat <= last || seat >= players) throw new InvalidDataException("Invalid saved input seat.");
				last = seat;
				var orders = CoopLockstep.ReadOrders(reader, seat, players);
				if (orders.Length == 0) throw new InvalidDataException("Empty saved command list.");
				session?.ApplyOrders(seat, orders);
				Advance();
			}
		}

		public void Dispose() => reader.Dispose();
	}

	internal static List<Info> Find(string directory, ulong[] roster)
	{
		var saves = new List<Info>();
		if (!Directory.Exists(directory)) return saves;
		foreach (string path in Directory.EnumerateFiles(directory, "*" + Extension))
		{
			try
			{
				using var reader = new BinaryReader(File.OpenRead(path));
				if (reader.BaseStream.Length > MaxBytes) continue;
				var info = ReadHeader(reader);
				if (CoopSeats.Match(info.Owners, roster) == null) continue;
				info.Path = path;
				saves.Add(info);
			}
			catch (Exception ex) when (FileError(ex)) { /* A bad entry must not hide other parties' saves. */ }
		}
		saves.Sort((a, b) => b.Utc.CompareTo(a.Utc));
		return saves;
	}

	internal static CoopSave Open(string path, ulong[] roster)
	{
		using var file = new BinaryReader(File.OpenRead(path));
		if (file.BaseStream.Length > MaxBytes) throw new InvalidDataException("Multiplayer save is too large.");
		return Decode(file.ReadBytes((int)file.BaseStream.Length), roster);
	}

	internal static void Store(string directory, Info info, CoopCheckpoint proof, CoopJournal journal)
	{
		byte[] data = Encode(info, proof, journal);
		Directory.CreateDirectory(directory);
		string name = (info.Automatic ? "Autosave-" : "Colony-") + info.Utc.ToString("yyyyMMdd-HHmmss-fffffff", CultureInfo.InvariantCulture);
		Publish(Path.Combine(directory, name + Extension), false, file => file.Write(data, 0, data.Length));
	}

	// File names identify a party, not a particular host or colony order. Never
	// rename/delete the other slots: a crash can cost at most the pending write.
	private static string RecoveryPath(string directory, ulong[] owners, SHA256 hash)
	{
		var sorted = (ulong[])owners.Clone();
		Array.Sort(sorted);
		var ids = new byte[sorted.Length * sizeof(ulong)];
		Buffer.BlockCopy(sorted, 0, ids, 0, ids.Length);
		string key = BitConverter.ToString(hash.ComputeHash(ids), 0, 16).Replace("-", "");
		string oldest = null;
		DateTime oldestTime = DateTime.MaxValue;
		for (int i = 1; i <= RecoverySlots; i++)
		{
			string path = Path.Combine(directory, $"Recovery-{key}-{i}{Extension}");
			if (!File.Exists(path)) return path;
			DateTime written = File.GetLastWriteTimeUtc(path);
			if (oldest == null || written < oldestTime) { oldest = path; oldestTime = written; }
		}
		return oldest;
	}

	internal static void StorePeriodic(string directory, Info info, CoopCheckpoint proof, ArraySegment<byte> history)
	{
		// Hash and write the frozen prefix in place rather than allocating a
		// second journal-sized array just to concatenate header, body and digest.
		var header = new byte[HeaderSize(info, history)];
		using (var writer = new BinaryWriter(new MemoryStream(header))) WriteHeader(writer, info, proof);
		Directory.CreateDirectory(directory);
		using var hash = SHA256.Create();
		string path = RecoveryPath(directory, info.Owners, hash);
		hash.TransformBlock(header, 0, header.Length, null, 0);
		hash.TransformBlock(history.Array, history.Offset, history.Count, null, 0);
		hash.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
		byte[] digest = hash.Hash;
		Publish(path, true, file =>
		{
			file.Write(header, 0, header.Length);
			file.Write(history.Array, history.Offset, history.Count);
			file.Write(digest, 0, digest.Length);
		});
	}

	private static void Publish(string path, bool replace, Action<FileStream> write)
	{
		string temp = path + ".tmp";
		try
		{
			using (var file = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
			{
				write(file);
				file.Flush(true);
			}
			if (replace && File.Exists(path)) File.Replace(temp, path, null);
			else File.Move(temp, path);
		}
		finally { if (File.Exists(temp)) File.Delete(temp); }
	}

	internal static bool FileError(Exception ex) => ex is IOException || ex is InvalidDataException || ex is UnauthorizedAccessException;
}
