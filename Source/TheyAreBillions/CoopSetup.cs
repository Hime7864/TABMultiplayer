using System;
using System.IO;
using System.Text;
using ZX;

internal enum CoopSpawn : byte { Even, Balanced, Random, Clustered }
internal enum CoopDistribution : byte { Normal, Balanced, Fixed }

// Indexes in this table are part of the Steam lobby protocol. The host
// publishes a concrete seed even for a randomly rolled map.
internal sealed class CoopSetup
{
	internal static readonly int[] Sizes = { 256, 320, 384, 512 };
	internal static readonly int[] Days = { 150, 120, 100, 80 };
	internal static readonly int[] Population = { 20, 50, 80, 100, 120, 150 };
	internal const int MaxPlayers = 4;
	internal const int ColorCount = 6;
	internal const int LegacyWireSize = 13;
	private const int DigestOffset = LegacyWireSize + sizeof(ulong), TitleOffset = DigestOffset + 32;
	internal const int TitleBytes = 64, V2WireSize = TitleOffset + TitleBytes, WireSize = V2WireSize + 1;
	private const byte LegacyTerrainFlag = 0x80, SharedRoutesFlag = 0x40;
	private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
	internal readonly ulong WorkshopId;
	internal readonly string WorkshopDigest, WorkshopTitle;
	internal bool IsWorkshop => WorkshopId != 0;
	internal readonly int Revision, Seed, SizeIndex, DaysIndex, PopulationIndex;
	internal readonly ZXMapThemeType Theme;
	internal readonly CoopSpawn Spawn;
	internal readonly CoopDistribution Distribution;
	internal readonly bool LegacyTerrain;
	// Saves are replays. Matches begun before 1.1.7 must keep a separate
	// route search per infected to reproduce the same world.
	internal readonly bool LegacyRoutes;

	internal CoopSetup(int revision, int seed, ZXMapThemeType theme = ZXMapThemeType.BR,
		int sizeIndex = 0, int daysIndex = 2, int populationIndex = 3, CoopSpawn spawn = CoopSpawn.Even,
		ulong workshopId = 0, string workshopDigest = null, string workshopTitle = null,
		CoopDistribution distribution = CoopDistribution.Normal, bool legacyTerrain = false, bool legacyRoutes = false)
	{
		if (revision <= 0 || seed == int.MinValue || theme < ZXMapThemeType.BR || theme > ZXMapThemeType.VO ||
			(uint)sizeIndex >= Sizes.Length || (uint)daysIndex >= Days.Length || (uint)populationIndex >= Population.Length ||
			spawn > CoopSpawn.Clustered || distribution > CoopDistribution.Fixed ||
			distribution != CoopDistribution.Normal && (workshopId != 0 || legacyTerrain || Sizes[sizeIndex] <= 256))
			throw new InvalidDataException("Unsupported co-op map settings.");
		if (workshopId == 0)
		{
			if (workshopDigest != null || workshopTitle != null)
				throw new InvalidDataException("Unexpected Workshop metadata.");
		}
		else
		{
			if (workshopId == ulong.MaxValue || workshopDigest?.Length != 44 || string.IsNullOrWhiteSpace(workshopTitle) ||
				workshopTitle.Length > TitleBytes)
				throw new InvalidDataException("Invalid Workshop map.");
			foreach (char c in workshopTitle)
				if (char.IsControl(c)) throw new InvalidDataException("Invalid Workshop title.");
			try
			{
				var digest = Convert.FromBase64String(workshopDigest);
				if (digest.Length != 32 || Convert.ToBase64String(digest) != workshopDigest ||
					Array.TrueForAll(digest, b => b == 0) || Utf8.GetByteCount(workshopTitle) > TitleBytes)
					throw new InvalidDataException("Invalid Workshop metadata.");
			}
			catch (Exception ex) when (ex is FormatException || ex is EncoderFallbackException)
			{
				throw new InvalidDataException("Invalid Workshop metadata.", ex);
			}
		}
		WorkshopId = workshopId;
		WorkshopDigest = workshopDigest;
		WorkshopTitle = workshopTitle;
		Revision = revision;
		Seed = seed;
		Theme = theme;
		Spawn = spawn;
		Distribution = distribution;
		LegacyTerrain = legacyTerrain;
		LegacyRoutes = legacyRoutes;
		SizeIndex = sizeIndex;
		DaysIndex = daysIndex;
		PopulationIndex = populationIndex;
	}

