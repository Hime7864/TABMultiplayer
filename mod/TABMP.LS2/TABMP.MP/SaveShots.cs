using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using DXVision;
using HarmonyLib;
using TABMP.Game;

namespace TABMP.MP;

/// <summary>
/// Pictures of the players' bases with every co-op save ("&lt;save&gt;.tabmp-shots" beside it): the launcher shows
/// them in its save picker and "The game" box, and sends each party member the picture of their own base.
/// <para>A real look at the game: the scene drawn offscreen (DXScene.RenderToBitmap, what the game's own map
/// screenshot tool uses) once per seat, the camera over the seat's command center and buildings, without the HUD,
/// windows and overlays (the root's children above the world's Z range) and with the HUD's camera control held
/// (Class54.bool_9, as that tool does). Nothing reaches the screen. It runs after the frame the save was made in
/// (<see cref="Frame_Postfix"/>: outside any drawing, on the main thread), after the running tick has finished; while
/// it draws, the frames' game logic (the lockstep's ticks) is skipped (<see cref="Capturing"/>), so no tick ever runs
/// with the picture's camera, and the camera is put back before the next real frame. The JPEGs are written on a
/// worker thread. Any failure only costs the pictures.</para>
/// <para>The file: "SHOT", version 1, the count, then per picture the seat (-1: a single colony every player shares),
/// the seat's player name and the JPEG (length, bytes). The seats are the .tabmp's (the same order and names).</para>
/// </summary>
public static class SaveShots
{
	public const string Extension = ".tabmp-shots";

	private const int Magic = 0x544F4853;

	private const int Width = 320;

	private const int Height = 180;

	private const long Quality = 82L;

	/// <summary>The world's objects stay below this Z (the level's layers reach about +-200 million); the HUD (400 million), the windows and the mod's overlays are above.</summary>
	private const int GuiZ = 300000000;

	/// <summary>The picture's width in scene units (the game's own camera reaches about 80 at 16:9).</summary>
	private const float MinSpan = 34f;

	private const float MaxSpan = 88f;

	/// <summary>Buildings this many cells from the command center are part of its base.</summary>
	private const float Reach = 40f;

	/// <summary>True while the pictures are drawn: the frames' game logic (Patches.UpdateGameLogic_Prefix) is skipped.</summary>
	public static volatile bool Capturing;

	private sealed class Job
	{
		public string Save;

		public string Path;

		public string[] Seats;

		public DXLevel Level;
	}

	/// <summary>The saves waiting for their pictures (two saves in one frame each get theirs).</summary>
	private static readonly Queue<Job> _pending = new Queue<Job>();

	private static Type _building;

	public static void Patch(Harmony h)
	{
		h.Patch(AccessTools.Method(typeof(DXGame), "OnRender"), null, new HarmonyMethod(typeof(SaveShots), "Frame_Postfix"));
		// The game's save deletion (Class39.method_26) has a "catch when" filter, which Harmony can't rewrite ("Incorrect
		// code generation for exception block": the whole install failed). The pictures of deleted saves go with the next
		// co-op save instead (DropOrphans); the launcher shows no pictures without their save meanwhile.
		Log.Info("Save pictures: co-op saves also keep a picture of each player's base (<save>" + Extension + ")");
	}

	/// <summary>
	/// ColonySaves.Save_Prefix (the game's real save, every kind): a co-op save gets its pictures after this frame.
	/// <paramref name="seats"/>: a multi-colony game's seat names (as in its .tabmp); null: one colony everyone shares.
	/// </summary>
	public static void Request(string save, string sidecar, string[] seats)
	{
		try
		{
			Session s = Session.Instance;
			if (s == null || !s.Coop || s.Replaying)
			{
				return;
			}
			DXLevel level = DXLevel.Current;
			if (level == null || !(DXScene.Current?.RootObject is DXIsometricGridObject))
			{
				Log.Info("Save pictures: \"" + save + "\" - no level on screen (saved after leaving it); its pictures are left as they are");
				return;
			}
			Job job = new Job
			{
				Save = save,
				Path = System.IO.Path.ChangeExtension(sidecar, Extension),
				Seats = seats,
				Level = level
			};
			lock (_pending)
			{
				_pending.Enqueue(job);
			}
		}
		catch (Exception ex)
		{
			Log.Warn("Save pictures: " + ex.Message);
		}
	}

