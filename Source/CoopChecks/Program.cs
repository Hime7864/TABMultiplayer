using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using DXVision;
using Kind = CoopLockstep.Kind;
using Order = CoopLockstep.Order;

internal static partial class Program
{
	private static void Require(bool condition, string error)
	{
		if (!condition) throw new Exception(error);
	}

	private static void Reject(Action action)
	{
		try { action(); }
		catch (InvalidDataException) { return; }
		catch (EndOfStreamException) { return; }
		throw new Exception("Invalid packet or divergent state was accepted");
	}

	private sealed class Peer
	{
		internal readonly Queue<byte[]> Outgoing = new Queue<byte[]>();
		internal readonly CoopLockstep Game;
		internal readonly List<int> Executed = new List<int>();
		internal readonly List<byte> Senders = new List<byte>();
		internal ulong State;
		internal bool SendClosed;
		internal readonly byte Seat;

		internal Peer(byte seat, int count = 2, int seed = -10, CoopSeats seats = null, CoopJournal journal = null)
		{
			Seat = seat;
			Game = new CoopLockstep(seed, count, seat, data =>
			{
				if (SendClosed) return false;
				Outgoing.Enqueue((byte[])data.Clone());
				return true;
			}, Apply, () => new CoopCheckpoint { [CoopCheckpoint.Part.Health] = State }, seats, journal);
		}

		private void Apply(byte sender, Order order)
		{
			Senders.Add(sender);
			Executed.Add(order.Value);
			State = State * 31 + (uint)order.Value + order.Target + order.Slot;
			foreach (ulong id in order.Actors) State = State * 17 + id;
			if (order.Shift) State ^= (uint)(order.Point.X * 8 + order.Size.Height);
		}

		internal void Receive(byte[] frame, byte sender = 0) => Game.Receive(sender, frame, 0, frame.Length);

		internal void Deliver(params Peer[] others)
		{
			while (Outgoing.Count != 0)
			{
				var frame = Outgoing.Dequeue();
				foreach (var to in others)
					if (to != this) to.Receive(frame, Seat);
			}
		}
	}

	private static void Open(Peer host, Peer guest)
	{
		foreach (Kind kind in Enum.GetValues(typeof(Kind)))
			Require(!host.Game.Enqueue(new Order { Action = kind, Value = 1 }), "Accepted pre-load " + kind);
		for (int i = 0; i < 100; i++) Require(!host.Game.Step(), "Advanced without peer");
		Require(host.Game.Turn == 0 && host.Executed.Count == 0, "Speculative mutation");
		host.Deliver(guest);
		Require(!guest.Game.Enqueue(new Order { Action = Kind.Command }), "Accepted input on remote proof alone");
		Require(!guest.Game.Step(), "Guest started before host confirmed the opening state");
		host.Receive(guest.Outgoing.Dequeue(), 1);
		Require(!host.Game.Step(), "Host started without acknowledgment");
		Require(!host.Game.Enqueue(new Order { Action = Kind.Pause, Value = 1 }) &&
			!guest.Game.Enqueue(new Order { Action = Kind.RepairAll }), "Buffered input during confirmation");
		host.Deliver(guest);
		guest.Deliver(host);
		Require(host.Game.Step() && guest.Game.Step(), "Opening handshake stalled");
		Require(host.Executed.Count == 0 && guest.Executed.Count == 0, "Replayed an early order");
	}

	private static void Solo()
	{
		var applied = new List<int>();
		var game = new CoopLockstep(42, 1, 0, _ => throw new Exception("Solo sent a packet"),
			(seat, order) => { Require(seat == 0, "Wrong solo colony"); applied.Add(order.Value); },
			() => throw new Exception("Solo hashed the world for an absent peer"));
		Require(!game.Enqueue(new Order { Action = Kind.Command }), "Solo accepted input while loading");
		Require(game.Step() && game.CanIssueOrders && game.Turn == 1, "Solo waited for a guest");
		Require(!game.Enqueue(new Order { Action = Kind.Trade, Target = 1, Value = 10 }), "Solo trade to missing guest");
		game.Enqueue(new Order { Action = Kind.Command, Value = 71 });
		game.Enqueue(new Order { Action = Kind.Pause, Value = 1 });
		Require(!game.Step() && game.Paused && applied.SequenceEqual(new[] { 71 }), "Solo input was delayed or lost");
		game.Enqueue(new Order { Action = Kind.Pause, Value = 0 });
		for (int i = 0; i < 200; i++) Require(game.Step(), "Solo stalled after resume");
		Require(game.Turn == 202 && applied.Count == 1, "Solo replayed a command");
	}

