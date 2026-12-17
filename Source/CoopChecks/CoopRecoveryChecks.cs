using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using Kind = CoopLockstep.Kind;
using Order = CoopLockstep.Order;
using Part = CoopCheckpoint.Part;

internal static partial class Program
{
	private static void DelayChecks()
	{
		var links = new CoopLatency(4);
		long time = 65000;
		void Round(int a, int b, int c)
		{
			foreach (byte peer in new byte[] { 1, 2, 3 })
			{
				int token = links.Probe(peer, time);
				links.Echo(peer, token - 1, time + 500);
				links.Echo(peer, token, time + (peer == 1 ? a : peer == 2 ? b : c));
				links.Echo(peer, token, time + 900);
			}
			time += 1000;
			links.Update();
		}
		for (int i = 0; i < 15; i++) Round(4, 7, 12);
		Require(links.Lead == 2 && links.Ping == 12, "Low latency did not converge or a stale echo was used");
		Round(4, 750, 12);
		Require(links.Lead == 2, "One hitch retimed the whole party");
		Round(100, 180, 140);
		Round(100, 180, 140);
		Require(links.Lead == 7 && links.Ping == 180, "The relay budget does not cover the two longest links");
		Round(500, 730, 800);
		Round(500, 730, 800);
		Require(links.Lead == CoopLockstep.MaxLead, "WAN delay exceeded the bounded input window");

		foreach (int count in new[] { 2, 3, 4 })
		{
			var peers = Enumerable.Range(0, count).Select(i => new Peer((byte)i, count)).ToArray();
			for (int n = 0; n < 2; n++)
			{
				foreach (var peer in peers) Require(!peer.Game.Step(), "Missed the opening proof barrier");
				foreach (var peer in peers) peer.Deliver(peers);
			}
			int commands = 0;
			for (int tick = 0; tick < 390; tick++)
			{
				int requested = tick < 120 ? 12 : tick < 210 ? 2 : 5;
				foreach (var peer in peers)
				{
					peer.Game.SuggestedLead = peer.Seat == 0 ? requested : 3;
					if (tick > 0 && tick < 330 && tick % 2 == 0)
					{
						Require(peer.Game.Enqueue(new Order { Action = Kind.Command, Value = tick * 10 + peer.Seat }), "Dropped a queued order");
						commands++;
					}
					Require(peer.Game.Step() && peer.Game.Turn == tick + 1, "Delay change stalled a sealed turn");
					int expected = tick < 90 ? 4 : tick < 180 ? 12 : tick < 270 ? 2 : 5;
					Require(peer.Game.Lead == expected && peer.State == peers[0].State, "Checkpoints sampled different worlds after retiming");
				}
				if (tick == 87)
				{
					var bad = (byte[])peers[0].Outgoing.Peek().Clone();
					bad[3 * sizeof(int) + CoopCheckpoint.Size] = 255;
					Reject(() => peers[1].Receive(bad));
				}
				foreach (var peer in peers.Reverse()) peer.Deliver(peers);
			}
			Require(peers.All(p => p.Executed.Count == commands && p.Executed.SequenceEqual(peers[0].Executed)), "Retiming lost or duplicated orders");
		}
	}