	/// <summary>DXGame.OnRender, after the frame: makes the pictures a save asked for.</summary>
	private static void Frame_Postfix(DXGame __instance)
	{
		while (true)
		{
			Job job;
			lock (_pending)
			{
				if (_pending.Count == 0)
				{
					return;
				}
				job = _pending.Dequeue();
			}
			try
			{
				Capture(__instance, job);
			}
			catch (Exception ex)
			{
				Log.Warn("Save pictures: \"" + job.Save + "\" - no pictures: " + ex.Message);
				DropStale(job);
			}
		}
	}

	/// <summary>Pictures whose save is gone (deleted in the game's load window) are deleted; ones younger than a minute stay
	/// (a save being written). Runs after each co-op save's pictures, on their worker thread.</summary>
	private static void DropOrphans(string dir)
	{
		try
		{
			foreach (string path in Directory.GetFiles(dir, "*" + Extension))
			{
				if (!File.Exists(System.IO.Path.ChangeExtension(path, ".zxsav")) && DateTime.UtcNow - File.GetLastWriteTimeUtc(path) > TimeSpan.FromMinutes(1))
				{
					File.Delete(path);
					Log.Info("Save pictures: " + System.IO.Path.GetFileName(path) + " deleted (its save is gone)");
				}
			}
		}
		catch (Exception ex)
		{
			Log.Warn("Save pictures: removing the pictures of deleted saves: " + ex.Message);
		}
	}

