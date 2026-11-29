using System.Drawing;
using System.IO;
using System.Linq;
using DXVision;
using TABMP.Game;

namespace TABMP.MP;

public sealed class HudSnapshot
{
	public ulong[] Selection = new ulong[0];

	public ulong MouseEntity;

	public PointF MousePoint;

	public Point MouseCell;

	public int CommandId = -1;

	public Hud.Target Target;

	public bool Flag;

	public int Extra;

	public static HudSnapshot Capture(object hud)
	{
		return new HudSnapshot
		{
			Selection = (from e in Hud.SelectedEntities()
				select e.ID).ToArray(),
			MouseEntity = ((Hud.F_MouseEntity.GetValue(hud) as DXEntity)?.ID ?? 0),
			MousePoint = (PointF)Hud.F_MousePoint.GetValue(hud),
			MouseCell = (Point)Hud.F_MouseCell.GetValue(hud),
			CommandId = Hud.CommandId(Hud.F_Command.GetValue(hud)),
			Target = Hud.ReadTarget(Hud.F_Target.GetValue(hud)),
			Extra = Replay.ModifierBits()
		};
	}

	public byte[] Serialize()
	{
		using MemoryStream memoryStream = new MemoryStream();
		using BinaryWriter binaryWriter = new BinaryWriter(memoryStream);
		binaryWriter.Write(Selection.Length);
		ulong[] selection = Selection;
		foreach (ulong value in selection)
		{
			binaryWriter.Write(value);
		}
		binaryWriter.Write(MouseEntity);
		binaryWriter.Write(MousePoint.X);
		binaryWriter.Write(MousePoint.Y);
		binaryWriter.Write(MouseCell.X);
		binaryWriter.Write(MouseCell.Y);
		binaryWriter.Write(CommandId);
		binaryWriter.Write(Target.Entity);
		binaryWriter.Write(Target.Pos.X);
		binaryWriter.Write(Target.Pos.Y);
		binaryWriter.Write(Target.Size.Width);
		binaryWriter.Write(Target.Size.Height);
		binaryWriter.Write(Target.Origin.X);
		binaryWriter.Write(Target.Origin.Y);
		binaryWriter.Write(Flag);
		binaryWriter.Write(Extra);
		binaryWriter.Flush();
		return memoryStream.ToArray();
	}

	public static HudSnapshot Deserialize(byte[] data)
	{
		BinaryReader binaryReader = new BinaryReader(new MemoryStream(data));
		HudSnapshot hudSnapshot = new HudSnapshot();
		int num = binaryReader.ReadInt32();
		hudSnapshot.Selection = new ulong[num];
		for (int i = 0; i < num; i++)
		{
			hudSnapshot.Selection[i] = binaryReader.ReadUInt64();
		}
		hudSnapshot.MouseEntity = binaryReader.ReadUInt64();
		hudSnapshot.MousePoint = new PointF(binaryReader.ReadSingle(), binaryReader.ReadSingle());
		hudSnapshot.MouseCell = new Point(binaryReader.ReadInt32(), binaryReader.ReadInt32());
		hudSnapshot.CommandId = binaryReader.ReadInt32();
		hudSnapshot.Target.Entity = binaryReader.ReadUInt64();
		hudSnapshot.Target.Pos = new PointF(binaryReader.ReadSingle(), binaryReader.ReadSingle());
		hudSnapshot.Target.Size = new SizeF(binaryReader.ReadSingle(), binaryReader.ReadSingle());
		hudSnapshot.Target.Origin = new PointF(binaryReader.ReadSingle(), binaryReader.ReadSingle());
		hudSnapshot.Flag = binaryReader.ReadBoolean();
		hudSnapshot.Extra = binaryReader.ReadInt32();
		return hudSnapshot;
	}

	public override string ToString()
	{
		return $"sel={Selection.Length} cmd={CommandId} tgt={Target.Entity:X}/{Target.Pos} mouse={MouseEntity:X}/{MousePoint} flag={Flag}";
	}
}
