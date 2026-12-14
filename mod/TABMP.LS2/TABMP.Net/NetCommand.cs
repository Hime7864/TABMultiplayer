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

	/// <summary>When it was given, on the giver's clock (ms). Commands of one tick run in (IssueTime, Player, Seq) order on every PC.</summary>
	public long IssueTime;

	/// <summary>Per player, counts up (breaks ties; also seeds the command's random stream).</summary>
	public uint Seq;

	public byte[] Data;

	/// <summary>Not sent: the hint sync's host ran it and its game refused it (a building not placed, a unit it couldn't
	/// afford), so the joining players don't run it (see <see cref="TABMP.MP.HintSync.AfterCommands"/>).</summary>
	public bool Refused;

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