	private static void Capture(DXGame game, Job job)
	{
		DXScene scene = DXScene.Current;
		if (game == null || scene == null || DXLevel.Current != job.Level || !(scene.RootObject is DXIsometricGridObject))
		{
			Log.Info("Save pictures: \"" + job.Save + "\" - the level was left before the pictures could be made");
			DropStale(job);
			return;
		}
		Size size = DXScreenParameters.Current.RenderArea.Size;
		if (size.Width < 64 || size.Height < 36)
		{
			Log.Info($"Save pictures: \"{job.Save}\" - the game's window is {size.Width}x{size.Height} (minimized?); no pictures");
			DropStale(job);
			return;
		}
		Stopwatch sw = Stopwatch.StartNew();
		// the running tick finishes first; no other starts until the next frame's game logic
		Engine.WaitForGameLogic.Invoke(game, null);
		List<(int seat, string name, RectangleF area)> seats = Areas(game, job.Seats);
		if (seats.Count == 0)
		{
			Log.Info("Save pictures: \"" + job.Save + "\" - no standing command center to picture");
			DropStale(job);
			return;
		}
		double areasMs = sw.Elapsed.TotalMilliseconds;
		float aspect = (float)size.Width / size.Height;
		object hud = null;
		System.Reflection.FieldInfo held = null;
		bool wasHeld = false;
		RectangleF camera = scene.CameraArea;
		List<DXObject> hidden = new List<DXObject>();
		List<(int seat, string name, Bitmap shot)> shots = new List<(int, string, Bitmap)>();
		try
		{
			Capturing = true;
			try
			{
				hud = G.M("Class54::smethod_1").Invoke(null, null);
				held = G.F("Class54::bool_9");
				if (hud != null && held != null)
				{
					wasHeld = (bool)held.GetValue(hud);
					held.SetValue(hud, true);
				}
			}
			catch (Exception ex)
			{
				hud = null;
				Log.Warn("Save pictures: the HUD's camera couldn't be held: " + ex.Message);
			}
			foreach (DXObject o in scene.RootObject.Children.ToList())
			{
				if (o != null && o.Visible && o.Z >= GuiZ)
				{
					o.Visible = false;
					hidden.Add(o);
				}
			}
			foreach (var (seat, name, area) in seats)
			{
				// the camera has the window's shape; the picture is its 16:9 middle
				RectangleF cam = area;
				if (aspect > area.Width / area.Height)
				{
					cam.Width = area.Height * aspect;
				}
				else
				{
					cam.Height = area.Width / aspect;
				}
				cam.X = area.X + (area.Width - cam.Width) / 2f;
				cam.Y = area.Y + (area.Height - cam.Height) / 2f;
				scene.CameraArea = cam;
				using Bitmap big = scene.RenderToBitmap(size);
				if (big == null)
				{
					continue;
				}
				float fx = big.Width / cam.Width;
				float fy = big.Height / cam.Height;
				RectangleF crop = new RectangleF((area.X - cam.X) * fx, (area.Y - cam.Y) * fy, area.Width * fx, area.Height * fy);
				Bitmap small = new Bitmap(Width, Height, PixelFormat.Format24bppRgb);
				using (Graphics g = Graphics.FromImage(small))
				{
					g.InterpolationMode = InterpolationMode.HighQualityBicubic;
					g.PixelOffsetMode = PixelOffsetMode.HighQuality;
					g.DrawImage(big, new Rectangle(0, 0, Width, Height), crop, GraphicsUnit.Pixel);
				}
				shots.Add((seat, name, small));
			}
		}
		finally
		{
			foreach (DXObject o in hidden)
			{
				o.Visible = true;
			}
			scene.CameraArea = camera;
			if (hud != null)
			{
				held.SetValue(hud, wasHeld);
			}
			Capturing = false;
		}
		double drawMs = sw.Elapsed.TotalMilliseconds - areasMs;
		if (shots.Count == 0)
		{
			Log.Warn("Save pictures: \"" + job.Save + "\" - the game drew nothing");
			DropStale(job);
			return;
		}
		Log.Info($"Save pictures: \"{job.Save}\" - {shots.Count} bases drawn at {size.Width}x{size.Height} in {drawMs:F0} ms (+{areasMs:F0} ms finding them): " + string.Join(", ", seats.Select(t => $"seat {t.seat} {(t.name.Length > 0 ? t.name : "(no name)")} {t.area.Width:F0}x{t.area.Height:F0}")));
		Task.Run(delegate
		{
			Write(job, shots);
		});
	}

	/// <summary>Each seat's base in scene coordinates (16:9): its command center and the buildings near it.</summary>
	private static List<(int seat, string name, RectangleF area)> Areas(DXGame game, string[] seats)
	{
		List<(int, string, RectangleF)> list = new List<(int, string, RectangleF)>();
		List<DXEntity> all = Engine.Entities(game);
		_building = _building ?? G.T("ZX.Entities.Building");
		if (seats == null)
		{
			// one colony: its command center (the oldest standing one)
			Type ccType = Fallen.CommandCenterType;
			DXEntity cc = all.Where(e => e != null && !e.Disposed && ccType != null && ccType.IsInstanceOfType(e) && !Fallen.IsInfected(e)).OrderBy(e => e.ID).FirstOrDefault();
			if (cc != null)
			{
				list.Add((-1, "", AreaAround(all, cc, Ownership.IsPlayers)));
			}
			return list;
		}
		for (int p = 0; p < seats.Length; p++)
		{
			DXEntity cc = Colonies.StandingCC(p);
			if (cc == null || cc.Disposed)
			{
				Log.Info($"Save pictures: seat {p} ({(string.IsNullOrEmpty(seats[p]) ? "no name" : seats[p])}) has no standing command center - no picture");
				continue;
			}
			int seat = p;
			list.Add((p, seats[p] ?? "", AreaAround(all, cc, e => Ownership.Of(e) == seat)));
		}
		return list;
	}

