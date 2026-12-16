using System;
using System.IO;

internal static class CoopWorkshopChecks
{
	internal static void Run()
	{
		// A full-width title ends in a multi-byte scalar. A following seat ID
		// must not be interpreted as more title bytes, even without a NUL.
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
		if (legacy.IsWorkshop || legacy.Seed != -710 || legacy.SameMap(setup))
			throw new Exception("A legacy save read Workshop bytes beyond its settings");

		void Reject(byte[] packet)
		{
			try { CoopSetup.Decode(packet, 0, packet.Length); }
			catch (InvalidDataException) { return; }
			throw new Exception("Accepted ambiguous Workshop settings");
		}
		var malformed = setup.Encode();
		malformed[malformed.Length - 1] = 0xff;
		Reject(malformed);
		malformed = setup.Encode();
		malformed[malformed.Length - 8] = 0;
		Reject(malformed);
		malformed = setup.Encode();
		Array.Clear(malformed, CoopSetup.LegacyWireSize + sizeof(ulong), 32);
		Reject(malformed);
	}
}