	internal CoopSetup WithRevision(int revision) =>
		new CoopSetup(revision, Seed, Theme, SizeIndex, DaysIndex, PopulationIndex, Spawn, WorkshopId, WorkshopDigest,
			WorkshopTitle, Distribution, LegacyTerrain, LegacyRoutes);

	internal bool SameMap(CoopSetup other) => other != null && other.Seed == Seed && other.Theme == Theme &&
		other.SizeIndex == SizeIndex && other.DaysIndex == DaysIndex && other.PopulationIndex == PopulationIndex &&
		other.Spawn == Spawn && other.WorkshopId == WorkshopId && other.WorkshopDigest == WorkshopDigest &&
		other.WorkshopTitle == WorkshopTitle && other.Distribution == Distribution && other.LegacyTerrain == LegacyTerrain &&
		other.LegacyRoutes == LegacyRoutes;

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
		if (IsWorkshop)
		{
			for (int i = 0; i < sizeof(ulong); i++) packet[LegacyWireSize + i] = (byte)(WorkshopId >> (8 * i));
			Convert.FromBase64String(WorkshopDigest).CopyTo(packet, DigestOffset);
			Utf8.GetBytes(WorkshopTitle, 0, WorkshopTitle.Length, packet, TitleOffset);
		}
		packet[V2WireSize] = (byte)((byte)Distribution | (LegacyTerrain ? LegacyTerrainFlag : 0) | (LegacyRoutes ? 0 : SharedRoutesFlag));
		return packet;
	}

	internal static CoopSetup Decode(byte[] packet, int offset, int length)
	{
		if ((length != WireSize && length != V2WireSize && length != LegacyWireSize) || offset < 0 || packet.Length - offset < length)
			throw new InvalidDataException("Invalid co-op setup length.");
		if (length == LegacyWireSize && packet[offset + 12] > (byte)CoopSpawn.Random)
			throw new InvalidDataException("Unsupported legacy spawn option.");
		// Neither the TCS3 flags nor the next field belongs to a full-width Workshop title.
		int end = offset + Math.Min(length, V2WireSize);
		byte flags = length == WireSize ? packet[end] : LegacyTerrainFlag;
		ulong id = length == LegacyWireSize ? 0 : BitConverter.ToUInt64(packet, offset + LegacyWireSize);
		string digest = null, title = null;
		int padding = offset + DigestOffset;
		if (id != 0)
		{
			digest = Convert.ToBase64String(packet, padding, 32);
			padding = offset + TitleOffset;
			while (padding < end && packet[padding] != 0) padding++;
			try { title = Utf8.GetString(packet, offset + TitleOffset, padding - offset - TitleOffset); }
			catch (DecoderFallbackException ex) { throw new InvalidDataException("Invalid Workshop title.", ex); }
		}
		for (; padding < end; padding++)
			if (packet[padding] != 0) throw new InvalidDataException("Invalid Workshop padding.");
		return new CoopSetup(BitConverter.ToInt32(packet, offset), BitConverter.ToInt32(packet, offset + 4),
			(ZXMapThemeType)packet[offset + 8], packet[offset + 9], packet[offset + 10], packet[offset + 11],
			(CoopSpawn)packet[offset + 12], id, digest, title,
			(CoopDistribution)(flags & ~(LegacyTerrainFlag | SharedRoutesFlag)), (flags & LegacyTerrainFlag) != 0,
			(flags & SharedRoutesFlag) == 0);
	}
}
