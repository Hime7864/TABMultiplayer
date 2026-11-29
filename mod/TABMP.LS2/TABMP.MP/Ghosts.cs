using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Reflection;
using DXVision;
using TABMP.Game;

namespace TABMP.MP;

public static class Ghosts
{
	private struct State
	{
		public bool On;

		public string Type;

		public RectangleF Area;

		public bool Valid;

		public ulong Bad0;

		public ulong Bad1;
	}

	private sealed class Remote
	{
		public State S;

		public double At;

		public DXObject Foot;

		public DXObject[,] Tiles;
	}

	private static State _sent;

	private static double _sentAt;

	private static FieldInfo _fCmd;

	private static FieldInfo _fCursor;

	private static FieldInfo _fTiles;

	private static PropertyInfo _pValid;

	public static int Sent;

	public static int Received;

	private static readonly Dictionary<int, Remote> _remote = new Dictionary<int, Remote>();

	private static readonly object _lock = new object();

	private static readonly Stopwatch _clock = Stopwatch.StartNew();

	private static DXImage _tileImage;

	private static DXObject _tileModel;

	private static readonly HashSet<string> _logged = new HashSet<string>();

	private static double Now => _clock.Elapsed.TotalMilliseconds;

	public static void Frame(Session s)
	{
		try
		{
			Capture(s);
		}
		catch (Exception e)
		{
			LogOnce("capture", e);
		}
		try
		{
			Draw(s);
		}
		catch (Exception e2)
		{
			LogOnce("draw", e2);
		}
	}

