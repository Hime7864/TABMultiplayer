using System;
using System.IO;

internal static class CoopWorkshopChecks
{
	internal static void Run()
	{
		// A full-width title ends in a multi-byte scalar. Neither terrain flags
		// nor the following seat ID may be interpreted as additional title bytes.
		const ulong published = 0x100000001UL;
		string title = new string('A', 60) + "\U00020000";
		var hash = new byte[32];
		hash[31] = 0x80;
		var setup = new CoopSetup(7, -710, workshopId: published, workshopDigest: Convert.ToBase64String(hash), workshopTitle: title);
		var stage = new byte[5 + CoopSetup.WireSize + 8];
		setup.WithRevision(9).Encode().CopyTo(stage, 5);
		stage[stage.Length - 8] = 0xff;
		var received = CoopSetup.Decode(stage, 5, CoopSetup.WireSize);
		if (!received.IsWorkshop || received.WorkshopId != published || received.WorkshopTitle != title || received.Revision != 9 ||
			received.WorkshopDigest != setup.WorkshopDigest || !setup.SameMap(received))
			throw new Exception("Staged Workshop identity was lost during a revision change");

		var other = setup.Encode();
		other[CoopSetup.LegacyWireSize + sizeof(ulong)] ^= 1;
		if (setup.SameMap(CoopSetup.Decode(other, 0, other.Length)))
			throw new Exception("A revised Workshop item reused the previous preview");
		var legacy = CoopSetup.Decode(stage, 5, CoopSetup.LegacyWireSize);
		if (legacy.IsWorkshop || legacy.Seed != -710 || legacy.SameMap(setup) || !legacy.LegacyTerrain ||
			legacy.Distribution != CoopDistribution.Normal)
			throw new Exception("A legacy save read Workshop bytes beyond its settings");
		var v2 = CoopSetup.Decode(stage, 5, CoopSetup.V2WireSize);
		var migrated = CoopSetup.Decode(v2.WithRevision(10).Encode(), 0, CoopSetup.WireSize);
		if (!v2.LegacyTerrain || v2.Distribution != CoopDistribution.Normal || v2.SameMap(setup) ||
			!v2.SameMap(migrated) || migrated.WorkshopTitle != title || migrated.WorkshopDigest != setup.WorkshopDigest)
			throw new Exception("Migrating a TCS2 Workshop map lost its terrain or title");

		void Reject(byte[] packet)
		{
			try { CoopSetup.Decode(packet, 0, packet.Length); }
			catch (InvalidDataException) { return; }
			throw new Exception("Accepted ambiguous Workshop settings");
		}
		var malformed = setup.Encode();
		malformed[CoopSetup.V2WireSize - 1] = 0xff;
		Reject(malformed);
		malformed = setup.Encode();
		malformed[CoopSetup.V2WireSize - 8] = 0;
		Reject(malformed);
		malformed = setup.Encode();
		Array.Clear(malformed, CoopSetup.LegacyWireSize + sizeof(ulong), 32);
		Reject(malformed);
		malformed = setup.Encode();
		malformed[9] = 2; // Even a large Workshop map owns its own distribution.
		foreach (var mode in new[] { CoopDistribution.Balanced, CoopDistribution.Fixed })
		{
			malformed[CoopSetup.V2WireSize] = (byte)mode;
			Reject(malformed);
		}
	}
}
