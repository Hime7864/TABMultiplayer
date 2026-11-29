using System;
using System.Collections.Generic;
using System.Linq;

namespace TABMP.MP;

public sealed class AutoDelay
{
	public const int Min = 2;

	public const int Max = 12;

	private const double TickMs = 33.333333333333336;

	private readonly List<double> _rtt = new List<double>();

	private int _bonus;

	private double _bonusAt;

	private double _lowerSince = -1.0;

	public int Current;

	public int Lowest = int.MaxValue;

	public int Highest;

	public int Changes;

	public double P90 = -1.0;

	private long _tickSum;

	private long _tickCount;

	public const double WarmUpMs = 5000.0;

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

	public int Wanted()
	{
		if (_rtt.Count < 6)
		{
			return Current;
		}
		List<double> list = _rtt.OrderBy((double x) => x).ToList();
		P90 = list[(int)Math.Ceiling(0.9 * (double)(list.Count - 1))];
		int num = (int)Math.Ceiling((P90 / 2.0 + 33.333333333333336 + 10.0) / 33.333333333333336);
		return Math.Max(2, Math.Min(12, num + _bonus));
	}

	public int OnRoundTrip(double ms, double now)
	{
		if (now - _start < 5000.0)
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
			Current = num;
			_lowerSince = -1.0;
		}
		else if (num < Current)
		{
			if (_lowerSince < 0.0)
			{
				_lowerSince = now;
			}
			else if (now - _lowerSince > 8000.0)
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

	public void OnPartnerWaits(int episodes, double now)
	{
		if (episodes > 0 && !(now - _start < 5000.0))
		{
			if (_bonus < 4)
			{
				_bonus++;
			}
			_bonusAt = now;
		}
	}

	public void CountTick()
	{
		_tickSum += Current;
		_tickCount++;
	}
}
