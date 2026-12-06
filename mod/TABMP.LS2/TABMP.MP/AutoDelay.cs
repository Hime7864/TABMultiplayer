using System;
using System.Collections.Generic;
using System.Linq;

namespace TABMP.MP;

/// <summary>
/// The automatic input delay: each PC sets its own delay from the measured round trip to the other player. The
/// delay needed is about half the round trip (the commit's trip one way) plus one tick plus a 10 ms margin, taken at
/// the 90th percentile of the last 20 round trips so occasional spikes are covered. It goes up at once, and down one
/// tick at a time only after the lower value has been enough for 8 s. If the other player reports having to wait for
/// this PC's commands, a bonus tick is added (up to 4, each one decays after 15 s). The first 5 s are ignored.
/// mc29: one hitch no longer sets the delay - the single highest of the recent round trips is never the one used
/// (it takes two), a rise is at most 2 ticks per measurement, the first 10 s are ignored, and it comes down a tick
/// every 4 s (was 8 s) once the lower value is enough. (A 3 -> 11 tick jump on a start-up hitch took over a minute
/// to come back.)
/// </summary>
public sealed class AutoDelay
{
	/// <summary>The delay's range in ticks (67 ms to 400 ms).</summary>
	public const int Min = 2;

	public const int Max = 12;

	private const double TickMs = 33.333333333333336;

	private readonly List<double> _rtt = new List<double>();

	private int _bonus;

	private double _bonusAt;

	private double _lowerSince = -1.0;

	/// <summary>The delay in ticks now, and the lowest / highest it has been and how often it changed (for the end-of-game summary).</summary>
	public int Current;

	public int Lowest = int.MaxValue;

	public int Highest;

	public int Changes;

	public double P90 = -1.0;

	private long _tickSum;

	private long _tickCount;

	public const double WarmUpMs = 10000.0;

	private readonly double _start;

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

	public int Bonus => _bonus;

	public AutoDelay(int start, double now)
	{
		Current = Math.Max(2, Math.Min(12, start));
		Lowest = (Highest = Current);
		_start = now;
	}

	/// <summary>The delay the measurements ask for.</summary>
	public int Wanted()
	{
		if (_rtt.Count < 6)
		{
			return Current;
		}
		List<double> list = _rtt.OrderBy((double x) => x).ToList();
		P90 = list[Math.Min(list.Count - 2, (int)Math.Ceiling(0.9 * (double)(list.Count - 1)))];
		int num = (int)Math.Ceiling((P90 / 2.0 + 33.333333333333336 + 10.0) / 33.333333333333336);
		return Math.Max(2, Math.Min(12, num + _bonus));
	}

	/// <summary>Adds a round-trip measurement and returns the delay to use now.</summary>
	public int OnRoundTrip(double ms, double now)
	{
		if (now - _start < 10000.0)
		{
			Ignored++;
			return Current;
		}
		_rtt.Add(ms);
		if (_rtt.Count > 20)
		{
			_rtt.RemoveAt(0);
		}
		if (_bonus > 0 && now - _bonusAt > 15000.0)
		{
			_bonus--;
			_bonusAt = now;
		}
		int num = Wanted();
		int current = Current;
		if (num > Current)
		{
			Current = Math.Min(num, Current + 2);
			_lowerSince = -1.0;
		}
		else if (num < Current)
		{
			if (_lowerSince < 0.0)
			{
				_lowerSince = now;
			}
			else if (now - _lowerSince > 4000.0)
			{
				Current--;
				_lowerSince = now;
			}
		}
		else
		{
			_lowerSince = -1.0;
		}
		if (Current != current)
		{
			Changes++;
			Lowest = Math.Min(Lowest, Current);
			Highest = Math.Max(Highest, Current);
		}
		return Current;
	}

	/// <summary>The other player had to wait for this PC's commands <paramref name="episodes"/> times since their last ping: one more bonus tick.</summary>
	public void OnPartnerWaits(int episodes, double now)
	{
		if (episodes > 0 && !(now - _start < 10000.0))
		{
			if (_bonus < 4)
			{
				_bonus++;
			}
			_bonusAt = now;
		}
	}

	/// <summary>Counts the delay of each tick, for the average.</summary>
	public void CountTick()
	{
		_tickSum += Current;
		_tickCount++;
	}
}
