using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;

namespace TABMP.MP;

/// <summary>
/// The map preview's run and file: the picture of a freshly made survival map (<see cref="MapPicture"/>) written for
/// the launcher (its map preview and its recent maps), and the launcher's preview run itself - a game made only to
/// make the map, invisible and silent (<see cref="Headless"/>).
/// </summary>
public static class MapPreview
{
	/// <summary>Writes the picture of <paramref name="level"/> (the generator's result, map theme
	/// <paramref name="theme"/>) to <paramref name="path"/>; an existing file is kept unless <paramref name="overwrite"/>.</summary>
	public static void Write(object level, int theme, string path, bool overwrite)
	{
		try
		{
			if (string.IsNullOrEmpty(path) || (!overwrite && File.Exists(path)))
			{
				return;
			}
			Stopwatch watch = Stopwatch.StartNew();
			using Bitmap bitmap = MapPicture.Render(level, theme);
			if (bitmap == null)
			{
				return;
			}
			Directory.CreateDirectory(Path.GetDirectoryName(path));
			string tmp = path + ".tmp";
			bitmap.Save(tmp, ImageFormat.Png);
			File.Copy(tmp, path, overwrite: true);
			File.Delete(tmp);
			Log.Info($"Map preview: {bitmap.Width} x {bitmap.Height} written to {path} ({watch.ElapsedMilliseconds} ms)");
		}
		catch (Exception e)
		{
			Log.Error("Map preview failed", e);
		}
	}

	/// <summary>
	/// The preview run (--map-preview) is a game nobody looks at: from start-up a background thread makes every window
	/// of this process invisible - fully transparent, click-through, off the taskbar (not hidden: the engine ends when
	/// its window is hidden) - and keeps the game's sound at zero (BASS's global sample, stream and music volumes: this
	/// process only, the system's volume is untouched) until the map is made and the process ends.
	/// </summary>
	public static void Headless()
	{
		Thread thread = new Thread((ThreadStart)delegate
		{
			uint pid = (uint)Process.GetCurrentProcess().Id;
			int made = 0;
			ITaskbarList taskbar = null;
			bool muted = false;
			int loops = 0;
			while (true)
			{
				try
				{
					EnumWindows(delegate(IntPtr hwnd, IntPtr _)
					{
						// not yet layered: new, or the engine set its window style again (screen settings)
						if (IsWindowVisible(hwnd) && GetWindowThreadProcessId(hwnd, out var owner) != 0 && owner == pid && (GetWindowLong(hwnd, -20) & 0x80000) == 0)
						{
							SetWindowLong(hwnd, -20, GetWindowLong(hwnd, -20) | 0x80000 | 0x20 | 0x80 | 0x8000000);
							SetLayeredWindowAttributes(hwnd, 0u, 0, 2u);
							if (taskbar == null)
							{
								taskbar = (ITaskbarList)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("56FDF344-FD6D-11d0-958A-006097C9A090")));
								taskbar.HrInit();
							}
							taskbar.DeleteTab(hwnd);
							if (++made <= 5)
							{
								Log.Info("Map preview: a game window made invisible");
							}
						}
						return true;
					}, IntPtr.Zero);
					// again now and then: the game may set its own volumes after start-up
					if (++loops % 25 == 1 && Mute() && !muted)
					{
						muted = true;
						Log.Info("Map preview: sound muted");
					}
				}
				catch (Exception e)
				{
					Log.Warn("Map preview: hiding the game failed: " + e.Message);
					return;
				}
				Thread.Sleep(5);
			}
		})
		{
			IsBackground = true,
			Name = "TABMP map preview: invisible and muted"
		};
		thread.SetApartmentState(ApartmentState.STA);
		thread.Start();
	}

	[ComImport]
	[Guid("56FDF342-FD6D-11d0-958A-006097C9A090")]
	[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
	private interface ITaskbarList
	{
		void HrInit();

		void AddTab(IntPtr hwnd);

		void DeleteTab(IntPtr hwnd);

		void ActivateTab(IntPtr hwnd);

		void SetActiveAlt(IntPtr hwnd);
	}

	[DllImport("user32.dll")]
	private static extern int GetWindowLong(IntPtr hwnd, int index);

	[DllImport("user32.dll")]
	private static extern int SetWindowLong(IntPtr hwnd, int index, int value);

	[DllImport("user32.dll")]
	private static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint key, byte alpha, uint flags);

	private static MethodInfo _bassSetConfig;

	/// <summary>Sets BASS's global volumes to zero once the game has loaded Bass.Net; false until then.</summary>
	private static bool Mute()
	{
		if (_bassSetConfig == null)
		{
			Assembly bassNet = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault((Assembly a) => a.GetName().Name == "Bass.Net");
			_bassSetConfig = bassNet?.GetType("Un4seen.Bass.Bass")?.GetMethods(BindingFlags.Static | BindingFlags.Public).FirstOrDefault((MethodInfo m) => m.Name == "BASS_SetConfig" && m.GetParameters().Length == 2 && m.GetParameters()[0].ParameterType.IsEnum && m.GetParameters()[1].ParameterType == typeof(int));
			if (_bassSetConfig == null)
			{
				return false;
			}
		}
		Type option = _bassSetConfig.GetParameters()[0].ParameterType;
		// BASS_CONFIG_GVOL_SAMPLE, _STREAM, _MUSIC
		foreach (int config in new int[3] { 4, 5, 6 })
		{
			_bassSetConfig.Invoke(null, new object[2] { Enum.ToObject(option, config), 0 });
		}
		return true;
	}

	private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

	[DllImport("user32.dll")]
	private static extern bool EnumWindows(EnumWindowsProc proc, IntPtr lParam);

	[DllImport("user32.dll")]
	private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);

	[DllImport("user32.dll")]
	private static extern bool IsWindowVisible(IntPtr hwnd);
}