	private static void Capture(Session s)
	{
		double now = Now;
		State s2 = default(State);
		object obj = Hud.Current();
		if (obj != null)
		{
			_fCmd = _fCmd ?? G.F("Class54::zxcommand_0");
			_fCursor = _fCursor ?? G.F("Class54::ocellAreaCursor_0");
			object value = _fCmd.GetValue(obj);
			DXObject dXObject = _fCursor.GetValue(obj) as DXObject;
			if (value != null && dXObject != null && dXObject.Scene != null && Hud.IsPlacement(value))
			{
				Type type = value.GetType().GetProperty("EntityType")?.GetValue(value) as Type;
				if (type != null)
				{
					_pValid = _pValid ?? dXObject.GetType().GetProperty("IsValid", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
					State state = default(State);
					state.On = true;
					state.Type = type.FullName;
					state.Area = dXObject.Area;
					state.Valid = _pValid == null || (bool)_pValid.GetValue(dXObject);
					s2 = state;
					try
					{
						_fTiles = _fTiles ?? G.F("ZX.GUI.OCellAreaCursor::dxobject_4");
						if (_fTiles.GetValue(dXObject) is DXObject[,] array)
						{
							if (_tileImage == null)
							{
								_tileModel = array[0, 0];
								_tileImage = _tileModel?.Image;
							}
							int num = Math.Min(10, (int)Math.Round(s2.Area.Width));
							int num2 = Math.Min(10, (int)Math.Round(s2.Area.Height));
							for (int i = 0; i < num; i++)
							{
								for (int j = 0; j < num2; j++)
								{
									if (array[i, j] != null && array[i, j].HueRotation != 0f)
									{
										SetBad(ref s2, i * 10 + j);
									}
								}
							}
						}
					}
					catch (Exception e)
					{
						LogOnce("tiles", e);
					}
				}
			}
		}
		bool num3;
		if (s2.On == _sent.On && (!s2.On || (!(s2.Type != _sent.Type) && !(s2.Area != _sent.Area) && s2.Valid == _sent.Valid && s2.Bad0 == _sent.Bad0 && s2.Bad1 == _sent.Bad1)))
		{
			if (!s2.On)
			{
				return;
			}
			num3 = !(now - _sentAt > 1000.0);
		}
		else
		{
			num3 = now - _sentAt < 100.0;
		}
		if (!num3)
		{
			_sent = s2;
			_sentAt = now;
			s.CoopSendGhost(s.Me, s2.On, s2.Type ?? "", s2.Area, s2.Valid, s2.Bad0, s2.Bad1);
			Sent++;
		}
	}

	public static void OnMessage(int player, bool on, string type, RectangleF area, bool valid, ulong bad0, ulong bad1)
	{
		if (player < 0 || player > 7 || (on && (area.Width <= 0f || area.Height <= 0f || area.Width > 20f || area.Height > 20f || float.IsNaN(area.X) || float.IsNaN(area.Y) || Math.Abs(area.X) > 4096f || Math.Abs(area.Y) > 4096f)))
		{
			return;
		}
		lock (_lock)
		{
			if (!_remote.TryGetValue(player, out var value))
			{
				value = (_remote[player] = new Remote());
			}
			value.S = new State
			{
				On = on,
				Type = type,
				Area = area,
				Valid = valid,
				Bad0 = bad0,
				Bad1 = bad1
			};
			value.At = Now;
		}
		Received++;
	}

	private static bool Shown(Session s)
	{
		if (s.Cfg.ShowGhosts)
		{
			return s.Cfg.OrderMarkers;
		}
		return false;
	}

	private static void Draw(Session s)
	{
		DXIsometricGridObject current = DXIsometricGridObject.Current;
		lock (_lock)
		{
			foreach (KeyValuePair<int, Remote> item in _remote)
			{
				Remote value = item.Value;
				if (!Shown(s) || current == null || !value.S.On || !(Now - value.At < 1500.0) || item.Key == s.Me)
				{
					Hide(value);
					continue;
				}
				if (value.Foot == null)
				{
					value.Foot = NativeGhost(out value.Tiles);
				}
				if (value.Foot.Scene == null)
				{
					current.IsometricMiddle.AddObject(value.Foot);
				}
				value.Foot.Area = value.S.Area;
				int num = Math.Min(10, (int)Math.Round(value.S.Area.Width));
				int num2 = Math.Min(10, (int)Math.Round(value.S.Area.Height));
				for (int i = 0; i < 10; i++)
				{
					for (int j = 0; j < 10; j++)
					{
						DXObject dXObject = value.Tiles[i, j];
						if (dXObject.Visible = i < num && j < num2)
						{
							dXObject.HueRotation = ((value.S.Valid && !IsBad(value.S, i * 10 + j)) ? 0f : (-80f));
						}
					}
				}
				value.Foot.Visible = true;
			}
		}
	}

	private static DXImage TileImage()
	{
		if (_tileImage != null)
		{
			return _tileImage;
		}
		try
		{
			object obj = Hud.Current();
			_fCursor = _fCursor ?? G.F("Class54::ocellAreaCursor_0");
			_fTiles = _fTiles ?? G.F("ZX.GUI.OCellAreaCursor::dxobject_4");
			object obj2 = ((obj != null) ? _fCursor.GetValue(obj) : null);
			if (obj2 != null && _fTiles.GetValue(obj2) is DXObject[,] array)
			{
				_tileModel = array[0, 0];
				_tileImage = _tileModel?.Image;
			}
		}
		catch (Exception e)
		{
			LogOnce("tile image", e);
		}
		if (_tileImage == null)
		{
			LogOnce("tile image", new Exception("the game's cursor tile image wasn't found - plain green tiles"));
		}
		return _tileImage;
	}

	private static DXObject NativeGhost(out DXObject[,] tiles)
	{
		DXImage dXImage = TileImage();
		DXObject dXObject = new DXObject("_TABMPGhost")
		{
			Size = new SizeF(1f, 1f),
			InheritImageAttributes = false
		};
		tiles = new DXObject[10, 10];
		for (int i = 0; i < 10; i++)
		{
			for (int j = 0; j < 10; j++)
			{
				DXObject dXObject2 = new DXObject
				{
					X = i,
					Y = j,
					Size = new SizeF(1f, 1f),
					InheritImageAttributes = false,
					Opacity = 0.7f,
					Saturation = 2f,
					BlendMode = DXObject.TBlendMode.Normal
				};
				if (dXImage != null && _tileModel != null)
				{
					dXObject2.Image = dXImage;
					dXObject2.ImageArea = _tileModel.ImageArea;
					dXObject2.ImageAreaFactor = _tileModel.ImageAreaFactor;
				}
				else
				{
					dXObject2.Image = DXImage.FromColor(Color.FromArgb(160, 90, 255, 60));
				}
				tiles[i, j] = dXObject2;
				dXObject.AddObject(dXObject2);
			}
		}
		DXClip dXClip = dXObject.Animation.NewClip(loop: true);
		dXClip.NewTransition(1000).RangeOpacity = new DXRange<float?>(1f, 0.8f);
		dXClip.NewTransition(1000).RangeOpacity = new DXRange<float?>(0.8f, 1f);
		dXObject.Animation.FollowGameSpeed = false;
		return dXObject;
	}

	private static void SetBad(ref State s, int k)
	{
		if (k < 64)
		{
			s.Bad0 |= (ulong)(1L << k);
		}
		else
		{
			s.Bad1 |= (ulong)(1L << k - 64);
		}
	}

	private static bool IsBad(State s, int k)
	{
		if (k >= 64)
		{
			return (s.Bad1 & (ulong)(1L << k - 64)) != 0;
		}
		return (s.Bad0 & (ulong)(1L << k)) != 0;
	}

	private static void Hide(Remote r)
	{
		if (r.Foot != null)
		{
			r.Foot.Visible = false;
		}
	}

	public static void Reset()
	{
		lock (_lock)
		{
			foreach (Remote value in _remote.Values)
			{
				try
				{
					value.Foot?.RemoveFromParent();
				}
				catch
				{
				}
			}
			_remote.Clear();
		}
		_sent = default(State);
		_sentAt = 0.0;
	}

	private static void LogOnce(string what, Exception e)
	{
		if (_logged.Add(what))
		{
			Log.Warn("Ghosts (" + what + "): " + e.Message);
		}
	}

	public static void Write(BinaryWriter w, int player, bool on, string type, RectangleF a, bool valid, ulong bad0, ulong bad1)
	{
		w.Write((byte)player);
		w.Write(on);
		w.Write(type ?? "");
		w.Write(a.X);
		w.Write(a.Y);
		w.Write(a.Width);
		w.Write(a.Height);
		w.Write(valid);
		w.Write(bad0);
		w.Write(bad1);
	}

	public static void Read(BinaryReader r, out int player, out bool on, out string type, out RectangleF a, out bool valid, out ulong bad0, out ulong bad1)
	{
		player = r.ReadByte();
		on = r.ReadBoolean();
		type = r.ReadString();
		if (type.Length > 200)
		{
			type = "";
		}
		a = new RectangleF(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
		valid = r.ReadBoolean();
		bad0 = r.ReadUInt64();
		bad1 = r.ReadUInt64();
	}
}