	private static void RepairChecks()
	{
		var proof = new CoopCheckpoint { [Part.Tick] = 28, [Part.Health] = 97, [Part.Economy] = 4, [Part.Actors] = 309 };
		var freeze = new CoopRecovery(45, true, proof, 2);
		freeze.Stock[0] = -123;
		freeze.Stock[7] = 15;
		freeze.Injuries.Add(ulong.MaxValue, 20);
		var wire = freeze.Encode();
		var offer = CoopRecovery.Read(wire, 0, wire.Length, 2);
		Require(offer.SameWorld(45, true, proof) && offer.Stock[7] == 15 && offer.Stock[0] == -123 &&
			offer.Injuries[ulong.MaxValue] == 20, "Repair offer lost stock, pause or health");
		proof[Part.Health]++;
		proof[Part.Economy]--;
		Require(offer.SameWorld(45, true, proof) && !offer.SameWorld(44, true, proof) && !offer.SameWorld(45, false, proof), "Repaired across turn or pause boundary");
		proof[Part.OtherPositions]++;
		Require(!offer.SameWorld(45, true, proof), "Tried a live patch with different physics");
		Reject(() => CoopRecovery.Read(wire, 0, wire.Length - 1, 2));
		Reject(() => CoopRecovery.Read(wire, 0, wire.Length, 3));
		wire[4] = 2;
		Reject(() => CoopRecovery.Read(wire, 0, wire.Length, 2));
		freeze.Stock[8] = -1;
		Reject(() => CoopRecovery.Read(freeze.Encode(), 0, wire.Length, 2));

		var journal = new CoopJournal();
		var host = new Peer(0, journal: journal);
		var guest = new Peer(1);
		Open(host, guest);
		host.Game.Enqueue(new Order { Action = Kind.Pause, Value = 1 });
		void Turn()
		{
			host.Game.Step(); guest.Game.Step();
			host.Deliver(guest); guest.Deliver(host);
		}
		for (int i = 0; i < 8; i++) Turn();
		host.Game.Enqueue(new Order { Action = Kind.Command, Value = 313 });
		guest.Game.Enqueue(new Order { Action = Kind.Command, Value = 999 });
		Turn();
		host.Game.Reopen(); guest.Game.Reopen();
		Require(host.Game.MissingLink == 1 && !host.Game.CanIssueOrders && host.Game.ElapsedTurns == 10, "Reopened without a barrier or lost journal offset");
		for (int i = 0; i < 3; i++) Turn();
		Require(host.Game.CanIssueOrders && guest.Game.Paused && host.Game.Paused, "Lost the paused match");
		guest.Game.Enqueue(new Order { Action = Kind.Pause, Value = 0 });
		guest.Game.Enqueue(new Order { Action = Kind.Command, Value = 63 });
		for (int i = 0; i < 10; i++) Turn();
		Require(host.Executed.SequenceEqual(new[] { 63 }) && !host.Game.Paused && host.State == guest.State, "Replayed speculative orders after a freeze");
		ulong[] roster = { 23, 57 };
		var info = new CoopSave.Info { Owners = roster, Setup = new CoopSetup(1, -10), Colors = 0x03020100,
			Turns = host.Game.ElapsedTurns, Utc = DateTime.UtcNow };
		var archive = CoopSave.Encode(info, new CoopCheckpoint(), journal);
		// Exercise the same journal and seat remapping before the Workshop
		// extension (TCS1) and before population distribution (TCS2).
		byte[] Legacy(char version, int size)
		{
			var bytes = archive.Take(4 + size).Concat(archive.Skip(4 + CoopSetup.WireSize)).ToArray();
			bytes[3] = (byte)version;
			using var hash = SHA256.Create();
			hash.ComputeHash(bytes, 0, bytes.Length - 32).CopyTo(bytes, bytes.Length - 32);
			return bytes;
		}
		foreach (var bytes in new[] { archive, Legacy('1', CoopSetup.LegacyWireSize), Legacy('2', CoopSetup.V2WireSize) })
		{
			var saved = CoopSave.Decode(bytes, roster.Reverse().ToArray());
			Require(saved.Header.Setup.LegacyTerrain == (bytes != archive), "Replay selected the wrong terrain generator");
			var replay = new Peer(0, seats: saved.Seats);
			using var tape = new CoopSave.Playback(saved);
			for (int turn = 0; turn < info.Turns; ++turn)
			{
				tape.Apply(turn, replay.Game);
				Require(replay.Game.Paused == (turn >= 4 && turn < 14), "Recovery rewound saved orders or changed pause length");
			}
			Require(replay.Executed.SequenceEqual(new[] { 63 }) && replay.Senders.Single() == 1, "Recovery assigned a colony to a new Steam account");
		}
	}
}