	private static RectangleF AreaAround(List<DXEntity> all, DXEntity cc, Func<DXEntity, bool> mine)
	{
		PointF c = DXWorldGrid.ScenePointFromWorldPoint(cc.Position);
		float x0 = c.X - 4f;
		float x1 = c.X + 4f;
		float y0 = c.Y - 3f;
		float y1 = c.Y + 3f;
		PointF w = cc.Position;
		foreach (DXEntity e in all)
		{
			if (e == null || e.Disposed || _building == null || !_building.IsInstanceOfType(e))
			{
				continue;
			}
			float dx = e.Position.X - w.X;
			float dy = e.Position.Y - w.Y;
			if (dx * dx + dy * dy > Reach * Reach || !mine(e))
			{
				continue;
			}
			PointF s = DXWorldGrid.ScenePointFromWorldPoint(e.Position);
			x0 = Math.Min(x0, s.X - 2f);
			x1 = Math.Max(x1, s.X + 2f);
			y0 = Math.Min(y0, s.Y - 2.5f);
			y1 = Math.Max(y1, s.Y + 1.5f);
		}
		float width = Math.Max(x1 - x0, (y1 - y0) * 16f / 9f) * 1.1f;
		PointF mid = new PointF((x0 + x1) / 2f, (y0 + y1) / 2f);
		if (width > MaxSpan)
		{
			// a big base: the part around the command center
			width = MaxSpan;
			mid = c;
		}
		width = Math.Max(MinSpan, width);
		float height = width * 9f / 16f;
		return new RectangleF(mid.X - width / 2f, mid.Y - height / 2f, width, height);
	}

	private static void Write(Job job, List<(int seat, string name, Bitmap shot)> shots)
	{
		string tmp = job.Path + ".tmp";
		try
		{
			ImageCodecInfo jpeg = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);
			EncoderParameters quality = new EncoderParameters(1);
			quality.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, Quality);
			long bytes = 0;
			using (BinaryWriter w = new BinaryWriter(File.Create(tmp)))
			{
				w.Write(Magic);
				w.Write(1);
				w.Write(shots.Count);
				foreach (var (seat, name, shot) in shots)
				{
					using MemoryStream ms = new MemoryStream();
					shot.Save(ms, jpeg, quality);
					w.Write(seat);
					w.Write(name ?? "");
					w.Write((int)ms.Length);
					w.Write(ms.GetBuffer(), 0, (int)ms.Length);
					bytes += ms.Length;
				}
			}
			if (File.Exists(job.Path))
			{
				File.Delete(job.Path);
			}
			File.Move(tmp, job.Path);
			Log.Info($"Save pictures: \"{job.Save}\" - {shots.Count} pictures ({bytes / 1024} KB) in {System.IO.Path.GetFileName(job.Path)}");
			DropOrphans(System.IO.Path.GetDirectoryName(job.Path));
		}
		catch (Exception ex)
		{
			Log.Warn("Save pictures: writing " + System.IO.Path.GetFileName(job.Path) + " failed: " + ex.Message);
			try
			{
				File.Delete(tmp);
			}
			catch
			{
			}
		}
		finally
		{
			foreach (var shot in shots)
			{
				shot.shot.Dispose();
			}
		}
	}

	/// <summary>No pictures for this save: older ones of that name go (pictures made moments ago, by the first save of a "save and exit", stay).</summary>
	private static void DropStale(Job job)
	{
		try
		{
			if (File.Exists(job.Path) && DateTime.UtcNow - File.GetLastWriteTimeUtc(job.Path) > TimeSpan.FromMinutes(1))
			{
				File.Delete(job.Path);
				Log.Info("Save pictures: the older " + System.IO.Path.GetFileName(job.Path) + " deleted (it was another save's)");
			}
		}
		catch (Exception ex)
		{
			Log.Warn("Save pictures: " + ex.Message);
		}
	}
}