	private static void Pair()
	{
		var host = new Peer(0);
		var guest = new Peer(1);
		Open(host, guest);
		host.Game.Enqueue(new Order { Action = Kind.Command, Value = 17, Actors = new ulong[] { 2, ulong.MaxValue },
			Target = 9, Slot = 4, Shift = true, Point = new PointF(17.5f, 11), Size = new SizeF(3, 3) });
		guest.Game.Enqueue(new Order { Action = Kind.Command, Value = 23 });
		foreach (var invalid in new[] {
			new Order { Action = Kind.Mayor, Slot = 1, Target = 1 },
			new Order { Action = Kind.Mayor, Slot = 1, Actors = new ulong[] { 3 } },
			new Order { Action = Kind.Mayor, Slot = 1, Value = 2 },
			new Order { Action = Kind.Mayor, Slot = 0 },
			new Order { Action = Kind.Mayor, Slot = 5 },
			new Order { Action = Kind.WorkshopChoice, Value = 0 },
			new Order { Action = Kind.WorkshopChoice, Value = -1 },
			new Order { Action = Kind.WorkshopChoice, Value = 1, Target = 1 },
			new Order { Action = Kind.WorkshopChoice, Value = 1, Shift = true },
			new Order { Action = Kind.WorkshopChoice, Value = 1, Actors = new ulong[] { 2 } }
		})
		{
			Require(!host.Game.Enqueue(invalid), "Malformed or targeted " + invalid.Action + " was accepted locally");
			using var stream = new MemoryStream();
			CoopLockstep.WriteOrders(new BinaryWriter(stream), new[] { invalid });
			stream.Position = 0;
			Reject(() => CoopLockstep.ReadOrders(new BinaryReader(stream), 0, 2));
		}
		Require(guest.Game.Enqueue(new Order { Action = Kind.Mayor, Slot = 1, Value = 1 }), "Guest could not choose their mayor");
		Require(guest.Game.Enqueue(new Order { Action = Kind.WorkshopChoice, Slot = 255, Value = 37 }), "Guest could not answer a map prompt");
		for (int i = 1; i <= 4; i++)
		{
			Require(host.Game.Step() && guest.Game.Step(), "Initial input window stalled");
			host.Deliver(guest);
			guest.Deliver(host);
		}
		Require(host.Executed.SequenceEqual(new[] { 17, 23, 1, 37 }) && host.Executed.SequenceEqual(guest.Executed), "Guest decisions changed playback order");
		Require(host.State == guest.State, "Order data differed on the wire");
		Require(host.Senders.SequenceEqual(new byte[] { 0, 1, 1, 1 }) && host.Senders.SequenceEqual(guest.Senders),
			"Peer-relative order authority switched colony owners");
		for (int i = 5; i < 600; i++)
		{
			if (i == 5 || i == 14) guest.Game.Enqueue(new Order { Action = Kind.Pause, Value = i == 5 ? 1 : 0 });
			if (i % 7 == 0) host.Game.Enqueue(new Order { Action = Kind.Command, Value = i });
			if (i % 5 == 0) guest.Game.Enqueue(new Order { Action = Kind.Command, Value = -i });
			if (i % 3 == 0) host.Deliver(guest);
			if (i % 2 == 0) guest.Deliver(host);
			bool a = host.Game.Step(), b = guest.Game.Step();
			Require(a == b && a == (i < 8 || i >= 17), "Pause/resume or packet delay changed simulation cadence");
			if (a) { host.State++; guest.State++; }
			Require(host.Game.Turn == i + 1 && guest.Game.Turn == i + 1 && host.State == guest.State, "Peer drift");
		}
	}

