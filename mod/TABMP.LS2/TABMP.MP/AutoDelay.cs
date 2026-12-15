using System;
using System.Collections.Generic;
using TABMP.Sim;

namespace TABMP.MP;

/// <summary>
/// The automatic input delay: each PC sets its own delay from the measured round trip to the other player. The delay
/// needed is about half the round trip (the commit's trip one way) plus one tick plus a 10 ms margin, taken at the
/// 90th percentile of the last 3 s of round trips after dropping the two highest, so one hitch or a short burst doesn't
/// hold the delay up. It goes up at once (at most 2 ticks per measurement, and only on a measurement that is itself
/// high), and comes down by 33 ms every 1.5 s once the lower value has been enough for <see cref="HoldMs"/>. If the
/// other player reports having to wait for this PC's commands, a bonus tick is added (up to 2, each one decays after
/// 5 s); waits that were a slow PC rather than the link (either side under <see cref="SlowTicks"/> ticks a second)
/// don't count. Ignore startup, then collect a full filter window before adapting.
/// <para>0.25.18: the delay holds for <see cref="HoldMs"/> before it comes down. On a connection whose round trip
/// moved around a tick's edge it went up and down every few seconds (19 changes in a 5-minute game): each way down
/// was followed by a wait and the way back up, and a delay that changes is felt more than a longer steady one
/// (Bettner and Terrano, "1500 Archers on a 28.8").</para>
/// </summary>
public sealed class AutoDelay
{
	/// <summary>The delay's range in ticks: 67 ms to 400 ms (2 to 12 ticks at 30 a second).</summary>
	public static int Min => (int)Math.Ceiling(2.0 * Driver.TickRate / 30.0);

	public static int Max => (int)Math.Ceiling(12.0 * Driver.TickRate / 30.0);

	/// <summary>A PC running below this many ticks a second is behind its tick clock (the tick rate less about 7%: 28 at
	/// 30 a second), so a wait it reports is its own CPU, not the link.</summary>
	public static double SlowTicks => Driver.TickRate * 28.0 / 30.0;

	/// <summary>A tick at 30 a second in this game's ticks (1 up to 30 a second, 3 at 90): a rise per measurement is at
	/// most 2 of them and a bonus is 1, so both keep their size in milliseconds.</summary>
	private static int Unit => (int)Math.Ceiling(Driver.TickRate / 30.0);

	private static double TickMs => Driver.TickMs;

	/// <summary>How far back the round trips are looked at (about 6 samples at the 500 ms ping).</summary>
	private const double WindowMs = 3000.0;

	/// <summary>The most round trips kept (a bound if the pings come faster than expected).</summary>
	private const int MaxSamples = 12;

	/// <summary>The highest round trips ignored before taking the percentile: one or two pings can't move it.</summary>
	private const int TrimHigh = 2;

	/// <summary>Time per tick of decay. Keep the same milliseconds of input delay removed per second at every rate.</summary>
	private static double DecayMs => 1500.0 * Config.DefaultTickRate / Driver.TickRate;

	/// <summary>The delay comes down only to the most the measurements asked for in this long (ms).</summary>
	public const double HoldMs = 8000.0;

	/// <summary>What the measurements asked for lately (ticks, when), for <see cref="HoldMs"/>.</summary>
	private readonly List<(int ticks, double at)> _asked = new List<(int, double)>();

	/// <summary>How long a bonus tick lasts after the waits that added it.</summary>
	private const double BonusDecayMs = 5000.0;

	/// <summary>The most bonus ticks the other player's waits can add.</summary>
	private const int BonusMax = 2;

	// A slow reply from one link must not re-enter the filter each time any other player replies.
	private sealed class Link
	{
		private readonly (double ms, double at)[] _samples = new (double, double)[MaxSamples];
		private int _first, _count;

		public void Push(double ms, double now)
		{
			_samples[(_first + _count) % MaxSamples] = (ms, now);
			if (_count == MaxSamples) _first = (_first + 1) % MaxSamples;
			else _count++;
		}

		public double Percentile(double now, double[] scratch)
		{
			while (_count > 0 && _samples[_first].at < now - WindowMs)
			{
				_first = (_first + 1) % MaxSamples;
				_count--;
			}
			if (_count < 5) return -1.0;
			for (int i = 0; i < _count; i++)
			{
				scratch[i] = _samples[(_first + i) % MaxSamples].ms;
			}
			Array.Sort(scratch, 0, _count);
			return scratch[(int)Math.Ceiling(0.9 * (_count - TrimHigh - 1))];
		}
	}

	private readonly Link[] _links = new Link[Config.MaxPlayers];
	private readonly double[] _sorted = new double[MaxSamples];

	private int _bonus;

	private double _bonusAt;

	private double _lowerSince = -1.0;

	/// <summary>The delay in ticks now, and the lowest / highest it has been and how often it changed (for the end-of-game summary).</summary>
	public int Current;

	public int Lowest = int.MaxValue;

	public int Highest;

	public int Changes;

	/// <summary>The 90th percentile of the recent round trips after the two highest were dropped (-1 = not measured yet).</summary>
	public double P90 = -1.0;

	/// <summary>Waits left out as CPU since the last delay change (for the log).</summary>
	private int IgnoredWaits;

	private long _tickSum;

	private long _tickCount;

