using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;

// Every seat seals input even while paused. Playback is always in colony order,
// never transport arrival order. There are no speculative or timeout inputs.
internal sealed class CoopLockstep
{
	internal enum Kind : byte { Command, Context, Cancel, RepairAll, Pause, Mayor, Trade, WorkshopChoice }

	internal sealed class Order
	{
		internal Kind Action;
		internal int Value;
		internal byte Slot;
		internal bool Shift;
		internal ulong Target;
		internal PointF Point, Origin;
		internal SizeF Size;
		internal ulong[] Actors = Array.Empty<ulong>();
	}

	internal const int OpeningLead = 4, MinLead = 2, MaxLead = 12;
	private const int CheckpointInterval = 90, MaxOrders = 128, MaxActors = 4096;
	private const int Magic = 0x35424154; // TAB5
	internal const int HeaderSize = 3 * sizeof(int) + sizeof(ushort);
	internal const int WindowSize = 2 * MaxLead;
	internal const int MaxFrameSize = HeaderSize + CoopCheckpoint.Size + 1 + MaxOrders * 41 + MaxActors * 8;
	private readonly byte local;
	private readonly CoopSeats seats;
	private readonly CoopJournal journal;
	private readonly int seed;
	// The sender consumes bytes synchronously. Queued transports must take a copy.
	private readonly byte[] idle = new byte[HeaderSize];
	private readonly Func<byte[], bool> send;
	private readonly Action<byte, Order> apply;
	private readonly Func<CoopCheckpoint> capture;
	private readonly Queue<Order[]>[] inputs;
	private readonly CoopCheckpoint[] proofs;
	private readonly List<Order> pending = new List<Order>();
	private int turn, actors, mismatch, turnOffset, sampled;
	private int nextLead = OpeningLead;
	internal int SuggestedLead { get; set; } = OpeningLead;
	internal int Lead { get; private set; } = OpeningLead;
	internal int ElapsedTurns => turnOffset + turn;
	internal int MissingLink
	{
		get
		{
			int depth = turn == 0 ? OpeningLead : 1;
			for (int i = 0; i < inputs.Length; i++)
				if (i != local && inputs[i].Count < depth) return i;
			return -1;
		}
	}
	internal int PlayerCount => inputs.Length;
	internal bool Paused { get; private set; }
	internal int Turn => turn;
	internal int Seed => seed;
	internal int DesyncTurn { get; private set; } = -1;
	internal bool Desynced => DesyncTurn >= 0;
	internal bool CanIssueOrders => turn > 0 && !Desynced;
#if COLONY_CHECK
	internal bool WaitingOnFrame => PlayerCount > 1 && CanIssueOrders && !Sealed(1);
#endif

	internal bool IsCurrentCheckpoint(int number) => number >= 0 && number % CheckpointInterval == 0 &&
		Math.Abs((long)number - turn) <= MaxLead;

	internal static string DesyncReason(int number) => "Colony states differ at turn " + number + ". All players stopped to prevent further drift.";

	internal CoopLockstep(int seed, int playerCount, byte local, Func<byte[], bool> send, Action<byte, Order> apply,
		Func<CoopCheckpoint> capture, CoopSeats seats = null, CoopJournal journal = null)
	{
		if (playerCount < 1 || playerCount > CoopSetup.MaxPlayers || local >= playerCount)
			throw new InvalidDataException("Invalid colony roster.");
		this.seed = seed;
		this.local = local;
		this.seats = seats ?? CoopSeats.Identity;
		this.journal = journal;
		inputs = new Queue<Order[]>[playerCount];
		proofs = new CoopCheckpoint[playerCount];
		for (int i = 0; i < playerCount; i++) inputs[i] = new Queue<Order[]>(WindowSize);
		for (int i = 0; i < sizeof(int); i++)
		{
			idle[i] = (byte)(Magic >> (8 * i));
			idle[4 + i] = (byte)(seed >> (8 * i));
		}
		this.send = send;
		this.apply = apply;
		this.capture = capture;
	}

	// Only a verified freeze can open a second window. Keep the committed
	// world, pauses and journal position, never carry speculative input over.
	internal void Reopen()
	{
		turnOffset += turn;
		turn = actors = mismatch = sampled = 0;
		Lead = nextLead = SuggestedLead = OpeningLead;
		DesyncTurn = -1;
		foreach (var queue in inputs) queue.Clear();
		pending.Clear();
		Array.Clear(proofs, 0, proofs.Length);
	}

