using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using DXVision;
using SlimDX;

namespace TABMP.Rendering;

/// <summary>The entry points the desktop platform calls. No device or renderer choice is shared with peers.</summary>
public static class DesktopGraphics
{
	public static IDXRenderer TryCreate(object window)
	{
		// The game's bitmap atlases can include DDS files. Check the optional legacy loader before
		// committing to D3D11; switching renderer with live textures would leave stale handles.
		const string loader = "D3DX11_43.dll";
		if (!File.Exists(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, loader)) &&
			!File.Exists(Path.Combine(Environment.SystemDirectory, loader)))
		{
			Log.Warn("Direct3D 11 unavailable: install the DirectX June 2010 runtime (" + loader + "). Using Direct3D 9.");
			return null;
		}
		var renderer = new Dx11Renderer();
		try
		{
			renderer.InitRenderer(window);
			return renderer;
		}
		catch (Exception error) when (error is SlimDXException || error is DllNotFoundException || error is EntryPointNotFoundException)
		{
			Log.Warn("Direct3D 11 initialization failed; using Direct3D 9. " + error);
			return null;
		}
	}

	// DXVision numbers the primary output first. Screen.AllScreens does not guarantee that ordering.
	private static Screen Monitor(int index)
	{
		if (index > 0)
		{
			foreach (var screen in Screen.AllScreens)
				if (!screen.Primary && --index == 0) return screen;
		}
		return Screen.PrimaryScreen;
	}

	public static int GetNMonitors() => Screen.AllScreens.Length;
	public static string GetMonitorDeviceName(int index) => Monitor(index).DeviceName;
	public static string GetCurrentMonitorDeviceName() => GetMonitorDeviceName(DXScreenParameters.Current.NScreen);
	public static Size GetMonitorResolution(int index) => Monitor(index).Bounds.Size;

	// DEVMODEW contains fixed-length name buffers, a printer/display union and unused printer fields.
	[StructLayout(LayoutKind.Explicit, Size = 220)]
	private struct DisplayMode
	{
		[FieldOffset(68)] public ushort Size;
		[FieldOffset(168)] public uint Depth;
		[FieldOffset(172)] public int Width;
		[FieldOffset(176)] public int Height;
		[FieldOffset(184)] public int Refresh;
	}

	[DllImport("user32.dll", CharSet = CharSet.Unicode)]
	private static extern bool EnumDisplaySettings(string device, int mode, ref DisplayMode settings);

	internal static DXDisplayMode CurrentMode(int index)
	{
		var screen = Monitor(index);
		var mode = new DisplayMode { Size = (ushort)Marshal.SizeOf<DisplayMode>() };
		return EnumDisplaySettings(screen.DeviceName, -1, ref mode)
			? new DXDisplayMode(new Size(mode.Width, mode.Height), mode.Refresh)
			: new DXDisplayMode(screen.Bounds.Size);
	}

	internal static List<DXDisplayMode> Modes(int index)
	{
		string name = GetMonitorDeviceName(index);
		var list = new List<DXDisplayMode>();
		var seen = new HashSet<(int, int, int)>();
		var mode = new DisplayMode { Size = (ushort)Marshal.SizeOf<DisplayMode>() };
		for (int i = 0; EnumDisplaySettings(name, i, ref mode); i++)
		{
			if (mode.Depth == 32 && seen.Add((mode.Width, mode.Height, mode.Refresh)))
				list.Add(new DXDisplayMode(new Size(mode.Width, mode.Height), mode.Refresh));
		}
		if (list.Count == 0) list.Add(CurrentMode(index));
		return list;
	}
}