	public const double WarmUpMs = 2000.0;

	// NetNext forwards a commit from a client through the host to another client. Its one-way
	// budget is half the sum of the two worst *different* filtered round trips.
	internal bool Relayed;
	private double _secondLeg;

	private readonly double _start;

	/// <summary>Measurements ignored while the delay was warming up.</summary>
	public int Ignored;

	public double Average
	{
		get
		{
			if (_tickCount <= 0)
			{
				return Current;
			}
			return (double)_tickSum / (double)_tickCount;
		}
	}

	public int Bonus => _bonus * Unit;

	public AutoDelay(int start, double now)
	{
		Current = Math.Max(Min, Math.Min(Max, start));
		Lowest = (Highest = Current);
		_start = now;
	}

	internal void Forget(int player)
	{
		_links[player] = null;
		_asked.Clear();
		_lowerSince = -1.0;
	}

	/// <summary>Do not earn decay or carry wait reports through a pause/repair. Keep the current delay and metrics.</summary>
	internal void ResetSamples()
	{
		Array.Clear(_links, 0, _links.Length);
		_asked.Clear();
		_secondLeg = 0.0;
		P90 = -1.0;
		_lowerSince = -1.0;
		_bonus = IgnoredWaits = 0;
	}

	/// <summary>The delay the measurements ask for.</summary>
	public int Wanted()
	{
		if (P90 < 0.0) return Current;
		int ticks = (int)Math.Ceiling(((P90 + _secondLeg) / 2.0 + TickMs + 10.0) / TickMs);
		return Math.Max(Min, Math.Min(Max, ticks + _bonus * Unit));
	}

	/// <summary>Adds a round-trip measurement and returns the delay to use now.</summary>
	public int OnRoundTrip(double ms, double now, int player = 0)
	{
		if (now - _start < WarmUpMs)
		{
			Ignored++;
			return Current;
		}
		(_links[player] ??= new Link()).Push(ms, now);
		double here = -1.0;
		P90 = -1.0;
		_secondLeg = 0.0;
		for (int i = 0; i < _links.Length; i++)
		{
			if (_links[i] == null) continue;
			double p = _links[i].Percentile(now, _sorted);
			if (i == player) here = p;
			if (Relayed) _secondLeg = Math.Max(_secondLeg, Math.Min(P90, p));
			P90 = Math.Max(P90, p);
		}
		if (P90 < 0.0)
		{
			_lowerSince = -1.0;
			return Current;
		}
		if (_bonus > 0 && now - _bonusAt > BonusDecayMs)
		{
			_bonus--;
			_bonusAt = now;
		}
		int wanted = Wanted();
		// the most asked for in the last HoldMs: the delay comes down to that, not to the latest value
		_asked.Add((wanted, now));
		int held = wanted;
		for (int i = _asked.Count - 1; i >= 0; i--)
		{
			if (_asked[i].at < now - HoldMs)
			{
				_asked.RemoveRange(0, i + 1);
				break;
			}
			held = Math.Max(held, _asked[i].ticks);
		}
		int before = Current;
		if (wanted > Current && (here == P90 || (_secondLeg > 0 && here == _secondLeg)) && ms >= here)
		{
			// Rise at once, but never more than 2 ticks (at 30 a second) for one measurement, and only when this
			// measurement is itself high (the older high samples still in the window don't keep adding ticks).
			Current = Math.Min(wanted, Current + 2 * Unit);
			_lowerSince = -1.0;
		}
		else if (held < Current)
		{
			if (_lowerSince < 0.0)
			{
				_lowerSince = now;
			}
			else if (now - _lowerSince >= DecayMs)
			{
				// Preserve fractional credit across the 500 ms ping cadence (one tick costs 375 ms at 120 Hz).
				int drop = Math.Min(Current - held, (int)((now - _lowerSince) / DecayMs));
				Current -= drop;
				_lowerSince = Current == held ? -1.0 : _lowerSince + drop * DecayMs;
			}
		}
		else
		{
			_lowerSince = -1.0;
		}
		if (Current != before)
		{
			Changes++;
			Lowest = Math.Min(Lowest, Current);
			Highest = Math.Max(Highest, Current);
		}
		return Current;
	}

	/// <summary>The other player had to wait for this PC's commands <paramref name="episodes"/> times since their last ping
	/// (<paramref name="ignored"/> of their waits were left out as CPU); a wait report is ignored when the other player's
	/// <paramref name="rate"/> says it was running slow.</summary>
	public void OnPartnerWaits(int episodes, int ignored, double rate, double now)
	{
		if (rate >= 0.0 && rate < SlowTicks)
		{
			IgnoredWaits += episodes + ignored;
			return;
		}
		IgnoredWaits += ignored;
		if (episodes > 0 && now - _start >= WarmUpMs)
		{
			if (_bonus < BonusMax)
			{
				_bonus++;
			}
			_bonusAt = now;
		}
	}

	/// <summary>The waits left out as CPU since the last call (for the delay-change log).</summary>
	public int TakeIgnoredWaits()
	{
		int n = IgnoredWaits;
		IgnoredWaits = 0;
		return n;
	}

	/// <summary>Counts the delay of each tick, for the average.</summary>
	public void CountTick()
	{
		_tickSum += Current;
		_tickCount++;
	}
}