	// A trade carries the recipient in Target, resource in Slot and gross
	// amount in Value. There is no sender field. Even the initial uncapped
	// economy stores at most 200,000 resources or 40 times that much gold.
	private static bool ValidTrade(byte sender, Order order, int players) =>
		order.Target < (ulong)players && order.Target != sender && order.Slot <= 4 &&
		order.Value >= 2 && order.Value <= (order.Slot == 0 ? 8_000_000 : 200_000) &&
		!order.Shift && order.Point.IsEmpty && order.Origin.IsEmpty && order.Size.IsEmpty;

	// A mayor order contains only an election tier and the choice within it.
	// Its owner comes from the authenticated link (or saved colony record).
	private static bool ValidMayor(Order order) =>
		order.Slot is >= 1 and <= 4 && (uint)order.Value <= 1 && order.Target == 0 &&
		!order.Shift && order.Point.IsEmpty && order.Origin.IsEmpty && order.Size.IsEmpty;

	private static bool ValidWorkshopChoice(Order order) =>
		order.Value > 0 && order.Target == 0 && !order.Shift &&
		order.Point.IsEmpty && order.Origin.IsEmpty && order.Size.IsEmpty;

	internal bool Enqueue(Order order)
	{
		if (!CanIssueOrders || pending.Count >= MaxOrders || actors + order.Actors.Length > MaxActors) return false;
		if (order.Action == Kind.Mayor && (order.Actors.Length != 0 || !ValidMayor(order))) return false;
		if (order.Action == Kind.WorkshopChoice && (order.Actors.Length != 0 || !ValidWorkshopChoice(order))) return false;
		if (order.Action == Kind.Trade && (order.Actors.Length != 0 || !ValidTrade(seats.Colony(local), order, PlayerCount))) return false;
		actors += order.Actors.Length;
		pending.Add(order);
		return true;
	}

	internal bool Step()
	{
		if (Desynced) throw new InvalidDataException(DesyncReason(DesyncTurn));
		// Frame zero proves the map is loaded. Frames 1..Lead-1 acknowledge
		// *all* opening proofs, so a late fourth player can't miss an order.
		var ours = inputs[local];
		int lead = PlayerCount == 1 ? 1 : Lead;
		while (ours.Count < lead)
		{
			int number = turn + ours.Count;
			if (turn == 0 && number == 1 && !Sealed(1)) return false;
			var orders = pending.Count == 0 ? Array.Empty<Order>() : pending.ToArray();
			// Solo uses the same ordered tick and pause rules, with no remote
			// input delay, world hashes, serialization or transport traffic.
			if (PlayerCount > 1)
			{
				CoopCheckpoint proof = null;
				if (number % CheckpointInterval == 0)
				{
					sampled = turn;
					proof = capture();
					if (local == 0 && number != 0)
						nextLead = Math.Max(MinLead, Math.Min(MaxLead, SuggestedLead));
					CheckAgreement(number, local, proof);
				}
				// Send a conflicting proof too, so the other seats can diagnose it.
				bool sent = send(Encode(number, orders, proof));
				if (Desynced) throw new InvalidDataException(DesyncReason(DesyncTurn));
				if (!sent) throw new IOException("Steam could not send input.");
			}
			pending.Clear();
			actors = 0;
			ours.Enqueue(orders);
		}
		if (!Sealed(turn == 0 ? lead : 1)) return false;
		for (byte seat = 0; seat < inputs.Length; seat++)
		{
			var orders = inputs[seats.Link(seat)].Dequeue();
			if (orders.Length == 0) continue;
			ApplyOrders(seat, orders);
			// Commit only sealed input. Neither the local pending list nor the
			// transport's future window belongs to a save at this boundary.
			journal?.Append(ElapsedTurns, seat, orders);
		}
		// Only change the send horizon AFTER consuming the same authenticated
		// host checkpoint. Faster senders can fill the new window immediately;
		// shrinking it drains already sent turns without dropping or retiming them.
		if (turn % CheckpointInterval == 0) Lead = nextLead;
		turn++;
		return !Paused;
	}

