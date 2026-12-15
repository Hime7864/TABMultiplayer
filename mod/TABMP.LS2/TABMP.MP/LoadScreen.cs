using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Reflection;
using System.Threading;
using DXVision;
using HarmonyLib;
using TABMP.Game;

namespace TABMP.MP;

/// <summary>Co-op loading cover. All DX objects belong to the main thread. Only OnLog runs on other threads.</summary>
public static class LoadScreen
{
	private const int TopZ = int.MaxValue - 100;
	private const double FadeMs = 700;
	private const int Puffs = 7;
	private static readonly Stopwatch Clock = Stopwatch.StartNew();
	private static readonly Queue<string> Steps = new Queue<string>(6);
	private static readonly string[] HostDetails =
	{
		"Setting up the colony and its surroundings.", "Creating a shared starting point for every player.",
		"Checking the map before sending it to the other players.", "The game will start once everyone has joined.",
		"Waiting for each player to confirm the same world."
	};
	private static readonly string[] JoinDetails =
	{
		"Looking for the host.", "Checking that your game and mod match the host’s.",
		"Connected. The host is preparing the world.", "Downloading the host’s save.",
		"Opening the host’s map on this computer.", "Updating the map and checking the shared starting point.",
		"Your world is ready. Waiting for the host to begin."
	};

	private static DXObject _back, _engine, _caption, _line, _spark, _details;
	private static readonly DXObject[] Steam = new DXObject[Puffs];
	private static DXImage _smoke;
	private static DXObject _fadeObject;
	private static FieldInfo _fadeField;
	private static int _frames, _revision, _drawnRevision;
	private static bool _failed, _done, _listening, _expanded, _disabled, _leaveRequested;
	private static readonly CoverKeys Keyboard = new CoverKeys();
	private static double _doneAt, _last, _escAt = double.NegativeInfinity;
	private static Size _size;
	private static float _progress;
	private static (string title, int stage, bool expanded, bool leaving, bool failed) _shown;

	public static bool Active { get; private set; }

	public static void Done()
	{
		if (_done) return;
		_done = true;
		_doneAt = Clock.Elapsed.TotalMilliseconds;
		_expanded = false;
		_escAt = double.NegativeInfinity;
		Log.Info("Loading screen: in the game - the screen fades out");
	}

	// Two frames will have been presented before the launcher is asked to retire its splash.
	private static void SignalFirstFrame()
	{
		if (_frames >= 3 || ++_frames < 3) return;
		try
		{
			using Process process = Process.GetCurrentProcess();
			if (EventWaitHandle.TryOpenExisting("TABMP_FirstFrame_" + process.Id, out var shown))
			{
				using (shown) shown.Set();
			}
		}
		catch (Exception e) { Log.Warn("Closing starting window: " + e.Message); }
	}

	public static void Frame(DXGame g)
	{
		SignalFirstFrame();
		if (_disabled) return;
		Session s = Session.Instance;
		DXScene scene = g?.Scene;
		double now = Clock.Elapsed.TotalMilliseconds;
		bool fault = s?.SimulationError != null || s?.StartError != null;
		bool fading = _done && !fault && now - _doneAt < FadeMs;
		bool ended = _done && !fault && !fading && Session.MenuShown && !Session.LockstepRunning && Hud.Current() == null;
		if (scene == null || s == null || !s.Coop || s.Replaying || (s.WaitingForOpening && !fault) || (_done && !fading && !ended && !fault))
		{
			if (_listening) Remove();
			return;
		}
		Active = !fading;
		if (!_listening)
		{
			_listening = true;
			System.Windows.Forms.Application.AddMessageFilter(Keyboard);
			Log.Listener = OnLog;
			Log.Info("Loading screen: covering the game until it is loaded and in sync");
		}
		try
		{
			if (_leaveRequested)
			{
				_leaveRequested = false;
				if (Active)
				{
					Log.Info("Loading screen: leaving (Esc)");
					MainMenu.Restart("launcher");
				}
			}
			_fadeObject = Active ? _fadeField?.GetValue(g) as DXObject : null;
			Draw(s, scene, now, ended, fading ? (float)(1 - (now - _doneAt) / FadeMs) : 1f);
		}
		catch (Exception e)
		{
			Log.Warn("Loading screen: " + (e.InnerException ?? e));
			_disabled = true;
			Remove();
		}
	}

