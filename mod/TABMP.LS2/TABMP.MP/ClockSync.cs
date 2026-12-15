using System;
using System.Collections.Generic;
using TABMP.Sim;

namespace TABMP.MP;

/// <summary>
/// 0.25.18: tick clock synchronisation for the 2-player lockstep.
/// <para>Each PC runs its ticks on its own clock (Driver's pacing), and a tick can only run once the other player's
/// commands for it are here. How long before a tick is due the other player's commit for it arrives is this PC's
/// margin. The two margins add up to a fixed sum - both input delays less the round trip - but nothing shared it out:
/// the PC whose clock happened to run ahead got none and waited for every tick, while the other had all of it (in the
/// logs of 0.25.17 games: 161 ms in hand on one PC while the other waited in half of its frames). The PC with no margin
/// ran its ticks when the commits came in, uneven by the connection's jitter.</para>
/// <para>As in GGPO's time synchronisation (each side reports how far ahead it is, and the one both agree is ahead
/// waits), each PC sends its margin with its ping, and the one with the smaller margin moves its tick clock later by
/// half the difference. The move is a slew (<see cref="Driver.Slew"/>: ticks 5% further apart until it is done, as
/// Overwatch dilates a client's clock), never a pause. Only the PC that is ahead moves, so the two never chase each
/// other, and the game's speed over time doesn't change.</para>
/// <para>Timing only: which tick runs which commands is the lockstep's, unchanged.</para>
/// </summary>
public static class ClockSync
{
	/// <summary>The margins looked at: the ticks of the last 1.5 s.</summary>
	private const double WindowMs = 1500.0;

	/// <summary>A PC's margin is the low end of its window: this share of its ticks had less.</summary>
	private const double LowShare = 0.2;

	/// <summary>Fewer samples than this say nothing yet.</summary>
	private const int MinSamples = 12;

	/// <summary>The most one decision moves the clock (ms).</summary>
	private const double MaxShiftMs = 100.0;

	/// <summary>After a move both windows must be new before the next decision: this PC's (<see cref="WindowMs"/>), the
	/// other's, and its ping on the way here.</summary>
	private const double SettleMs = 2300.0;

	/// <summary>A margin outside this many ticks is a stall or a restart, not the clocks.</summary>
	private const double ClampTicks = 12.0;

	private static readonly Queue<(double ms, double at)> _samples = new Queue<(double, double)>();

	private static readonly List<double> _sorted = new List<double>();

	/// <summary>Both the commit and the tick must belong to this pacing window. Infinity while stopped.</summary>
	private static double _sampleFrom;

	private static double _decideFrom;

	/// <summary>For the session summary: the moves made, their sum (ms), and the last margins compared (this PC's, the other's).</summary>
	public static int Shifts;

	public static double ShiftSumMs;

	public static double LastMine = double.NaN;

	public static double LastTheirs = double.NaN;

	/// <summary>A difference smaller than this isn't worth a move: a third of a tick, at least 8 ms (a frame).</summary>
	private static double Deadband => Math.Max(8.0, 0.3 * Driver.TickMs);

	/// <summary>The session summary's part.</summary>
	public static string Summary
	{
		get
		{
			string last = double.IsNaN(LastMine) || double.IsNaN(LastTheirs) ? "" : $"; time in hand at the end {LastMine:0} ms here, {LastTheirs:0} ms on the other PC";
			return (Shifts == 0 ? "tick clocks: no move needed" : $"tick clocks: moved {Shifts} time{(Shifts == 1 ? "" : "s")} ({ShiftSumMs:0} ms in all)") + last;
		}
	}

	/// <summary>Discard old margins and let the partner's window turn over too. Keep the session totals.</summary>
	internal static void ResetWindow(double from)
	{
		_samples.Clear();
		_sampleFrom = from;
		_decideFrom = from + SettleMs;
	}

	/// <summary>A new lockstep session.</summary>
	public static void Reset()
	{
		ResetWindow(0.0);
		Shifts = 0;
		ShiftSumMs = 0.0;
		LastMine = double.NaN;
		LastTheirs = double.NaN;
	}

	/// <summary>
	/// A tick starts (the driver, the frame's thread): it was due at <paramref name="dueMs"/> on this PC's tick clock and
	/// the other player's commit for it arrived at <paramref name="arrivedMs"/> (both on <see cref="Driver.WallMs"/>).
	/// </summary>
	public static void OnTick(double dueMs, double arrivedMs, double now)
	{
		if (now < _sampleFrom || arrivedMs < _sampleFrom || dueMs < _sampleFrom)
		{
			return;
		}
		double limit = ClampTicks * Driver.TickMs;
		double margin = Math.Max(0.0 - limit, Math.Min(limit, dueMs - arrivedMs));
		_samples.Enqueue((margin, now));
		while (_samples.Count > 0 && _samples.Peek().at < now - WindowMs)
		{
			_samples.Dequeue();
		}
	}

	/// <summary>This PC's margin (ms; NaN: not known - too few ticks lately, paused, just moved), sent with its ping.</summary>
	public static float Mine(double now)
	{
		while (_samples.Count > 0 && _samples.Peek().at < now - WindowMs)
		{
			_samples.Dequeue();
		}
		if (_samples.Count < MinSamples)
		{
			return float.NaN;
		}
		_sorted.Clear();
		foreach ((double ms, double at) s in _samples)
		{
			_sorted.Add(s.ms);
		}
		_sorted.Sort();
		return (float)_sorted[(int)(LowShare * (_sorted.Count - 1))];
	}

	/// <summary>
	/// The other player's margin came with its ping. With less in hand here than there by more than
	/// <see cref="Deadband"/>, this PC is the one ahead: its clock moves later by half the difference.
	/// </summary>
	public static void OnPartner(float theirs, double now)
	{
		if (float.IsNaN(theirs) || now < _decideFrom)
		{
			return;
		}
		float mine = Mine(now);
		if (float.IsNaN(mine))
		{
			return;
		}
		LastMine = mine;
		LastTheirs = theirs;
		double diff = theirs - mine;
		if (diff <= Deadband)
		{
			return;
		}
		double shift = Math.Min(MaxShiftMs, diff / 2.0);
		ResetWindow(now + Driver.Slew(shift));
		Shifts++;
		ShiftSumMs += shift;
		if (Shifts <= 20)
		{
			Log.Info($"Tick clock: {mine:0} ms in hand here, {theirs:0} ms on the other PC - this PC's ticks move {shift:0} ms later" + (Shifts == 20 ? " (further moves aren't logged)" : ""));
		}
	}
}
