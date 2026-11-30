using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using DXVision;
using TABMP.Game;

namespace TABMP.Sim;

/// <summary>
/// The per-tick trace (--verbose / --draw-trace): every random draw is hashed under the reseed key it was drawn in
/// (the entity, command or system - see <see cref="SimContext.Reseed"/>), with the call site of draws from self-seeded
/// randoms, and (in detail ticks) every shared unit's position, angle and animation state is hashed. Two runs' traces
/// show the first tick and the first unit whose random numbers or state went apart - usually right at the cause.
/// </summary>
public static class Trace
{
	/// <summary>One tick's trace: draw hashes and counts per key, native draws per key with their site, state hashes per unit, names.</summary>
	public sealed class TickTrace
	{
		public long Tick;

		public Dictionary<ulong, ulong> Draws = new Dictionary<ulong, ulong>();

		public Dictionary<ulong, int> DrawCounts = new Dictionary<ulong, int>();

		public Dictionary<ulong, int> Native = new Dictionary<ulong, int>();

		public Dictionary<ulong, string> NativeSites = new Dictionary<ulong, string>();

		public Dictionary<ulong, ulong> States = new Dictionary<ulong, ulong>();

		public Dictionary<ulong, string> Names = new Dictionary<ulong, string>();

		public Dictionary<ulong, string> DrawSites = new Dictionary<ulong, string>();

		public ulong Hash;
	}

	public static bool Enabled;

	private static readonly object _lock = new object();

	private static TickTrace _cur;

	private static readonly Dictionary<long, TickTrace> _recent = new Dictionary<long, TickTrace>();

	private static readonly Queue<long> _order = new Queue<long>();

	[ThreadStatic]
	private static ulong _ctx;

	public static bool DrawSites = true;

	public static volatile HashSet<ulong> PlayerScope;

	private static PropertyInfo _team;

	private static FieldInfo _spriteAnim;

	private static FieldInfo _spriteStart;

	private static MethodInfo _getSprite;

	private static readonly Dictionary<Type, FieldInfo[]> _animFields = new Dictionary<Type, FieldInfo[]>();

	/// <summary>Sets the key the following draws belong to (called by Reseed).</summary>
	public static void Context(ulong a, ulong b)
	{
		_ctx = a;
	}

	public static void BeginTick(long tick)
	{
		if (!Enabled)
		{
			return;
		}
		lock (_lock)
		{
			_cur = new TickTrace
			{
				Tick = tick
			};
		}
	}

	/// <summary>Records a draw from the main stream under the current key.</summary>
	public static void Draw(uint value)
	{
		TickTrace cur = _cur;
		if (cur == null || SimContext.IsPrivate(_ctx))
		{
			return;
		}
		int value3;
		lock (_lock)
		{
			cur.Draws.TryGetValue(_ctx, out var value2);
			cur.Draws[_ctx] = (value2 ^ value) * 1099511628211L + 1;
			cur.DrawCounts.TryGetValue(_ctx, out value3);
			cur.DrawCounts[_ctx] = value3 + 1;
		}
		if (!DrawSites || value3 >= 6 || !CtxInScope(_ctx))
		{
			return;
		}
		string text = Site();
		lock (_lock)
		{
			cur.DrawSites.TryGetValue(_ctx, out var value4);
			if (value4 == null)
			{
				cur.DrawSites[_ctx] = text;
			}
			else if (!value4.Contains(text) && value4.Length < 600)
			{
				cur.DrawSites[_ctx] = value4 + " | " + text;
			}
		}
	}

	private static string Site()
	{
		return SiteOf(4, 3);
	}