	// Let the game finish its normal scene transitions, without fading the cover along with the scene.
	public static void Patch(Harmony h)
	{
		_fadeField = G.F("Class39::dxobject_0");
		h.Patch(AccessTools.Method(typeof(DXObject), "Animate"), null, new HarmonyMethod(typeof(LoadScreen), "Animate_Postfix"));
	}

	private static void Animate_Postfix(DXObject __instance)
	{
		if (!Active) return;
		if (ReferenceEquals(__instance, _fadeObject)) __instance.Opacity = 0f;
		else if (__instance.Opacity < 1f && ReferenceEquals(__instance, __instance.Scene?.RootObject)) __instance.Opacity = 1f;
	}

	// The game runs in a modal WinForms window. Polling on the next draw is too late to
	// prevent the first Esc from cancelling the dialog. Consume both edges on its UI thread.
	private sealed class CoverKeys : System.Windows.Forms.IMessageFilter
	{
		public bool PreFilterMessage(ref System.Windows.Forms.Message message)
		{
			const int Down = 0x100, Up = 0x101, Repeat = 1 << 30;
			if (!Active || (message.Msg != Down && message.Msg != Up)) return false;
			var key = (System.Windows.Forms.Keys)message.WParam.ToInt32();
			if (key != System.Windows.Forms.Keys.Escape && key != System.Windows.Forms.Keys.Tab) return false;
			if (message.Msg == Up || (message.LParam.ToInt64() & Repeat) != 0) return true;
			if (key == System.Windows.Forms.Keys.Tab) _expanded = !_expanded;
			else
			{
				double now = Clock.Elapsed.TotalMilliseconds;
				_leaveRequested = now - _escAt < 3000;
				_escAt = now;
			}
			return true;
		}
	}

	private static void OnLog(string level, string msg)
	{
		if (!msg.StartsWith("Co-op: ", StringComparison.Ordinal) || msg.Length <= 7) return;
		string text = msg.Substring(7, Math.Min(400, msg.Length - 7)).Replace('\r', ' ').Replace('\n', ' ');
		lock (Steps)
		{
			if (Steps.Count == 6) Steps.Dequeue();
			Steps.Enqueue(text);
			Interlocked.Increment(ref _revision);
		}
	}

	private static void Set(ref DXObject o, string name, Bitmap bitmap)
	{
		DXImage next = DXImageBitmap.From(bitmap, "TABMPDeparture" + name);
		if (o == null) o = HudKit.NewImage("_TABMPDeparture" + name, next, false);
		else
		{
			DXImage old = o.Image;
			o.Image = next;
			HudKit.Dispose(old);
		}
	}

	private static void Prepare(Size size)
	{
		_size = size;
		float scale = Math.Min(1f, Math.Min(2560f / size.Width, 1440f / size.Height));
		Set(ref _back, "Valley", DepartureArt.Landscape((int)(size.Width * scale), (int)(size.Height * scale)));
		_shown = default;
		_drawnRevision = -1;
		if (_engine != null) return;
		Set(ref _engine, "Train", DepartureArt.Train());
		Set(ref _spark, "Spark", DepartureArt.Spark());
		_smoke = DXImageBitmap.From(DepartureArt.Steam(), "TABMPDepartureSteam");
		for (int i = 0; i < Puffs; i++) Steam[i] = HudKit.NewImage("_TABMPDepartureSteam" + i, _smoke, false);
		var line = new Bitmap(8, 4);
		using (Graphics g = Graphics.FromImage(line)) g.Clear(Color.FromArgb(255, 190, 99));
		Set(ref _line, "Line", line);
	}

