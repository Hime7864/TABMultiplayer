using System;
using System.IO;
using ZX;

internal enum CoopSpawn : byte { Even, Balanced, Random }

// Indexes in this table are part of the Steam lobby protocol. The host
// publishes a concrete seed even for a randomly rolled map.
internal sealed class CoopSetup
{
	internal static readonly int[] Sizes = { 256, 320, 384, 512 };
	internal static readonly int[] Days = { 150, 120, 100, 80 };
	internal static readonly int[] Population = { 20, 50, 80, 100, 120, 150 };
	internal const int MaxPlayers = 4;
	internal const int ColorCount = 6;
	internal const int WireSize = 13;
	internal readonly int Revision, Seed, SizeIndex, DaysIndex, PopulationIndex;
	internal readonly ZXMapThemeType Theme;
	internal readonly CoopSpawn Spawn;

	internal CoopSetup(int revision, int seed, ZXMapThemeType theme = ZXMapThemeType.BR,
		int sizeIndex = 0, int daysIndex = 2, int populationIndex = 3, CoopSpawn spawn = CoopSpawn.Even)
	{
		if (revision <= 0 || seed == int.MinValue || theme < ZXMapThemeType.BR || theme > ZXMapThemeType.VO ||
			(uint)sizeIndex >= Sizes.Length || (uint)daysIndex >= Days.Length || (uint)populationIndex >= Population.Length ||
			spawn > CoopSpawn.Random)
			throw new InvalidDataException("Unsupported co-op map settings.");
		Revision = revision;
		Seed = seed;
		Theme = theme;
		Spawn = spawn;
		SizeIndex = sizeIndex;
		DaysIndex = daysIndex;
		PopulationIndex = populationIndex;
	}

	internal CoopSetup WithRevision(int revision) =>
		new CoopSetup(revision, Seed, Theme, SizeIndex, DaysIndex, PopulationIndex, Spawn);

	internal bool SameMap(CoopSetup other) => other != null && other.Seed == Seed && other.Theme == Theme &&
		other.SizeIndex == SizeIndex && other.DaysIndex == DaysIndex && other.PopulationIndex == PopulationIndex &&
		other.Spawn == Spawn;

	internal byte[] Encode()
	{
		byte[] packet = new byte[WireSize];
		for (int i = 0; i < sizeof(int); i++)
		{
			packet[i] = (byte)(Revision >> (8 * i));
			packet[i + 4] = (byte)(Seed >> (8 * i));
		}
		packet[8] = (byte)Theme;
		packet[9] = (byte)SizeIndex;
		packet[10] = (byte)DaysIndex;
		packet[11] = (byte)PopulationIndex;
		packet[12] = (byte)Spawn;
		return packet;
	}

	internal static CoopSetup Decode(byte[] packet, int offset, int length)
	{
		if (length != WireSize || offset < 0 || packet.Length - offset < length)
			throw new InvalidDataException("Invalid co-op setup length.");
		return new CoopSetup(BitConverter.ToInt32(packet, offset), BitConverter.ToInt32(packet, offset + 4),
			(ZXMapThemeType)packet[offset + 8], packet[offset + 9], packet[offset + 10], packet[offset + 11],
			(CoopSpawn)packet[offset + 12]);
	}
}