	private static void ArchiveGames()
	{
		ulong[] owners = { 76561198000000001, 76561198000000002, 76561198000000003, 76561198000000004 };
		var setup = new CoopSetup(12, -10, sizeIndex: 3, populationIndex: 5, spawn: CoopSpawn.Balanced);
		for (int count = 1; count <= owners.Length; ++count)
		{
			var original = owners.Take(count).ToArray();
			var reordered = original.Reverse().ToArray();
			var info = new CoopSave.Info { Owners = original, Setup = setup, Turns = 123,
				Colors = 0x03040201, Day = 4, Hour = 16, Utc = new DateTime(2026, 1, count, 12, 0, 0, DateTimeKind.Utc) };
			var blank = CoopSave.Encode(info, new CoopCheckpoint(), new CoopJournal());
			var copy = CoopSave.Decode(blank, reordered);
			for (byte seat = 0; seat < count; ++seat)
			{
				byte link = copy.Seats.Link(seat);
				Require(reordered[link] == original[seat] && copy.Seats.Colony(link) == seat, "Steam reassigned a colony");
			}
			Require(copy.Header.Colors == info.Colors && copy.Header.Setup.SameMap(setup.WithRevision(42)), "Lost save settings");
			if (count == 2)
			{
				using var hash = SHA256.Create();
				void Sign(byte[] bytes) => hash.ComputeHash(bytes, 0, bytes.Length - 32).CopyTo(bytes, bytes.Length - 32);
				foreach (var (version, size) in new[] { ('1', CoopSetup.LegacyWireSize), ('2', CoopSetup.V2WireSize) })
				{
					var old = blank.Take(4 + size).Concat(blank.Skip(4 + CoopSetup.WireSize)).ToArray();
					old[3] = (byte)version;
					Sign(old);
					var legacy = CoopSave.Decode(old, reordered);
					var map = legacy.Header.Setup;
					Require(map.LegacyTerrain && map.LegacyRoutes && map.Distribution == CoopDistribution.Normal && !map.SameMap(setup) &&
						map.Seed == setup.Seed && map.Spawn == setup.Spawn && map.SizeIndex == setup.SizeIndex &&
						map.PopulationIndex == setup.PopulationIndex, "Old save used new terrain or lost its map rules");
					legacy.Header.Setup = map.WithRevision(14);
					var continued = CoopSave.Encode(legacy.Header, legacy.Proof, new CoopJournal(legacy));
					Require(continued[3] == '3' && continued[4 + CoopSetup.V2WireSize] == 0x80 &&
						CoopSave.Decode(continued, original).Header.Setup.SameMap(map), "Resaving changed legacy terrain");
				}
				// 1.1.4 to 1.1.6: current terrain, but one route search per infected.
				var separate = (byte[])blank.Clone();
				separate[4 + CoopSetup.V2WireSize] = 0;
				Sign(separate);
				var before = CoopSave.Decode(separate, reordered);
				var rules = before.Header.Setup;
				Require(!setup.LegacyRoutes && rules.LegacyRoutes && !rules.LegacyTerrain && !rules.SameMap(setup),
					"Save from 1.1.6 would replay with shared routes");
				before.Header.Setup = rules.WithRevision(15);
				Require(CoopSave.Decode(CoopSave.Encode(before.Header, before.Proof, new CoopJournal(before)), original)
					.Header.Setup.SameMap(rules), "Resaving changed legacy routes");
				var bad = (byte[])blank.Clone();
				foreach (byte flags in new byte[] { 3, 4, 0x20, 0x43, 0x81, 0x82 })
				{
					bad[4 + CoopSetup.V2WireSize] = flags;
					Sign(bad);
					Reject(() => CoopSave.Decode(bad, reordered));
				}
			}
			Reject(() => CoopSave.Decode(blank, reordered.Skip(1).ToArray()));
			Reject(() => CoopSave.Decode(blank, reordered.Concat(new ulong[] { 7 }).ToArray()));
			Reject(() => CoopSave.Decode(blank, reordered.Skip(1).Concat(new ulong[] { 9 }).ToArray()));
			if (count > 1) Reject(() => CoopSave.Decode(blank, Enumerable.Repeat(original[0], count).ToArray()));
			Reject(() => CoopSave.Decode(blank.Take(blank.Length - 1).ToArray(), original));
			blank[blank.Length / 2] ^= 4;
			Reject(() => CoopSave.Decode(blank, original));
		}

		var roster = owners.Take(2).ToArray();
		var reversed = roster.Reverse().ToArray();
		var seats = CoopSeats.Match(roster, reversed);
		var journal = new CoopJournal();
		var host = new Peer(0, seats: seats, journal: journal);
		var guest = new Peer(1, seats: seats);
		Open(host, guest);
		Require(!host.Game.Enqueue(new Order { Action = Kind.Trade, Target = 1, Value = 6 }) &&
			host.Game.Enqueue(new Order { Action = Kind.Trade, Target = 0, Value = 27, Slot = 2 }), "Trade used link instead of owner");
		host.Game.Enqueue(new Order { Action = Kind.Mayor, Slot = 1, Value = 1 });
		guest.Game.Enqueue(new Order { Action = Kind.Mayor, Slot = 2, Value = 0 });
		guest.Game.Enqueue(new Order { Action = Kind.Command, Value = 23, Actors = new ulong[] { 1, 15, 73 },
			Target = 28, Shift = true, Point = new PointF(23.5f, 42), Size = new SizeF(4, 2) });
		guest.Game.Enqueue(new Order { Action = Kind.Pause, Value = 1 });
		for (int i = 0; i < 4; ++i)
		{
			host.Game.Step(); guest.Game.Step();
			host.Deliver(guest); guest.Deliver(host);
			if (i < 3) Require(journal.History.Count == 0, "Unexecuted command entered save");
		}
		Require(host.Executed.SequenceEqual(new[] { 0, 23, 27, 1 }) && host.Senders.SequenceEqual(new byte[] { 0, 0, 1, 1 }) &&
			guest.State == host.State && host.Game.Paused, "Join order changed simulation authority");
		var path = Path.Combine(Path.GetTempPath(), "coop-" + Guid.NewGuid().ToString("N"));
		var large = new CoopSetup(12, -10, sizeIndex: 3, populationIndex: 5, spawn: CoopSpawn.Balanced, distribution: CoopDistribution.Fixed);
		var save = new CoopSave.Info { Setup = large, Owners = roster, Colors = 0x03020100, Turns = host.Game.Turn,
			Day = 3, Hour = 4, Utc = new DateTime(2026, 7, 1, 8, 0, 0, DateTimeKind.Utc) };
		try
		{
			var proof = new CoopCheckpoint { [CoopCheckpoint.Part.Health] = host.State };
			CoopSave.Store(path, save, proof, journal);
			save.Automatic = true;
			save.Utc = save.Utc.AddMinutes(1);
			CoopSave.Store(path, save, proof, journal);
			Require(CoopSave.Find(path, owners.Skip(1).Take(2).ToArray()).Count == 0 &&
				CoopSave.Find(path, roster.Take(1).ToArray()).Count == 0, "Foreign save shown to host");
			var matches = CoopSave.Find(path, reversed);
			Require(matches.Count == 2 && matches[0].Automatic && !matches[1].Automatic, "Recovery save replaced manual save");
			var loaded = CoopSave.Open(matches[0].Path, reversed);
			Require(loaded.Proof.Matches(proof), "Lost saved checkpoint");
			Require(loaded.Header.Setup.SameMap(large) && !loaded.Header.Setup.SameMap(setup), "Lost saved infected density");
			var resumed = new CoopJournal(loaded);
			var other = new Peer(0, seats: loaded.Seats, journal: resumed);
			using (var replay = new CoopSave.Playback(loaded))
				for (int turn = 0; turn < loaded.Header.Turns; ++turn) replay.Apply(turn, other.Game);
			Require(other.State == host.State && other.Game.Paused && !other.Game.CanIssueOrders &&
				other.Senders.SequenceEqual(host.Senders), "History changed colony, actors, pause or readiness");
			resumed.Append(1, 0, new[] { new Order { Action = Kind.Pause, Value = 0 }, new Order { Value = 67 } });
			save.Turns = resumed.TotalTurns(2);
			var again = CoopSave.Decode(CoopSave.Encode(save, proof, resumed), roster);
			var final = new Peer(0);
			using var playback = new CoopSave.Playback(again);
			for (int turn = 0; turn < again.Header.Turns; ++turn) playback.Apply(turn, final.Game);
			Require(final.Executed.SequenceEqual(new[] { 0, 23, 27, 1, 67 }) && !final.Game.Paused, "Saving again truncated or repeated history");
			resumed.Append(0, 1, new[] { new Order { Value = 99 } });
			Reject(() => CoopSave.Decode(CoopSave.Encode(save, proof, resumed), roster));
		}
		finally { if (Directory.Exists(path)) Directory.Delete(path, true); }
	}