	internal void ApplyOrders(byte seat, Order[] orders)
	{
		foreach (Order order in orders)
		{
			if (order.Action == Kind.Pause) Paused = order.Value != 0;
			else apply(seat, order);
		}
	}

	private bool Sealed(int depth)
	{
		foreach (var queue in inputs)
			if (queue.Count < depth) return false;
		return true;
	}

	// The bounded window is shorter than the checkpoint interval. Compare each
	// arriving proof immediately, including peers that arrived before our own.
	private void CheckAgreement(int number, byte seat, CoopCheckpoint proof)
	{
		proofs[seat] = proof;
		if (proofs[local] == null) return;
		bool complete = true;
		for (int i = 0; i < proofs.Length; i++)
		{
			if (proofs[i] == null) complete = false;
			else if (i != local && !proofs[local].Matches(proofs[i]))
			{
				mismatch = i;
				DesyncTurn = number;
				return;
			}
		}
		if (!complete) return;
		if (local == 0 && number != 0 && journal != null) journal.Verified = proofs[local];
		Array.Clear(proofs, 0, proofs.Length);
	}

	internal string DesyncReport()
	{
		string title = $"Checkpoint {DesyncTurn}, sampled after {sampled} input turns.\n";
		int a = Math.Min(local, mismatch), b = Math.Max(local, mismatch);
		return title + proofs[a].Compare(proofs[b], seats.Colony((byte)a), seats.Colony((byte)b));
	}

	private byte[] Encode(int number, Order[] orders, CoopCheckpoint proof)
	{
		// Most ticks have no inputs. Avoid a stream and writer for a 14-byte frame.
		if (proof == null && orders.Length == 0)
		{
			for (int i = 0; i < sizeof(int); i++) idle[8 + i] = (byte)(number >> (8 * i));
			return idle;
		}
		bool announce = proof != null && local == 0 && number != 0;
		int proofSize = proof == null ? 0 : CoopCheckpoint.Size + (announce ? 1 : 0);
		using var stream = new MemoryStream(HeaderSize + proofSize + 41 * orders.Length + 8 * actors);
		using var writer = new BinaryWriter(stream);
		writer.Write(Magic);
		writer.Write(seed);
		writer.Write(number);
		proof?.Write(writer);
		if (announce) writer.Write((byte)nextLead);
		WriteOrders(writer, orders);
		return stream.GetBuffer();
	}

	internal static void WriteOrders(BinaryWriter writer, Order[] orders)
	{
		writer.Write((ushort)orders.Length);
		foreach (Order order in orders)
		{
			writer.Write((byte)order.Action);
			writer.Write(order.Value);
			writer.Write(order.Slot);
			writer.Write(order.Shift);
			writer.Write(order.Target);
			writer.Write(order.Point.X); writer.Write(order.Point.Y);
			writer.Write(order.Origin.X); writer.Write(order.Origin.Y);
			writer.Write(order.Size.Width); writer.Write(order.Size.Height);
			writer.Write((ushort)order.Actors.Length);
			foreach (ulong actor in order.Actors) writer.Write(actor);
		}
	}

	private static float Coordinate(BinaryReader reader, float limit = 512)
	{
		float x = reader.ReadSingle();
		if (!(x >= 0 && x <= limit)) throw new InvalidDataException("Invalid target location.");
		return x;
	}

	// The host omits our own seat; all other seats are present in canonical
	// order. No field in the payload can name or impersonate another seat.
	internal void ReceiveBundle(byte[] data, int offset, int length)
	{
		if (local == 0 || PlayerCount < 3 || length < HeaderSize || length > CoopRelay.MaxPayload ||
			offset < 0 || offset > data.Length - length)
			throw new InvalidDataException("Invalid colony bundle.");
		if (length == HeaderSize)
		{
			for (byte seat = 0; seat < PlayerCount; seat++)
				if (seat != local) Receive(seat, data, offset, length);
			return;
		}

		int end = offset + length;
		int position = offset;
		for (int i = 1; i < PlayerCount; i++)
		{
			if (position > end - sizeof(ushort)) throw new InvalidDataException("Truncated colony bundle.");
			int size = BitConverter.ToUInt16(data, position);
			position += sizeof(ushort);
			if (size < HeaderSize || size > MaxFrameSize || position > end - size)
				throw new InvalidDataException("Invalid bundled frame.");
			position += size;
		}
		if (position != end) throw new InvalidDataException("Trailing data in colony bundle.");
		for (byte seat = 0; seat < PlayerCount; seat++)
		{
			if (seat == local) continue;
			int size = BitConverter.ToUInt16(data, offset);
			offset += sizeof(ushort);
			Receive(seat, data, offset, size);
			offset += size;
		}
	}

