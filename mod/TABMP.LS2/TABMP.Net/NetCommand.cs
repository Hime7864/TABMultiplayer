using System.Collections.Generic;
using System.IO;

namespace TABMP.Net;

public sealed class NetCommand
{
	public byte Player;

	public ushort Kind;

	public long IssueTime;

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
		int count = r.ReadInt32();
		obj.Data = r.ReadBytes(count);
		return obj;
	}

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
