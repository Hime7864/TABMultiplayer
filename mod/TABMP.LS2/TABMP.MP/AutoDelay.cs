using System;
using System.Collections.Generic;
using TABMP.Sim;

namespace TABMP.MP;

/// <summary>
/// The automatic input delay: each PC sets its own delay from the measured round trip to the other player. The delay
/// needed is about half the round trip (the commit's trip one way) plus one tick plus a 10 ms margin, taken at the
/// 90th percentile of the last 3 s of round trips after dropping the two highest, so one hitch or a short burst doesn't
/// hold the delay up. It goes up at once (at most 2 ticks per measurement, and only on a measurement that is itself
/// high), and comes down one tick every 1.5 s once the lower value has been enough. If the other player reports having
/// to wait for this PC's commands, a bonus tick is added (up to 2, each one decays after 5 s); waits that were a slow
/// PC rather than the link (either side under <see cref="SlowTicks"/> ticks a second) don't count. The first 10 s are
/// ignored.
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

	/// <summary>How long the lower value has to be enough before the delay comes down a tick.</summary>
	private const double DecayMs = 1500.0;

	/// <summary>How long a bonus tick lasts after the waits that added it.</summary>
	private const double BonusDecayMs = 5000.0;

	/// <summary>The most bonus ticks the other player's waits can add.</summary>
	private const int BonusMax = 2;

	private readonly List<(double ms, double at)> _rtt = new List<(double, double)>();

	private double _now;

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

	public const double WarmUpMs = 10000.0;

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
		_now = now;
	}

	/// <summary>The round trips of the last 3 s (newest last).</summary>
	private List<double> Recent()
	{
		double since = _now - WindowMs;
		List<double> list = new List<double>();
		foreach ((double ms, double at) item in _rtt)
		{
			if (item.at >= since)
			{
				list.Add(item.ms);
			}
		}
		return list;
	}

	/// <summary>The delay the measurements ask for.</summary>
	public int Wanted()
	{
		List<double> recent = Recent();
		if (recent.Count < 5)
		{
			return Current;
		}
		recent.Sort();
		int kept = recent.Count - TrimHigh;
		if (kept < 1)
		{
			return Current;
		}
		// The 90th percentile of what is left after the highest one or two samples are dropped.
		P90 = recent[Math.Min(kept - 1, (int)Math.Ceiling(0.9 * (double)(kept - 1)))];
		int ticks = (int)Math.Ceiling((P90 / 2.0 + TickMs + 10.0) / TickMs);
		return Math.Max(Min, Math.Min(Max, ticks + _bonus * Unit));
	}

	/// <summary>Adds a round-trip measurement and returns the delay to use now.</summary>
	public int OnRoundTrip(double ms, double now)
	{
		_now = now;
		if (now - _start < WarmUpMs)
		{
			Ignored++;
			return Current;
		}
		_rtt.Add((ms, now));
		while (_rtt.Count > 0 && (_rtt[0].at < now - WindowMs || _rtt.Count > MaxSamples))
		{
			_rtt.RemoveAt(0);
		}
		if (_bonus > 0 && now - _bonusAt > BonusDecayMs)
		{
			_bonus--;
			_bonusAt = now;
		}
		int wanted = Wanted();
		int before = Current;
		if (wanted > Current && ms >= P90)
		{
			// Rise at once, but never more than 2 ticks (at 30 a second) for one measurement, and only when this
			// measurement is itself high (the older high samples still in the window don't keep adding ticks).
			Current = Math.Min(wanted, Current + 2 * Unit);
			_lowerSince = -1.0;
		}
		else if (wanted < Current)
		{
			if (_lowerSince < 0.0)
			{
				_lowerSince = now;
			}
			else if (now - _lowerSince >= DecayMs)
			{
				Current--;
				_lowerSince = now;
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
