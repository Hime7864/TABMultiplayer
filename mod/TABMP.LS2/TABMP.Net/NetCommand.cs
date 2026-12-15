using System.Collections.Generic;
using System.IO;

namespace TABMP.Net;

/// <summary>
/// A player's command as it travels through the lockstep: who gave it, what kind (<see cref="TABMP.MP.CmdKind"/>), when,
/// a per-player sequence number, and the kind's data (e.g. a serialized <see cref="TABMP.MP.HudSnapshot"/>).
/// </summary>
public sealed class NetCommand
{
	public byte Player;

	public ushort Kind;

	/// <summary>Logical issue tick and rotating seat priority. Earlier recordings used local milliseconds.</summary>
	public long IssueTime;

	// Seats come from the agreed starting roster, not a local view of who is still connected.
	// Keep one player's orders together, in sequence, but rotate who gets the last word on simultaneous orders.
	internal static long IssueKey(long tick, int seat, int seats)
	{
		return tick * Config.MaxPlayers + (tick + seat) % seats;
	}

	internal static int Compare(NetCommand a, NetCommand b)
	{
		int order = a.IssueTime.CompareTo(b.IssueTime);
		if (order != 0) return order;
		order = a.Player.CompareTo(b.Player);
		return order != 0 ? order : a.Seq.CompareTo(b.Seq);
	}

	/// <summary>Per player, counts up (breaks ties; also seeds the command's random stream).</summary>
	public uint Seq;

	public byte[] Data;

	public void Write(BinaryWriter w)
	{
		w.Write(Player);
		w.Write(Kind);
		w.Write(IssueTime);
		w.Write(Seq);
		w.Write(Data.Length);
		w.Write(Data);
	}

	public static NetCommand Read(BinaryReader r)
	{
		NetCommand obj = new NetCommand
		{
			Player = r.ReadByte(),
			Kind = r.ReadUInt16(),
			IssueTime = r.ReadInt64(),
			Seq = r.ReadUInt32()
		};
		obj.Data = r.ReadBlock();
		return obj;
	}

	/// <summary>Writes a list (count as ushort, then each command).</summary>
	public static void WriteList(BinaryWriter w, List<NetCommand> l)
	{
		if (l.Count > ushort.MaxValue) throw new InvalidDataException("Too many commands for one tick.");
		w.Write((ushort)l.Count);
		foreach (NetCommand item in l)
		{
			item.Write(w);
		}
	}

	public static List<NetCommand> ReadList(BinaryReader r)
	{
		int num = r.ReadUInt16();
		List<NetCommand> list = new List<NetCommand>(num);
		for (int i = 0; i < num; i++)
		{
			list.Add(Read(r));
		}
		return list;
	}
}
