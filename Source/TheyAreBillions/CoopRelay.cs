using System;

// Only the host uses this window. Each sender is already authenticated and
// checked for the expected turn by CoopLockstep. Steam copies on SendTo.
internal sealed class CoopRelay
{
	internal const int MaxPayload = (CoopSetup.MaxPlayers - 1) * (sizeof(ushort) + CoopLockstep.MaxFrameSize);

	private struct Frame
	{
		internal byte[] Data;
		internal int Size;
	}

	private sealed class Turn
	{
		internal readonly Frame[] Frames = new Frame[CoopSetup.MaxPlayers];
		internal int Received;
	}

	private readonly Turn[] window = new Turn[CoopLockstep.WindowSize];
	private readonly int count, all, prefix;
	private readonly Func<byte, byte[], int, bool> send;
	private byte[] packet = new byte[256];

	internal CoopRelay(int playerCount, int headerSize, Func<byte, byte[], int, bool> sendTo)
	{
		count = playerCount;
		all = (1 << count) - 1;
		prefix = headerSize;
		send = sendTo;
		for (int i = 0; i < window.Length; i++) window[i] = new Turn();
	}

	internal bool Accept(byte sender, byte[] data, int offset, int size)
	{
		int number = BitConverter.ToInt32(data, offset + 8);
		Turn turn = window[number % window.Length];
		ref Frame frame = ref turn.Frames[sender];
		if (frame.Data == null || frame.Data.Length < size) frame.Data = new byte[size];
		Buffer.BlockCopy(data, offset, frame.Data, 0, size);
		frame.Size = size;
		int before = turn.Received;
		turn.Received |= 1 << sender;

		// Send the instant all OTHER inputs exist. The slowest guest needn't
		// wait for a round trip of its own input. FIFO per sender implies FIFO
		// for each recipient, even when one seat is several turns ahead.
		for (byte target = 1; target < count; target++)
		{
			int own = 1 << target;
			if ((turn.Received | own) == all && (before | own) != all && !Send(target, turn.Frames)) return false;
		}
		if (turn.Received == all) turn.Received = 0;
		return true;
	}

	private bool Send(byte target, Frame[] frames)
	{
		int size = 0;
		for (int i = 0; i < count; i++)
			if (i != target) size += sizeof(ushort) + frames[i].Size;
		// All empty frames for a turn have identical authenticated bytes.
		if (size == (count - 1) * (sizeof(ushort) + CoopLockstep.HeaderSize))
		{
			Buffer.BlockCopy(frames[0].Data, 0, packet, prefix, CoopLockstep.HeaderSize);
			return send(target, packet, prefix + CoopLockstep.HeaderSize);
		}
		if (packet.Length < prefix + size) packet = new byte[prefix + size];
		int position = prefix;
		for (int i = 0; i < count; i++)
		{
			if (i == target) continue;
			ref Frame frame = ref frames[i];
			packet[position++] = (byte)frame.Size;
			packet[position++] = (byte)(frame.Size >> 8);
			Buffer.BlockCopy(frame.Data, 0, packet, position, frame.Size);
			position += frame.Size;
		}
		return send(target, packet, position);
	}
}