	private static void Draw(Session s, DXScene scene, double now, bool ended, float opacity)
	{
		Size screen = DXScene.ScreenArea.Size;
		int w = screen.Width, h = screen.Height;
		if (w < 1 || h < 1) return;
		if (_size != screen || _back == null) Prepare(screen);
		string title = s.LoadStage(out float measured, out bool failed, out int stage, out int count);
		if (s.SimulationError != null) { title = s.SimulationError; failed = true; }
		if (ended) { title = "Returning to the launcher"; failed = false; stage = count; }
		bool leaving = now - _escAt < 3000;
		var state = (title, stage, _expanded, leaving, failed);
		if (!_shown.Equals(state))
		{
			string role = s.HostMode ? "HOST" : "CLIENT";
			string tag = ended ? "SESSION ENDED" : failed ? role + "   /   STOPPED" : stage == count ? "READY" : $"{role}   /   STAGE {stage + 1:00} OF {count:00}";
			string heading = failed ? (s.SimulationError != null ? "Simulation stopped" : "Unable to start") : title;
			string detail = failed ? title : stage == count ? "" : (s.HostMode ? HostDetails : JoinDetails)[stage];
			Set(ref _caption, "Caption", DepartureArt.Caption(w, h, tag, heading, detail, stage, count, failed, _expanded, leaving));
			_shown = state;
		}
		// Equal station spacing. Interpolate only *toward* observed file, level and player progress.
		float target = 1f;
		if (stage < count)
		{
			for (int i = 0; i < stage; i++) measured -= s.StageWeight(i);
			float part = Math.Max(0, Math.Min(.98f, measured / s.StageWeight(stage)));
			target = (stage + part) / count;
		}
		float dt = (float)Math.Min(100, now - _last);
		_last = now;
		if (!failed) _progress = stage == count || _failed ? target : Math.Min(target, _progress + dt * .0006f);
		_failed = failed;
		void Place(DXObject o, float x, float y, float width, float height, int z, float alpha = 1)
		{
			HudKit.Place(scene, o, x, y, width, height, TopZ + z);
			o.Opacity = opacity * alpha;
		}
		// The last fade is cosmetic. Release the mouse with the keyboard at handoff.
		_back.PixelVisibilityMode = Active ? DXObject.TPixelVisibilityMode.ObjectArea : DXObject.TPixelVisibilityMode.Invisible;
		_back.MouseClickInteractionEnabled = Active;
		Place(_back, 0, 0, w, h, 0);
		RectangleF train = DepartureArt.TrainArea(w, h, _progress);
		for (int i = 0; i < Puffs; i++)
		{
			float age = (float)((now / 2900 + (double)i / Puffs) % 1);
			RectangleF cloud = DepartureArt.SteamArea(train, age);
			Place(Steam[i], cloud.X, cloud.Y, cloud.Width, cloud.Height, 1, .88f * (1 - age));
		}
		Place(_engine, train.X, train.Y, train.Width, train.Height, 2);
		int top = (int)(DepartureArt.CaptionTop * h);
		Place(_caption, 0, top, w, h - top, 3);
		if (failed || ended)
		{
			HudKit.Hide(_line);
			HudKit.Hide(_spark);
		}
		else
		{
			float length = DepartureArt.GaugeWidth(w, h), left = (w - length) * .5f, width = length * _progress;
			float y = h * DepartureArt.Gauge, thick = Math.Max(2, h * .003f), size = Math.Max(22, h * .051f);
			Place(_line, left, y - thick * .5f, width, thick, 4);
			Place(_spark, left + width - size / 2, y - size / 2, size, size, 5, .86f + .14f * (float)Math.Sin(now / 290));
		}
		if (!_expanded) { HudKit.Hide(_details); return; }
		int dw = Math.Min((int)(w * .9f), (int)(h * 1.25f)), dh = (int)(h * .43f);
		if (Volatile.Read(ref _revision) != _drawnRevision)
		{
			string[] lines;
			lock (Steps) { _drawnRevision = _revision; lines = Steps.ToArray(); }
			Set(ref _details, "Log", DepartureArt.Details(dw, dh, lines));
		}
		Place(_details, (w - dw) / 2, h * .044f, dw, dh, 6);
	}

	private static void Release(ref DXObject o)
	{
		if (o == null) return;
		HudKit.Remove(o);
		HudKit.Dispose(o.Image);
		o = null;
	}

	private static void Remove()
	{
		Active = _listening = _leaveRequested = false;
		System.Windows.Forms.Application.RemoveMessageFilter(Keyboard);
		_escAt = double.NegativeInfinity;
		_fadeObject = null;
		if (Log.Listener == (Action<string, string>)OnLog) Log.Listener = null;
		Release(ref _back);
		Release(ref _engine);
		Release(ref _caption);
		Release(ref _line);
		Release(ref _spark);
		Release(ref _details);
		for (int i = 0; i < Puffs; i++) { HudKit.Remove(Steam[i]); Steam[i] = null; }
		HudKit.Dispose(_smoke);
		_smoke = null;
	}
}
