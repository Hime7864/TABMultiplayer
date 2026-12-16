using System;
using System.Collections.Generic;
using System.IO;
using Part = CoopCheckpoint.Part;

// Only small, reversible values are patched in a live scene. Actor lifetimes,
// contact pairs, AI, commands, RNG and structure changes require a clean replay.
internal sealed class CoopRecovery
{
	internal const int Resources = 5, MaxInjuries = 2048;
	internal readonly int Turns;
	internal readonly bool Paused;
	internal readonly CoopCheckpoint Proof;
	internal readonly int[] Stock;
	internal readonly Dictionary<ulong, int> Injuries = new Dictionary<ulong, int>();

	internal CoopRecovery(int turns, bool paused, CoopCheckpoint proof, int players)
	{
		Turns = turns;
		Paused = paused;
		Proof = proof;
		Stock = new int[players * Resources];
	}

	internal bool SameWorld(int turns, bool paused, CoopCheckpoint other)
	{
		if (Turns != turns || Paused != paused) return false;
		for (Part part = 0; part < Part.Count; part++)
			if (part != Part.Economy && part != Part.Health && Proof[part] != other[part]) return false;
		return true;
	}

	internal byte[] Encode()
	{
		using var stream = new MemoryStream();
		using var writer = new BinaryWriter(stream);
		writer.Write(Turns);
		writer.Write(Paused);
		Proof.Write(writer);
		foreach (int value in Stock) writer.Write(value);
		writer.Write((ushort)Injuries.Count);
		foreach (var pair in Injuries)
		{
			writer.Write(pair.Key);
			writer.Write(pair.Value);
		}
		return stream.ToArray();
	}

	internal static CoopRecovery Read(byte[] data, int offset, int size, int players)
	{
		using var stream = new MemoryStream(data, offset, size, false);
		using var reader = new BinaryReader(stream);
		int turns = reader.ReadInt32();
		byte pause = reader.ReadByte();
		var proof = CoopCheckpoint.Read(reader);
		if (turns <= 0 || proof[Part.Tick] > (ulong)turns || pause > 1 || players < 2 || players > CoopSetup.MaxPlayers)
			throw new InvalidDataException("Invalid repair boundary.");
		var result = new CoopRecovery(turns, pause != 0, proof, players);
		for (int i = 0; i < result.Stock.Length; i++)
		{
			int value = reader.ReadInt32();
			if (i % Resources == 0 ? value is < -10000 or > 8000000 : value is < 0 or > 200000)
				throw new InvalidDataException("Invalid repair stock.");
			result.Stock[i] = value;
		}
		int count = reader.ReadUInt16();
		if (count > MaxInjuries || stream.Length - stream.Position != count * 12)
			throw new InvalidDataException("Invalid repair health list.");
		for (int i = 0; i < count; i++)
		{
			ulong id = reader.ReadUInt64();
			int health = reader.ReadInt32();
			if (id == 0 || health <= 0 || result.Injuries.ContainsKey(id)) throw new InvalidDataException("Invalid repair actor.");
			result.Injuries.Add(id, health);
		}
		return result;
	}
}