	private static void Party(int count)
	{
		var peers = Enumerable.Range(0, count).Select(i => new Peer((byte)i, count)).ToArray();
		var last = peers[count - 1];
		foreach (var peer in peers.Take(count - 1))
		{
			Require(!peer.Game.Step(), "Opening advanced before the last player");
			peer.Deliver(peers);
		}
		foreach (var peer in peers)
			Require(!peer.Game.Step() && !peer.Game.CanIssueOrders, "Missing last readiness confirmation");
		var opening = last.Outgoing.Peek();
		Reject(() => peers[0].Receive(opening, 0));
		Reject(() => peers[0].Receive(opening, (byte)count));
		last.Deliver(peers);
		foreach (var peer in peers.Take(count - 1)) peer.Game.Step();
		foreach (var peer in peers.Reverse()) peer.Deliver(peers);
		foreach (var peer in peers)
		{
			Require(peer.Game.Step() && peer.Game.Turn == 1, "Did not release every seat");
			peer.Game.Enqueue(new Order { Action = Kind.Command, Value = 20 + peer.Seat });
			peer.Game.Enqueue(new Order { Action = Kind.Mayor, Slot = 1, Value = peer.Seat % 2 });
		}
		for (int t = 1; t <= 177; ++t)
		{
			if (t == 14) last.Game.Enqueue(new Order { Action = Kind.Pause, Value = 1 });
			if (t == 17) peers[1].Game.Enqueue(new Order { Action = Kind.Pause, Value = 0 });
			if (t == 100) last.State++;
			foreach (var peer in peers)
			{
				if (t == 5)
				{
					Require(peer.Executed.SequenceEqual(peers.SelectMany(p => new[] { 20 + p.Seat, p.Seat % 2 })),
						"Order arrival changed simultaneous mayor choices");
					Require(peer.Senders.SequenceEqual(peers.SelectMany(p => new[] { p.Seat, p.Seat })),
						"Colony order was not stable");
				}
				Require(peer.Game.Step() == (t < 17 || t >= 20) && peer.Game.Turn == t + 1, "Party pause or clock drift");
			}
			foreach (var peer in peers.Reverse())
				if (peer != last || t % 3 == 0) peer.Deliver(peers);
		}
		foreach (var peer in peers)
		{
			Require(peer.Game.DesyncTurn == 180 && peer.Game.DesyncReport().Contains("* Health"), "Missed a divergent last seat");
			Reject(() => peer.Game.Step());
		}
	}

	private static void RelayedParty(int count)
	{
		const int prefix = 14, turns = 225;
		var peers = Enumerable.Range(0, count).Select(i => new Peer((byte)i, count)).ToArray();
		int sent = 0, idle = 0;
		bool Send(byte target, byte[] packet, int size)
		{
			int length = size - prefix;
			var recipient = peers[target].Game;
			if (sent == 0)
			{
				Require(target == count - 1, "Relay waited for a guest's own opening proof");
				Reject(() => recipient.ReceiveBundle(packet, prefix, length - 1));
				Reject(() => peers[0].Game.ReceiveBundle(packet, prefix, length));
				var extra = new byte[size + 1];
				Array.Copy(packet, extra, size);
				Reject(() => recipient.ReceiveBundle(extra, prefix, length + 1));
				extra[prefix] = extra[prefix + 1] = 255;
				Reject(() => recipient.ReceiveBundle(extra, prefix, length));
			}
			recipient.ReceiveBundle(packet, prefix, length);
			if (length == CoopLockstep.HeaderSize) idle++;
			if (sent == 0) Reject(() => recipient.ReceiveBundle(packet, prefix, length));
			sent++;
			return true;
		}
		var relay = new CoopRelay(count, prefix, Send);
		void Deliver(Peer peer)
		{
			while (peer.Outgoing.Count > 0)
			{
				var frame = peer.Outgoing.Dequeue();
				if (peer.Seat != 0) peers[0].Receive(frame, peer.Seat);
				Require(relay.Accept(peer.Seat, frame, 0, frame.Length), "Relay send failed");
				Array.Clear(frame, 0, frame.Length); // Steam's read buffer is immediately reused.
			}
		}
		foreach (var peer in peers) Require(!peer.Game.Step(), "Played before proof exchange");
		for (int i = 0; i < count - 1; i++) Deliver(peers[i]);
		Require(sent == 1, "Slow guest was forced to wait for an unnecessary round trip");
		Deliver(peers[count - 1]);
		foreach (var peer in peers) Require(!peer.Game.Step(), "Played before acknowledgement");
		foreach (var peer in peers.Reverse()) Deliver(peer);
		foreach (var peer in peers) Require(peer.Game.Step(), "Opening stalled");
		for (int t = 1; t <= turns; t++)
		{
			foreach (var peer in peers)
			{
				if (t == 87)
				{
					// Maximum size input, including a turn-90 checkpoint, from every seat.
					var ids = Enumerable.Range(1, 4096).Select(i => (ulong)i).ToArray();
					Require(peer.Game.Enqueue(new Order { Action = Kind.Command, Value = t, Actors = ids }), "Actor limit");
					for (int n = 1; n < 128; n++)
						Require(peer.Game.Enqueue(new Order { Action = Kind.Command, Value = n }), "Order limit");
				}
				else if ((t + peer.Seat) % 13 == 0)
					peer.Game.Enqueue(new Order { Action = Kind.Command, Value = t * 10 + peer.Seat });
				if (peer.Seat == 1 && (t == 35 || t == 38))
					peer.Game.Enqueue(new Order { Action = Kind.Pause, Value = t == 35 ? 1 : 0 });
				Require(peer.Game.Step() == (t < 38 || t >= 41) && peer.Game.Turn == t + 1, "Bundled tick stalled or pause drifted");
				Require(peer.State == peers[0].State && !peer.Game.Desynced, "Corrupt bundled order/checkpoint");
			}
			// Rotate the first arrival and hold the final sender for two turns.
			for (int i = 0; i < count; i++)
			{
				var peer = peers[(i + t) % count];
				if (peer.Seat != count - 1 || t % 3 == 0) Deliver(peer);
			}
		}
		Require(sent == (turns + 4) * (count - 1) && idle > 0, "Duplicate relay or uncompressed idle turn");
		Require(peers[0].Executed.Count > 128 * count &&
			peers.All(p => p.Senders.SequenceEqual(peers[0].Senders)), "Relay lost orders or changed ownership");
		Console.WriteLine($"PASS: {count} seats, {turns + 4} sealed turns, {sent} host sends ({idle} compact), delayed guest, pause, max orders and checkpoints");
	}

