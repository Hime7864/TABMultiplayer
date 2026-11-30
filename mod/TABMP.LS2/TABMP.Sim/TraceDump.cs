using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using DXVision;
using TABMP.Game;

namespace TABMP.Sim;

/// <summary>
/// Writes the detail files of a --verbose run: tracedetail.bin (each tick's <see cref="Trace.TickTrace"/>), fields.bin
/// (with --fields: changed field values per unit), gridhashes.bin and activity.bin (the zombie noise grid's changes).
/// <see cref="DetailCompare"/> reads them.
/// </summary>
public static class TraceDump
{
	/// <summary>At most this many ticks of field / detail dumps per run (they get big).</summary>
	public static int FieldTicks = 20000;

	public static int DetailTicks = 20000;

	/// <summary>Write fields.bin too (--fields).</summary>
	public static bool Fields;

	/// <summary>The open files (null when closed).</summary>
	private static BinaryWriter _detail;

	private static BinaryWriter _fields;

	private static BinaryWriter _grids;

	private static BinaryWriter _activity;

	/// <summary>The noise grid as last written (only changes are written).</summary>
	private static int[,] _lastActivity;

	/// <summary>Field layouts by key ("Type|Component|..."), numbered as they are first written; and each type's layout.</summary>
	private static readonly Dictionary<string, int> _layouts = new Dictionary<string, int>();

	private static readonly Dictionary<Type, (string key, int id)> _typeLayout = new Dictionary<Type, (string, int)>();

	/// <summary>Each unit's field hashes and layout as last written (only changed fields are written).</summary>
	private static readonly Dictionary<ulong, ulong[]> _last = new Dictionary<ulong, ulong[]>();

	private static readonly Dictionary<ulong, int> _lastLayout = new Dictionary<ulong, int>();

	/// <summary>Ticks written.</summary>
	private static int _ticks;

	private static readonly object _lock = new object();

	/// <summary>Readable component type names, cached.</summary>
	private static readonly Dictionary<Type, string> _compKey = new Dictionary<Type, string>();

	/// <summary>Creates the detail files in the run folder.</summary>
	public static void Open(string dir)
	{
		Close();
		lock (_lock)
		{
			_detail = new BinaryWriter(new FileStream(Path.Combine(dir, "tracedetail.bin"), FileMode.Create, FileAccess.Write, FileShare.Read));
			if (Fields)
			{
				_fields = new BinaryWriter(new FileStream(Path.Combine(dir, "fields.bin"), FileMode.Create, FileAccess.Write, FileShare.Read));
			}
			_grids = new BinaryWriter(new FileStream(Path.Combine(dir, "gridhashes.bin"), FileMode.Create, FileAccess.Write, FileShare.Read));
			_activity = new BinaryWriter(new FileStream(Path.Combine(dir, "activity.bin"), FileMode.Create, FileAccess.Write, FileShare.Read));
			_lastActivity = null;
			_layouts.Clear();
			_typeLayout.Clear();
			_last.Clear();
			_lastLayout.Clear();
			_ticks = 0;
		}
		Log.Info($"Verbose detail dump on: trace detail for {DetailTicks} ticks" + (Fields ? $", every field for the first {FieldTicks} ticks" : " (no field dump; --fields adds it)"));
	}

	/// <summary>Flushes and closes the files.</summary>
	public static void Close()
	{
		lock (_lock)
		{
			try
			{
				_detail?.Flush();
				_detail?.Dispose();
			}
			catch
			{
			}
			try
			{
				_fields?.Flush();
				_fields?.Dispose();
			}
			catch
			{
			}
			try
			{
				_grids?.Flush();
				_grids?.Dispose();
			}
			catch
			{
			}
			try
			{
				_activity?.Flush();
				_activity?.Dispose();
			}
			catch
			{
			}
			_detail = null;
			_fields = null;
			_grids = null;
			_activity = null;
		}
	}

	/// <summary>The number of a unit's field layout (its type and components); <paramref name="names"/> is set when the layout is new and must be written.</summary>
	private static int LayoutFor(DXEntity e, out List<string> names)
	{
		names = null;
		StringBuilder stringBuilder = new StringBuilder(G.ReadableTypeName(e.GetType()) ?? e.GetType().FullName);
		List<DXComponent> components = e.Components;
		if (components != null)
		{
			foreach (DXComponent item in components)
			{
				if (item != null)
				{
					stringBuilder.Append('|').Append(G.ReadableTypeName(item.GetType()) ?? item.GetType().Name);
				}
			}
		}
		string text = stringBuilder.ToString();
		if (_layouts.TryGetValue(text, out var value))
		{
			return value;
		}
		value = _layouts.Count + 1;
		_layouts[text] = value;
		names = (from x in FieldTrace.Layout(e)
			select x.name).ToList();
		names.Add("[body] PhysicPosition");
		names.Add("[body] PhysicVelocity");
		_fields.Write((byte)1);
		_fields.Write(value);
		_fields.Write(text);
		_fields.Write(names.Count);
		foreach (string name in names)
		{
			_fields.Write(name);
		}
		return value;
	}