	/// <summary>The calling game methods (up to <paramref name="max"/> frames, decompiled names) - where a draw or id came from.</summary>
	public static string SiteOf(int max, int skip = 2)
	{
		try
		{
			StackTrace stackTrace = new StackTrace(skip, fNeedFileInfo: false);
			List<string> list = new List<string>();
			StackFrame[] array = stackTrace.GetFrames() ?? new StackFrame[0];
			for (int i = 0; i < array.Length; i++)
			{
				MethodBase method = array[i].GetMethod();
				Type type = method?.DeclaringType;
				if (!(type == null) && (type.Namespace == null || (!type.Namespace.StartsWith("TABMP") && !type.Namespace.StartsWith("HarmonyLib"))) && !(type == typeof(DXRandom)) && !type.Name.StartsWith("DMD") && !method.Name.Contains("_Patch"))
				{
					string text = G.ReadableTypeName(type) ?? type.Name;
					list.Add(text.Substring(text.LastIndexOf('.') + 1) + "." + G.ReadableMethodName(method));
					if (list.Count >= max)
					{
						break;
					}
				}
			}
			return string.Join(" < ", list);
		}
		catch
		{
			return "?";
		}
	}

	/// <summary>Records a draw from a self-seeded random, with its call site (in detail ticks).</summary>
	public static void NativeDraw()
	{
		TickTrace cur = _cur;
		if (cur == null || SimContext.IsPrivate(_ctx))
		{
			return;
		}
		string text = (CtxInScope(_ctx) ? Site() : null);
		lock (_lock)
		{
			cur.Native.TryGetValue(_ctx, out var value);
			cur.Native[_ctx] = value + 1;
			if (text != null)
			{
				cur.NativeSites.TryGetValue(_ctx, out var value2);
				if (value2 == null)
				{
					cur.NativeSites[_ctx] = text;
				}
				else if (!value2.Contains(text) && value2.Length < 600)
				{
					cur.NativeSites[_ctx] = value2 + " | " + text;
				}
			}
		}
	}

	/// <summary>A unit or building of the player's (not a zombie or neutral).</summary>
	public static bool IsPlayerEntity(DXEntity e)
	{
		if (!Hud.ZXEntityType.IsInstanceOfType(e))
		{
			return false;
		}
		if (_team == null)
		{
			_team = Hud.ZXEntityType.GetProperty("Team");
		}
		try
		{
			return Convert.ToInt32(_team.GetValue(e)) == 0;
		}
		catch
		{
			return false;
		}
	}

	/// <summary>The unit is traced in detail (the --fields-player / --fields-active scope, or everything).</summary>
	public static bool InScope(DXEntity e)
	{
		return PlayerScope?.Contains(e.ID) ?? true;
	}

	private static bool CtxInScope(ulong ctx)
	{
		return PlayerScope?.Contains(ctx) ?? true;
	}