	private static void NetworkDeadlines()
	{
		long second = System.Diagnostics.Stopwatch.Frequency;
		long ms = second / 1000;
		var clock = new DXGame.NetworkClock();
		clock.SignalInput();
		clock.Accumulate(32 * ms);
		Require(clock.Budget < second, "Early input accelerated the simulation");
		clock.Accumulate(34 * ms);
		clock.Budget -= second;
		clock.Complete(DXGame.NetworkStepResult.AwaitInput);
		clock.Accumulate(35 * ms);
		Require(clock.Waiting && clock.Budget < second, "Busy retry without fresh input");
		clock.SignalInput();
		clock.SignalInput();
		clock.Accumulate(36 * ms);
		Require(clock.Budget == 36 * ms * DXGame.IAUpdatesPerSecond, "Late input lost a tick or double credited");
		clock.Budget -= second;
		clock.Complete(DXGame.NetworkStepResult.Advance);
		clock.Accumulate(67 * ms);
		Require(clock.Budget >= second && clock.Budget < 2 * second, "Fractional phase changed");
		clock.Budget -= second;
		clock.Complete(DXGame.NetworkStepResult.Hold);
		clock.SignalInput();
		clock.Accumulate(68 * ms);
		Require(clock.Waiting && clock.Budget < second, "Input accelerated a shared pause");
		clock.Accumulate(10 * second);
		Require(clock.Budget == second, "Timeout polling stopped or catch-up burst after a long pause");
		clock.Budget -= second;
		clock.Complete(DXGame.NetworkStepResult.AwaitInput);
		clock.SignalInput();
		clock.Accumulate(20 * second);
		Require(clock.Budget == second, "Remote stall produced simulation debt");
	}

	private static void TradeFrames()
	{
		var host = new Peer(0);
		var guest = new Peer(1);
		Open(host, guest);
		Require(!host.Game.Enqueue(new Order { Action = Kind.Trade, Target = 0, Value = 3 }) &&
			!host.Game.Enqueue(new Order { Action = Kind.Trade, Target = 1, Value = 1 }) &&
			!host.Game.Enqueue(new Order { Action = Kind.Trade, Target = 1, Value = 3, Slot = 5 }),
			"Queued a self-deal, empty delivery or unknown resource");
		for (byte resource = 0; resource < 5; resource++)
			Require(host.Game.Enqueue(new Order { Action = Kind.Trade, Target = 1, Value = 11 + resource, Slot = resource }),
				"Valid trade was rejected");
		host.Game.Step();
		guest.Game.Step();
		var valid = host.Outgoing.Peek();
		void Corrupt(int field, params byte[] bytes)
		{
			var bad = (byte[])valid.Clone();
			bytes.CopyTo(bad, CoopLockstep.HeaderSize + field);
			Reject(() => guest.Receive(bad));
		}
		Corrupt(0, 255);
		Corrupt(1, BitConverter.GetBytes(-1));
		Corrupt(1, BitConverter.GetBytes(1));
		Corrupt(1, BitConverter.GetBytes(int.MaxValue));
		Corrupt(5, 5);
		Corrupt(6, 1);
		Corrupt(7, 0);
		Corrupt(7, 2);
		Corrupt(7, BitConverter.GetBytes(257UL)); // must not narrow before validation
		Corrupt(39, 1);
		host.Deliver(guest);
		guest.Deliver(host);
		for (int i = 0; i < 3; i++)
		{
			host.Game.Step();
			guest.Game.Step();
			host.Deliver(guest);
			guest.Deliver(host);
		}
		Require(guest.Executed.SequenceEqual(Enumerable.Range(11, 5)) && guest.State == host.State &&
			guest.Senders.All(seat => seat == 0), "Trade field or owner changed during playback");
	}

	private static void FirstCheckpoint(bool delayed)
	{
		var host = new Peer(0);
		var guest = new Peer(1);
		Open(host, guest);
		for (int turn = 1; turn < 87; ++turn)
		{
			if (turn == 10) guest.State ^= 1;
			host.Game.Step();
			host.Deliver(guest);
			guest.Game.Step();
			guest.Deliver(host);
		}
		host.Game.Enqueue(new Order { Action = Kind.Command, Value = 19 });
		// Hold both proofs in flight. Exercise a close during the input lead
		// as well as a close just as turn 90 becomes playable.
		int stop = delayed ? 90 : 88;
		for (int turn = 87; turn < stop; ++turn)
			Require(host.Game.Step() && guest.Game.Step(), "Failed to consume previously sealed turns");
		host.Deliver(guest);
		guest.Deliver(host);
		foreach (var peer in new[] { host, guest })
		{
			peer.SendClosed = true;
			Require(peer.Game.IsCurrentCheckpoint(90) && !peer.Game.IsCurrentCheckpoint(0) &&
				!peer.Game.IsCurrentCheckpoint(89) && !peer.Game.IsCurrentCheckpoint(180), "Accepted a stale or invalid mismatch notice");
			Require(peer.Game.DesyncTurn == 90, "Did not recognize a conflicting proof before disconnect");
			Reject(() => peer.Game.Step());
			Require(peer.Game.Turn == stop && peer.Executed.Count == 0, "Advanced after a conflicting checkpoint");
			string report = peer.Game.DesyncReport();
			Require(report.Contains("sampled after 87 input turns") && report.Contains("* Health: 0000000000000000 / 0000000000000001") &&
				!report.Contains("* Economy"), "Could not distinguish health from economy or inverted the seats");
		}
	}