	internal void Receive(byte sender, byte[] data, int offset, int length)
	{
		if (sender >= inputs.Length || sender == local) throw new InvalidDataException("Invalid sending colony.");
		var queue = inputs[sender];
		int received = turn + queue.Count;
		bool checkpoint = received % CheckpointInterval == 0;
		bool announce = checkpoint && sender == 0 && received != 0;
		int minimum = HeaderSize + (checkpoint ? CoopCheckpoint.Size : 0) + (announce ? 1 : 0);
		if (length < minimum || length > minimum + MaxOrders * 41 + MaxActors * 8 || queue.Count >= WindowSize ||
			offset < 0 || offset > data.Length - length)
			throw new InvalidDataException("Invalid input window.");
		if (BitConverter.ToInt32(data, offset) != Magic || BitConverter.ToInt32(data, offset + 4) != seed ||
			BitConverter.ToInt32(data, offset + 8) != received)
			throw new InvalidDataException("Unexpected session or turn number.");
		if (length == HeaderSize && BitConverter.ToUInt16(data, offset + 12) == 0)
		{
			queue.Enqueue(Array.Empty<Order>());
			return;
		}
		using var stream = new MemoryStream(data, offset + 12, length - 12, false);
		using var reader = new BinaryReader(stream);
		var proof = checkpoint ? CoopCheckpoint.Read(reader) : null;
		int advertised = announce ? reader.ReadByte() : nextLead;
		if (advertised is < MinLead or > MaxLead) throw new InvalidDataException("Invalid host input delay.");
		var orders = ReadOrders(reader, seats.Colony(sender), PlayerCount);
		if (received < OpeningLead && orders.Length != 0) throw new InvalidDataException("Orders before all players are ready.");
		if (stream.Position != stream.Length) throw new InvalidDataException("Unexpected input data.");
		if (announce) nextLead = advertised;
		if (checkpoint) CheckAgreement(received, sender, proof);
		queue.Enqueue(orders);
	}

	internal static Order[] ReadOrders(BinaryReader reader, byte sender, int players)
	{
		int count = reader.ReadUInt16(), remaining = MaxActors;
		if (count > MaxOrders) throw new InvalidDataException("Too many orders.");
		Order[] orders = count == 0 ? Array.Empty<Order>() : new Order[count];
		for (int i = 0; i < count; i++)
		{
			var order = new Order {
				Action = (Kind)reader.ReadByte(), Value = reader.ReadInt32(), Slot = reader.ReadByte(), Shift = reader.ReadBoolean(),
				Target = reader.ReadUInt64(), Point = new PointF(Coordinate(reader), Coordinate(reader)),
				Origin = new PointF(Coordinate(reader), Coordinate(reader)),
				Size = new SizeF(Coordinate(reader, 10), Coordinate(reader, 10))
			};
			int n = reader.ReadUInt16();
			if (order.Action > Kind.WorkshopChoice || n > remaining ||
				(order.Action == Kind.Cancel && (n != 1 || (uint)order.Value > 4)) ||
				(order.Action >= Kind.RepairAll && n != 0) ||
				(order.Action == Kind.Pause && (uint)order.Value > 1) ||
				(order.Action == Kind.Mayor && !ValidMayor(order)) ||
				(order.Action == Kind.WorkshopChoice && !ValidWorkshopChoice(order)) ||
				(order.Action == Kind.Trade && !ValidTrade(sender, order, players)))
				throw new InvalidDataException("Invalid colony order.");
			remaining -= n;
			if (n > 0) order.Actors = new ulong[n];
			ulong last = 0;
			for (int j = 0; j < n; j++)
			{
				ulong id = reader.ReadUInt64();
				if (id <= last) throw new InvalidDataException("Unordered or duplicate entity.");
				order.Actors[j] = last = id;
			}
			orders[i] = order;
		}
		return orders;
	}
}
