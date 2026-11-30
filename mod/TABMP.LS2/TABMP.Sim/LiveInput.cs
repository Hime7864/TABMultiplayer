using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace TABMP.Sim;

/// <summary>
/// Autotest (--live-input): during a replay, moves and clicks the real mouse over the game window now and then, as if
/// a player were there - to check that live input during a game can't change the simulation (it must only affect this
/// player's view and commands, which a replay doesn't take).
/// </summary>
public static class LiveInput
{
	private struct POINT
	{
		public int X;

		public int Y;
	}

	private struct RECT
	{
		public int L;

		public int T;

		public int R;

		public int B;
	}

	private const uint LeftDown = 2u;

	private const uint LeftUp = 4u;

	private const uint RightDown = 8u;

	private const uint RightUp = 16u;

	private static readonly Random _r = new Random();

	private static readonly Stopwatch _clock = Stopwatch.StartNew();

	private static double _last;

	private static double _restUntil;

	private static double _nextClick;

	private static double _nextRight;

	private static double _nextDrag;

	private static double _x = -1.0;

	private static double _y = -1.0;

	private static double _tx;

	private static double _ty;

	private static bool _dragging;

	public static long Moves;

	public static long Clicks;

	public static long RightClicks;

	public static long Drags;

	public static long Skipped;

	private static double Now => _clock.Elapsed.TotalSeconds;

	public static string Summary => $"live input: {Moves} cursor moves, {Clicks} left clicks, {RightClicks} right clicks, {Drags} selection boxes, {Skipped} clicks skipped (another window was under the cursor)";

	[DllImport("user32.dll")]
	private static extern bool GetClientRect(IntPtr h, out RECT r);

	[DllImport("user32.dll")]
	private static extern bool ClientToScreen(IntPtr h, ref POINT p);

	[DllImport("user32.dll")]
	private static extern bool SetCursorPos(int x, int y);

	[DllImport("user32.dll")]
	private static extern IntPtr WindowFromPoint(POINT p);

	[DllImport("user32.dll")]
	private static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);

	[DllImport("user32.dll")]
	private static extern void mouse_event(uint flags, int dx, int dy, uint data, UIntPtr extra);

	/// <summary>Called every frame during such a replay: sometimes moves the mouse or clicks inside the window.</summary>
	public static void Frame()
	{
		try
		{
			IntPtr mainWindowHandle = Process.GetCurrentProcess().MainWindowHandle;
			if (mainWindowHandle == IntPtr.Zero || !GetClientRect(mainWindowHandle, out var r))
			{
				return;
			}
			int num = r.R - r.L;
			int num2 = r.B - r.T;
			if (num < 200 || num2 < 200)
			{
				return;
			}
			POINT p = default(POINT);
			ClientToScreen(mainWindowHandle, ref p);
			double num3 = (double)num * 0.06;
			double num4 = (double)num * 0.94;
			double num5 = (double)num2 * 0.1;
			double num6 = (double)num2 * 0.7;
			double now = Now;
			double num7 = Math.Min(0.1, now - _last);
			_last = now;
			if (_x < 0.0)
			{
				_x = (_tx = (num3 + num4) / 2.0);
				_y = (_ty = (num5 + num6) / 2.0);
				_nextClick = now + 2.0;
				_nextRight = now + 4.0;
				_nextDrag = now + 9.0;
			}
			if (now >= _restUntil)
			{
				double num8 = _tx - _x;
				double num9 = _ty - _y;
				double num10 = Math.Sqrt(num8 * num8 + num9 * num9);
				double num11 = (double)(_dragging ? 350 : 900) * num7;
				if (num10 <= num11)
				{
					_x = _tx;
					_y = _ty;
					if (_dragging)
					{
						Button(p, 4u);
						_dragging = false;
						Drags++;
					}
					if (_r.NextDouble() < 0.35)
					{
						_restUntil = now + 0.4 + _r.NextDouble() * 1.6;
					}
					_tx = num3 + _r.NextDouble() * (num4 - num3);
					_ty = num5 + _r.NextDouble() * (num6 - num5);
				}
				else
				{
					_x += num8 / num10 * num11;
					_y += num9 / num10 * num11;
				}
			}
			SetCursorPos(p.X + (int)_x, p.Y + (int)_y);
			Moves++;
			if (_dragging)
			{
				return;
			}
			if (now >= _nextClick)
			{
				_nextClick = now + 2.5 + _r.NextDouble() * 2.5;
				if (Button(p, 2u))
				{
					Button(p, 4u);
					Clicks++;
				}
			}
			else if (now >= _nextRight)
			{
				_nextRight = now + 5.0 + _r.NextDouble() * 4.0;
				if (Button(p, 8u))
				{
					Button(p, 16u);
					RightClicks++;
				}
			}
			else if (now >= _nextDrag && now >= _restUntil)
			{
				_nextDrag = now + 10.0 + _r.NextDouble() * 6.0;
				if (Button(p, 2u))
				{
					_dragging = true;
					_tx = Math.Max(num3, Math.Min(num4, _x + (_r.NextDouble() - 0.5) * 400.0));
					_ty = Math.Max(num5, Math.Min(num6, _y + (_r.NextDouble() - 0.5) * 250.0));
				}
			}
		}
		catch
		{
		}
	}

	private static bool Button(POINT origin, uint flag)
	{
		if (flag == 4 || flag == 16)
		{
			mouse_event(flag, 0, 0, 0u, UIntPtr.Zero);
			return true;
		}
		POINT p = default(POINT);
		p.X = origin.X + (int)_x;
		p.Y = origin.Y + (int)_y;
		IntPtr intPtr = WindowFromPoint(p);
		if (intPtr == IntPtr.Zero)
		{
			Skipped++;
			return false;
		}
		GetWindowThreadProcessId(intPtr, out var pid);
		if (pid != (uint)Process.GetCurrentProcess().Id)
		{
			Skipped++;
			return false;
		}
		mouse_event(flag, 0, 0, 0u, UIntPtr.Zero);
		return true;
	}
}