	private static void Faults()
	{
		var host = new Peer(0);
		var guest = new Peer(1);
		host.Game.Step();
		byte[] packet = host.Outgoing.Dequeue();
		Reject(() => new Peer(1, seed: 42).Receive(packet));
		Reject(() => new Peer(0, 0));
		Reject(() => new Peer(1, 1));
		Reject(() => new Peer(0, 5));
		Reject(() => new Peer(4, 4));
		byte[] future = (byte[])packet.Clone();
		future[2 * sizeof(int)] = 1;
		Reject(() => guest.Receive(future));
		Reject(() => guest.Receive(packet.Take(CoopLockstep.HeaderSize + CoopCheckpoint.Size - 1).ToArray()));
		Reject(() => guest.Receive(packet.Take(packet.Length - 1).ToArray()));
		Reject(() => guest.Receive(packet.Concat(new byte[] { 0 }).ToArray()));
		guest.Receive(packet);
		Reject(() => guest.Receive(packet));
		guest.State = 42;
		Reject(() => guest.Game.Step());
		Require(guest.Executed.Count == 0, "Executed an order after detecting a desync");
		guest.Deliver(host);
		Require(host.Game.DesyncTurn == 0 && host.Game.DesyncReport() == guest.Game.DesyncReport(),
			"Peer with the first proof did not receive both sides of the opening mismatch");
		var invalid = new Peer(0);
		var receiver = new Peer(1);
		Open(invalid, receiver);
		invalid.Game.Enqueue(new Order { Action = Kind.Command, Actors = new ulong[] { 7, 11 } });
		invalid.Game.Step();
		byte[] valid = invalid.Outgoing.Dequeue();
		// A valid command is still illegal in the opening window.
		byte[] early = packet.Take(packet.Length - sizeof(ushort)).Concat(valid.Skip(CoopLockstep.HeaderSize - sizeof(ushort))).ToArray();
		Reject(() => new Peer(1).Receive(early));
		receiver.Receive(valid);
		invalid.Game.Enqueue(new Order { Action = Kind.Command, Point = new PointF(float.NaN, 1) });
		invalid.Game.Step();
		Reject(() => receiver.Receive(invalid.Outgoing.Peek()));
	}

	private static ulong[] Sequence(int seed, int visualDraws)
	{
		DXSimulationRandom.Reset(seed);
		DXSimulationRandom.Enter();
		try
		{
			ulong id = DXGuid.NewSimulationId();
			for (int i = 0; i < visualDraws; ++i) DXRandom.Local.Next();
			using (DXSimulationRandom.Presentation())
			{
				for (int i = 0; i < visualDraws; i++) { DXRandom.Global.Next(); DXGuid.NewSimulationId(); }
			}
			return new[] { id, DXGuid.NewSimulationId(), DXRandom.Global.NextULong(), new DXRandom().NextULong(), DXHelper_Random.Random.NextULong() };
		}
		finally { DXSimulationRandom.Exit(); }
	}

	[DllImport("msvcrt.dll", CallingConvention = CallingConvention.Cdecl)]
	private static extern uint _controlfp(uint value, uint mask);

	private static void MathScope()
	{
		const uint mask = 0x03000300, altered = 0x01000100;
		uint original = _controlfp(0, 0);
		try
		{
			_controlfp(altered, mask);
			Require((_controlfp(0, 0) & mask) == altered, "Test could not set directed rounding and flush mode");
			DXSimulationRandom.Reset(123);
			DXSimulationRandom.Enter();
			try
			{
				DXSimulationRandom.Enter();
				DXSimulationRandom.Exit();
				Require((_controlfp(0, 0) & mask) == 0, "Nested simulation inherited nonstandard rounding");
			}
			finally { DXSimulationRandom.Exit(); }
			Require((_controlfp(0, 0) & mask) == altered, "Simulation leaked math state into rendering");
		}
		finally { _controlfp(original, mask); }
	}

	private static ulong[] FirstSpawn(int extraObjects)
	{
		const int seed = 1636952454;
		DXSimulationRandom.Reset(seed);
		DXSimulationRandom.Enter();
		try
		{
			ulong mapId = DXGuid.NewSimulationId();
			for (int i = 0; i < extraObjects; i++) { DXGuid.NewSimulationId(); DXRandom.Global.Next(); }
			DXSimulationRandom.BeginGameplay(seed);
			ulong runtimeId = DXGuid.NewSimulationId();
			Require(runtimeId > mapId + (uint)extraObjects, "Runtime spawn reused a loaded map ID");
			ulong initial = DXRandom.Global.StateFingerprint();
			Require(initial == DXRandom.Global.StateFingerprint(), "Checkpoint advanced the world RNG");
			ulong draw = DXRandom.Global.NextULong();
			Require(initial != DXRandom.Global.StateFingerprint(), "Checkpoint missed RNG advancement");
			return new[] { runtimeId, draw, initial };
		}
		finally { DXSimulationRandom.Exit(); }
	}