	/// <summary>Writes one tick's detail (and its fields, grid hash and noise grid changes).</summary>
	public static void Tick(long tick, List<DXEntity> shared)
	{
		lock (_lock)
		{
			if (_detail == null || !Config.Current.InDetailWindow(tick))
			{
				return;
			}
			_ticks++;
			try
			{
				if (_ticks <= DetailTicks)
				{
					Trace.TickTrace tickTrace = Trace.Get(tick);
					if (tickTrace != null)
					{
						byte[] array = Trace.Serialize(tickTrace);
						_detail.Write(tick);
						_detail.Write(array.Length);
						_detail.Write(array);
					}
				}
				if (_fields != null && _ticks <= FieldTicks)
				{
					WriteFields(tick, shared);
				}
				if (_ticks <= DetailTicks)
				{
					_grids.Write(tick);
					_grids.Write(GridSync.Hash());
					WriteActivity(tick);
				}
				if (_ticks % 30 == 0)
				{
					_detail.Flush();
					_fields?.Flush();
					_grids.Flush();
					_activity?.Flush();
				}
			}
			catch (Exception ex)
			{
				Log.Warn("Trace dump: " + ex.Message);
			}
		}
	}

	/// <summary>Writes the noise grid cells that changed this tick (all of them the first time).</summary>
	private static void WriteActivity(long tick)
	{
		if (_activity == null)
		{
			return;
		}
		int[,] array = Checksum.Activity(Hud.LevelState());
		if (array == null)
		{
			return;
		}
		int length = array.GetLength(0);
		int length2 = array.GetLength(1);
		bool flag = _lastActivity == null || _lastActivity.GetLength(0) != length || _lastActivity.GetLength(1) != length2;
		if (flag)
		{
			_lastActivity = new int[length, length2];
		}
		List<(int, int, int)> list = new List<(int, int, int)>();
		for (int i = 0; i < length; i++)
		{
			for (int j = 0; j < length2; j++)
			{
				int num = array[i, j];
				if (flag || num != _lastActivity[i, j])
				{
					list.Add((i, j, num));
					_lastActivity[i, j] = num;
				}
			}
		}
		_activity.Write(tick);
		_activity.Write(list.Count);
		foreach (var (num2, num3, value) in list)
		{
			_activity.Write((ushort)num2);
			_activity.Write((ushort)num3);
			_activity.Write(value);
		}
	}

	/// <summary>Writes the fields of the shared units that changed since the last tick (a unit's whole row when its layout changed).</summary>
	private static void WriteFields(long tick, List<DXEntity> shared)
	{
		bool flag = Config.Current.FieldsActive && Config.Current.Lean;
		List<(ulong, int, List<(int, ulong)>)> list = new List<(ulong, int, List<(int, ulong)>)>();
		List<ulong> list2 = new List<ulong>(256);
		foreach (DXEntity item2 in shared.OrderBy((DXEntity x) => x.ID))
		{
			if (item2.Disposed || !Trace.InScope(item2))
			{
				continue;
			}
			List<string> names;
			int num = LayoutFor(item2, out names);
			list2.Clear();
			int depth = ((flag && !Trace.IsPlayerEntity(item2)) ? 1 : 0);
			foreach (var (obj, fieldInfo, _) in FieldTrace.Layout(item2))
			{
				ulong item;
				try
				{
					item = FieldTrace.H(fieldInfo.GetValue(obj), depth);
				}
				catch
				{
					item = 2989uL;
				}
				list2.Add(item);
			}
			DXPhysicBody body = item2.Body;
			bool flag2 = body != null && body.Handle != IntPtr.Zero;
			list2.Add(flag2 ? FieldTrace.H(body.PhysicPosition) : 0);
			list2.Add(flag2 ? FieldTrace.H(body.PhysicVelocity) : 0);
			ulong[] array = list2.ToArray();
			ulong[] value;
			int value2;
			bool flag3 = !_last.TryGetValue(item2.ID, out value) || !_lastLayout.TryGetValue(item2.ID, out value2) || value2 != num || value.Length != array.Length;
			List<(int, ulong)> list3 = new List<(int, ulong)>();
			for (int i = 0; i < array.Length; i++)
			{
				if (flag3 || value[i] != array[i])
				{
					list3.Add((i, array[i]));
				}
			}
			_last[item2.ID] = array;
			_lastLayout[item2.ID] = num;
			if (flag3 || list3.Count > 0)
			{
				list.Add((item2.ID, num, list3));
			}
		}
		_fields.Write((byte)2);
		_fields.Write(tick);
		_fields.Write(list.Count);
		foreach (var (value3, value4, list4) in list)
		{
			_fields.Write(value3);
			_fields.Write(value4);
			_fields.Write(list4.Count);
			foreach (var (value5, value6) in list4)
			{
				_fields.Write(value5);
				_fields.Write(value6);
			}
		}
	}
}