	/// <summary>A detail tick ends: hashes every traced unit's state and makes the tick's trace hash.</summary>
	public static void EndTick(List<DXEntity> shared)
	{
		TickTrace cur = _cur;
		if (cur == null)
		{
			return;
		}
		try
		{
			if (_getSprite == null)
			{
				_getSprite = G.M("ZX.Entities.ZXEntity::method_4");
				_spriteAnim = G.F("ZX.Components.CSprite::spriteAnimation_0");
				_spriteStart = G.F("ZX.Components.CSprite::int_1");
			}
			foreach (DXEntity item in shared)
			{
				if (item.Disposed || !InScope(item))
				{
					continue;
				}
				ulong num = 1469598103934665603uL;
				PointF position = item.Position;
				num = (num ^ (uint)BitConverter.ToInt32(BitConverter.GetBytes(position.X), 0)) * 1099511628211L;
				num = (num ^ (uint)BitConverter.ToInt32(BitConverter.GetBytes(position.Y), 0)) * 1099511628211L;
				num = (num ^ (uint)BitConverter.ToInt32(BitConverter.GetBytes(item.Angle), 0)) * 1099511628211L;
				object obj = _getSprite.Invoke(item, null);
				if (obj != null)
				{
					object value = _spriteAnim.GetValue(obj);
					if (value != null)
					{
						Type type = value.GetType();
						if (!_animFields.TryGetValue(type, out var value2))
						{
							value2 = (_animFields[type] = type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic));
						}
						FieldInfo[] array = value2;
						for (int i = 0; i < array.Length; i++)
						{
							object value3 = array[i].GetValue(value);
							num = (num ^ FieldTrace.H(value3)) * 1099511628211L;
						}
					}
					num = (num ^ (ulong)(int)_spriteStart.GetValue(obj)) * 1099511628211L;
				}
				cur.States[item.ID] = num;
				cur.Names[item.ID] = G.ReadableTypeName(item.GetType()) ?? item.GetType().Name;
			}
		}
		catch (Exception ex)
		{
			Log.Warn("Trace state: " + ex.Message);
		}
		lock (_lock)
		{
			ulong num2 = 1469598103934665603uL;
			foreach (KeyValuePair<ulong, ulong> item2 in cur.States.OrderBy((KeyValuePair<ulong, ulong> k) => k.Key))
			{
				num2 = (((num2 ^ item2.Key) * 1099511628211L) ^ item2.Value) * 1099511628211L;
			}
			foreach (KeyValuePair<ulong, ulong> item3 in cur.Draws.OrderBy((KeyValuePair<ulong, ulong> k) => k.Key))
			{
				num2 = (((num2 ^ item3.Key) * 1099511628211L) ^ item3.Value) * 1099511628211L;
			}
			cur.Hash = num2;
			_recent[cur.Tick] = cur;
			_order.Enqueue(cur.Tick);
			while (_order.Count > 90)
			{
				_recent.Remove(_order.Dequeue());
			}
			_cur = null;
		}
	}

	/// <summary>A non-detail tick ends: only the draws.</summary>
	public static TickTrace EndDraws()
	{
		lock (_lock)
		{
			TickTrace cur = _cur;
			_cur = null;
			return cur;
		}
	}

	public static TickTrace Get(long tick)
	{
		lock (_lock)
		{
			TickTrace value;
			return _recent.TryGetValue(tick, out value) ? value : null;
		}
	}

	public static void Clear()
	{
		lock (_lock)
		{
			_recent.Clear();
			_order.Clear();
			_cur = null;
		}
	}

	private static bool Keep(ulong ctx)
	{
		HashSet<ulong> playerScope = PlayerScope;
		if (playerScope == null)
		{
			return true;
		}
		uint num = (uint)(ctx >> 32);
		if (num >= 2147483643 && num <= 2147483646)
		{
			return playerScope.Contains(ctx);
		}
		return true;
	}

	public static byte[] Serialize(TickTrace t)
	{
		using MemoryStream memoryStream = new MemoryStream();
		using BinaryWriter binaryWriter = new BinaryWriter(memoryStream);
		binaryWriter.Write(t.Tick);
		binaryWriter.Write(t.Hash);
		List<KeyValuePair<ulong, ulong>> list = t.Draws.Where((KeyValuePair<ulong, ulong> kv) => Keep(kv.Key)).ToList();
		List<KeyValuePair<ulong, int>> list2 = t.Native.Where((KeyValuePair<ulong, int> kv) => Keep(kv.Key)).ToList();
		List<KeyValuePair<ulong, string>> list3 = t.DrawSites.Where((KeyValuePair<ulong, string> kv) => Keep(kv.Key)).ToList();
		binaryWriter.Write(list.Count);
		foreach (KeyValuePair<ulong, ulong> item in list)
		{
			binaryWriter.Write(item.Key);
			binaryWriter.Write(item.Value);
			t.DrawCounts.TryGetValue(item.Key, out var value);
			binaryWriter.Write(value);
		}
		binaryWriter.Write(list2.Count);
		foreach (KeyValuePair<ulong, int> item2 in list2)
		{
			binaryWriter.Write(item2.Key);
			binaryWriter.Write(item2.Value);
			t.NativeSites.TryGetValue(item2.Key, out var value2);
			binaryWriter.Write(value2 ?? "");
		}
		binaryWriter.Write(t.States.Count);
		foreach (KeyValuePair<ulong, ulong> state in t.States)
		{
			binaryWriter.Write(state.Key);
			binaryWriter.Write(state.Value);
		}
		binaryWriter.Write(list3.Count);
		foreach (KeyValuePair<ulong, string> item3 in list3)
		{
			binaryWriter.Write(item3.Key);
			binaryWriter.Write(item3.Value ?? "");
		}
		binaryWriter.Flush();
		return memoryStream.ToArray();
	}

	public static TickTrace Deserialize(byte[] b)
	{
		BinaryReader binaryReader = new BinaryReader(new MemoryStream(b));
		TickTrace tickTrace = new TickTrace
		{
			Tick = binaryReader.ReadInt64(),
			Hash = binaryReader.ReadUInt64()
		};
		int num = binaryReader.ReadInt32();
		for (int i = 0; i < num; i++)
		{
			ulong key = binaryReader.ReadUInt64();
			tickTrace.Draws[key] = binaryReader.ReadUInt64();
			tickTrace.DrawCounts[key] = binaryReader.ReadInt32();
		}
		num = binaryReader.ReadInt32();
		for (int j = 0; j < num; j++)
		{
			ulong key2 = binaryReader.ReadUInt64();
			tickTrace.Native[key2] = binaryReader.ReadInt32();
			tickTrace.NativeSites[key2] = binaryReader.ReadString();
		}
		num = binaryReader.ReadInt32();
		for (int k = 0; k < num; k++)
		{
			tickTrace.States[binaryReader.ReadUInt64()] = binaryReader.ReadUInt64();
		}
		return tickTrace;
	}

	private static string Ctx(ulong k, TickTrace mine)
	{
		if (!mine.Names.TryGetValue(k, out var value))
		{
			return $"ctx {k:X}";
		}
		return $"{value}#{k:X}";
	}

	/// <summary>Where two traces of the same tick differ: keys whose draws, native draws or state differ.</summary>
	public static string Diff(TickTrace mine, TickTrace theirs)
	{
		StringBuilder stringBuilder = new StringBuilder();
		stringBuilder.Append($"Trace diff at tick {mine.Tick} (mine {mine.Hash:X16} theirs {theirs.Hash:X16})\n");
		int num = 0;
		foreach (ulong item in from x in mine.Draws.Keys.Union(theirs.Draws.Keys)
			orderby x
			select x)
		{
			mine.Draws.TryGetValue(item, out var value);
			theirs.Draws.TryGetValue(item, out var value2);
			if (value != value2)
			{
				mine.DrawCounts.TryGetValue(item, out var value3);
				theirs.DrawCounts.TryGetValue(item, out var value4);
				if (num++ < 40)
				{
					stringBuilder.Append($"  random draws differ for {Ctx(item, mine)}: mine {value3} theirs {value4}\n");
				}
			}
		}
		stringBuilder.Append($"  ({num} contexts with different random draws)\n");
		num = 0;
		foreach (ulong item2 in from x in mine.Native.Keys.Union(theirs.Native.Keys)
			orderby x
			select x)
		{
			mine.Native.TryGetValue(item2, out var value5);
			theirs.Native.TryGetValue(item2, out var value6);
			if (value5 != value6 && num++ < 20)
			{
				mine.NativeSites.TryGetValue(item2, out var value7);
				theirs.NativeSites.TryGetValue(item2, out var value8);
				stringBuilder.Append($"  native generator draws differ for {Ctx(item2, mine)}: mine {value5} theirs {value6}\n      mine from: {value7}\n      theirs from: {value8}\n");
			}
		}
		num = 0;
		foreach (ulong item3 in from x in mine.States.Keys.Union(theirs.States.Keys)
			orderby x
			select x)
		{
			ulong value9;
			bool flag = mine.States.TryGetValue(item3, out value9);
			ulong value10;
			bool flag2 = theirs.States.TryGetValue(item3, out value10);
			if ((!(flag && flag2) || value9 != value10) && num++ < 40)
			{
				stringBuilder.Append("  state differs for " + Ctx(item3, mine) + (flag ? "" : " (missing here)") + (flag2 ? "" : " (missing there)") + "\n");
			}
		}
		stringBuilder.Append($"  ({num} entities with different position/animation state)\n");
		return stringBuilder.ToString();
	}
}