	private static void PartyPerformance()
	{
		int[] scores = { 2000, 1900, 1800, 1700 };
		for (int count = 1; count <= CoopSetup.MaxPlayers; ++count)
		{
			Require(CoopPerformance.Usable(2000, count, true) == 2000 - 160 * (count - 1) &&
				CoopPerformance.Usable(2000, count, false) == 2000, "Host allowance applied to the wrong PC");
			var pick = CoopPerformance.Recommend(scores, count, out int tested, out byte limiting);
			Require(pick.HasValue && tested == count && limiting == 0, "Host overhead did not affect limiting PC");
		}
		var hosted = CoopPerformance.Recommend(scores, 4, out _, out _).Value;
		scores[0] = 3000;
		var faster = CoopPerformance.Recommend(scores, 4, out _, out byte guest).Value;
		Require(guest == 3 && CoopPerformance.Demand(hosted.Size, hosted.Population, hosted.Distribution) <
			CoopPerformance.Demand(faster.Size, faster.Population, faster.Distribution),
			"Recommendations ignored a stronger host or a slower guest");
		Require(hosted.Size > 0 && hosted.Distribution == CoopDistribution.Fixed &&
			faster.Size >= hosted.Size && faster.Distribution == CoopDistribution.Balanced &&
			CoopSetup.Population[hosted.Population] == 100 && faster.Population == hosted.Population,
			"Benchmark sacrificed map size or difficulty instead of adjusting density");
		foreach (int missing in new[] { 0, CoopPerformance.Testing })
		{
			scores[3] = missing;
			Require(!CoopPerformance.Recommend(scores, 4, out int tested, out _).HasValue && tested == 3 &&
				CoopPerformance.Recommend(scores, 3, out _, out _).HasValue, "Missing or departed seat counted incorrectly");
		}
		foreach (CoopDistribution distribution in Enum.GetValues(typeof(CoopDistribution)))
		for (int size = 0; size < CoopSetup.Sizes.Length; ++size)
		for (int population = 0; population < CoopSetup.Population.Length; ++population)
		{
			int cost = CoopPerformance.Demand(size, population, distribution);
			Require((size == 0 || cost > CoopPerformance.Demand(size - 1, population, distribution)) &&
				(population == 0 || cost > CoopPerformance.Demand(size, population - 1, distribution)), "Heavier settings lowered CPU estimate");
		}
		Require(CoopPerformance.Demand(3, 3, CoopDistribution.Normal) == 400 &&
			CoopPerformance.Demand(3, 3, CoopDistribution.Balanced) == 250 &&
			CoopPerformance.Demand(3, 3, CoopDistribution.Fixed) == 175, "Density scaled terrain cost or ignored infected count");
		Require(CoopPerformance.Load(CoopPerformance.Demand(3, 5, CoopDistribution.Normal)) == "Extreme" &&
			CoopPerformance.Load(CoopPerformance.Demand(0, 1, CoopDistribution.Normal)) == "Light", "Laptop and extreme settings not distinguished");
	}

	private static void PlacementPaths()
	{
		var cells = new uint[16, 16];
		for (int y = 1; y < 12; y++) cells[7, y] = 1;
		var finder = DXWorldGrid.CreatePathFinder(cells);
		var start = new Point(4, 6);
		var goal = new Point(9, 6);
		var route = finder.FindPath(start, goal, 1u).Select(n => new Point(n.X, n.Y)).ToArray();
		Require(route[0] == goal && route.Last() == start && route.Any(p => p.Y == 0 || p.Y >= 12), "Blocked path crossed wall");
		for (int frame = 0; frame < 512; frame++)
		{
			// The other player's cursor may perform any number of unrelated probes.
			finder.FindPath(new Point(1 + frame % 6, 2), new Point(4, 7), 1u);
			var actual = finder.FindPath(start, goal, 1u);
			Require(actual != null && actual.Select(n => new Point(n.X, n.Y)).SequenceEqual(route),
				"Preview count changed a simulation route at frame " + frame);
		}
	}
 
	private static void CameraEdges()
	{
		// Compare against a full-map projection, including the cells that
		// must be cleared after jumping or zooming to an unrelated area.
		foreach (int size in new[] { 64, 17 })
		{
			DXWorldGrid.Create(size, usePathFinding: false);
			foreach (var area in new[] {
				new RectangleF(-20, -15, 110, 105), new RectangleF(7.25f, 8.75f, 29, 16),
				new RectangleF(50, 38, 12, 7), new RectangleF(-90, -80, 8, 8),
				new RectangleF(125, 130, 40, 25), new RectangleF(4, 3, 12.5f, 7.5f) })
			foreach (int margin in new[] { 5, 0, 2 })
			{
				DXWorldGrid.UpdateVisibleCells(area, margin);
				Point top = Point.Round(DXWorldGrid.WorldPointFromScenePoint(area.Left, area.Top));
				Point bottom = Point.Round(DXWorldGrid.WorldPointFromScenePoint(area.Right, area.Bottom));
				Point left = Point.Round(DXWorldGrid.WorldPointFromScenePoint(area.Left, area.Bottom));
				Point right = Point.Round(DXWorldGrid.WorldPointFromScenePoint(area.Right, area.Top));
				int pad = 2 * margin;
				for (int x = 0; x < size; x++)
				for (int y = 0; y < size; y++)
				{
					bool inside = x >= top.X - pad && x <= bottom.X + pad && y >= right.Y - pad && y <= left.Y + pad &&
						x + y >= top.X + top.Y - pad && x + y <= bottom.X + bottom.Y + pad &&
						y - x <= top.Y - top.X + pad && x - y <= bottom.X - bottom.Y + pad;
					Require(DXWorldGrid.VisibleCells[x, y] == inside, "Camera retained or dropped a map cell");
				}
			}
			DXWorldGrid.Clear();
		}
	}

