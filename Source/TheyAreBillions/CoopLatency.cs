using System;

// One host sample per link per second. The clock on the remote PC is never
// consulted. A stale pong (including one queued across a reload) is ignored.
internal sealed class CoopLatency
{
	private sealed class Link
	{
		private readonly int[] samples = new int[8];
		private int index, count;
		internal int RoundTrip = -1, Budget;
		internal long Sent = -1;

		internal void Add(int elapsed)
		{
			RoundTrip = elapsed;
			samples[index] = elapsed;
			index = (index + 1) % samples.Length;
			if (count < samples.Length) count++;
			// Ignore a lone hitch, but account for recurrent jitter. Wait for
			// three samples before shrinking the conservative opening window.
			if (count < 3) return;
			int largest = 0, next = 0;
			for (int i = 0; i < count; ++i)
			{
				int n = samples[i];
				if (n >= largest) { next = largest; largest = n; }
				else if (n > next) next = n;
			}
			Budget = Math.Max(1, next);
		}
	}

	private readonly Link[] links;
	private int decreases;
	internal int Lead { get; private set; } = CoopLockstep.OpeningLead;
	internal int Ping { get; private set; } = -1;

	internal CoopLatency(int players)
	{
		links = new Link[players];
		for (int i = 1; i < players; i++) links[i] = new Link();
	}

	internal int Probe(byte peer, long now)
	{
		var link = links[peer];
		link.Sent = now;
		return ((link.RoundTrip + 1) << 16) | (ushort)now;
	}

	internal void Echo(byte peer, int token, long now)
	{
		var link = links[peer];
		long elapsed = now - link.Sent;
		if (link.Sent < 0 || (ushort)link.Sent != (ushort)token || elapsed < 0 || elapsed > 2000) return;
		link.Sent = -1;
		link.Add((int)elapsed);
	}

	internal void Update()
	{
		int first = 0, second = 0, worst = -1;
		bool sampled = true;
		for (int i = 1; i < links.Length; i++)
		{
			var link = links[i];
			worst = Math.Max(worst, link.RoundTrip);
			int n = link.Budget;
			if (n == 0) sampled = false;
			if (n >= first) { second = first; first = n; }
			else if (n > second) second = n;
		}
		Ping = worst;
		if (!sampled) return;
		// A guest's longest trip is to the host then on to another guest.
		// Reserve one polling margin and the turn being consumed right now.
		int desired = 1 + ((first + second + 20) * 30 + 1999) / 2000;
		desired = Math.Max(CoopLockstep.MinLead, Math.Min(CoopLockstep.MaxLead, desired));
		if (desired < Lead && ++decreases < 4) return;
		decreases = 0;
		Lead = desired < Lead ? Lead - 1 : desired;
	}
}