	private static void WorkerRanges()
	{
		foreach (int size in new[] { 0, 1, 31, 32, 64, 199, 200, 401, 8191 })
		{
			int[] hits = new int[size];
			void Visit(int i) => System.Threading.Interlocked.Increment(ref hits[i - 37]);
			void Range(int start, int end)
			{
				Require(start < end, "Empty job");
				for (int i = start; i < end; i++) Visit(i);
			}
			DXHelper_Task.For(37, 37 + size, Visit, maxCores: 1);
			DXHelper_Task.For(37, 37 + size, Range, maxCores: 2);
			DXHelper_Task.For(37, 37 + size, (a, b, worker) =>
			{
				Require(worker < DXHelper_Task.NCores, "Invalid scene partition");
				Range(a, b);
			}, 200);
			Require(hits.All(value => value == 3), "Missing or duplicated scene objects");
		}
		DXSimulationRandom.Reset(123);
		DXSimulationRandom.Enter();
		try
		{
			int expected = 37;
			DXHelper_Task.For(37, 8192, index => Require(index == expected++, "Simulation reordered"));
			Require(expected == 8192, "Incomplete simulation");
		}
		finally { DXSimulationRandom.Exit(); }
	}

	public static void Main()
	{
		foreach (ZX.ZXMapThemeType theme in Enum.GetValues(typeof(ZX.ZXMapThemeType)))
		foreach (CoopSpawn spawn in Enum.GetValues(typeof(CoopSpawn)))
		foreach (CoopDistribution distribution in Enum.GetValues(typeof(CoopDistribution)))
		{
			if (theme == ZX.ZXMapThemeType.None) continue;
			var setup = new CoopSetup(37, -205584875, theme, 3, 0, 5, spawn, distribution: distribution);
			byte[] wire = setup.Encode();
			var peer = CoopSetup.Decode(wire, 0, wire.Length);
			Require(peer.Theme == theme && peer.Spawn == spawn && peer.Seed == -205584875 && peer.Revision == 37 &&
				CoopSetup.Sizes[peer.SizeIndex] == 512 && CoopSetup.Days[peer.DaysIndex] == 150 &&
				CoopSetup.Population[peer.PopulationIndex] == 150 && peer.Distribution == distribution &&
				!peer.LegacyTerrain && !peer.LegacyRoutes && peer.SameMap(setup.WithRevision(38)), "Staged map changed on receipt");
			Reject(() => CoopSetup.Decode(wire, 0, CoopSetup.V2WireSize - 1));
			if (distribution != CoopDistribution.Normal)
			{
				wire[9] = 0;
				Reject(() => CoopSetup.Decode(wire, 0, wire.Length));
				continue;
			}
			for (int i = 8; i < wire.Length; ++i)
			{
				byte[] invalid = (byte[])wire.Clone();
				invalid[i] = 255;
				Reject(() => CoopSetup.Decode(invalid, 0, invalid.Length));
			}
		}
		PartyPerformance();
		Console.WriteLine("PASS: density-aware CPU estimates and suggestions, host reserve, guest bottleneck and partial scores");
		CoopWorkshopChecks.Run();
		Console.WriteLine("PASS: staged biomes, spawn types, settings, signed seed, Workshop identity, UTF-8 and malformed setups");
		DelayChecks();
		Console.WriteLine("PASS: bounded adaptive 2–4 player delay, relay path, jitter, growth, draining and malformed host delay");
		RepairChecks();
		Console.WriteLine("PASS: repair guards, new proof barrier, no speculative orders, preserved pause and legacy/continued saves");
		ArchiveGames();
		Console.WriteLine("PASS: 1–4 Steam owners, host changes, TCS1–3 terrain and density, save filter, corrupt inputs and continued orders");
		CameraEdges();
		Console.WriteLine("PASS: camera pan, teleport, out-of-map bounds, changing margin and grid resize");
		WorkerRanges();
		Console.WriteLine("PASS: scene partitions, single-worker ranges and deterministic iteration");
		MathScope();
		Require(FirstSpawn(0).SequenceEqual(FirstSpawn(1737)), "Loading changed runtime spawn IDs or RNG");
		Console.WriteLine("PASS: native rounding isolation, runtime spawn IDs and random state after asymmetric loading");
		PlacementPaths();
		Console.WriteLine("PASS: unchanged route after 512 interleaved cursor probes");
		Solo();
		Console.WriteLine("PASS: solo opening, orders, pause/resume, no guest waits, transfers, packets or peer hashes");
		Pair();
		Console.WriteLine("PASS: delayed loading, early order rejection, sealed mayor and Workshop choices, malformed input rejection");
		TradeFrames();
		Console.WriteLine("PASS: sealed trade authority, target width, amount, resource and payload rejection");
		NetworkDeadlines();
		Console.WriteLine("PASS: late input retries immediately, preserves fractional timing, no extra paused or catch-up ticks");
		RelayedParty(3);
		RelayedParty(4);
		Party(3);
		Party(4);
		Console.WriteLine("PASS: 3/4-seat late start, seat authority, playback order, shared pause and last-seat divergence");
		FirstCheckpoint(delayed: false);
		FirstCheckpoint(delayed: true);
		Console.WriteLine("PASS: turn-90 divergence wins over a simultaneous transport close; orders remain sealed");
		Faults();
		Require(Sequence(7, 0).SequenceEqual(Sequence(7, 100)), "Presentation changed simulation RNG or IDs");
		Require(!Sequence(7, 0).SequenceEqual(Sequence(8, 0)), "Seed had no effect");
		Console.WriteLine("PASS: 600 turns, asymmetric delivery, pause/resume, authority, packet rejection, divergence, RNG and IDs");
	}
}
