using System.Drawing;
using System.IO;
using System.Linq;
using DXVision;
using TABMP.Game;
using TABMP.Net;

namespace TABMP.MP;

/// <summary>
/// A player's order, as the HUD state at the moment it was given: the selection (unit ids), what was under the mouse,
/// the command (by id) and its target, and the modifier keys held. It travels as a lockstep command and every PC
/// rebuilds this HUD state for the tick it runs at and executes the command from it (<see cref="Replay"/>), so the
/// game's own command code runs unchanged on every PC.
/// </summary>
public sealed class HudSnapshot
{
	public ulong[] Selection = new ulong[0];

	public ulong MouseEntity;

	public PointF MousePoint;

	public Point MouseCell;

	public int CommandId = -1;

	public Hud.Target Target;

	/// <summary>The "first call" argument of the HUD's execute (whether the game may ask for confirmation).</summary>
	public bool Flag;

	/// <summary>Modifier keys (bits 1 Shift, 2 Ctrl, 4 Alt), plus 256 = this player already played the order's marker and voice (instant feedback).</summary>
	public int Extra;

	/// <summary>Takes the HUD's current state.</summary>
	public static HudSnapshot Capture(object hud)
	{
		return new HudSnapshot
		{
			Selection = (from e in Hud.SelectedEntities()
				where !Ownership.On || Ownership.Of(e) < 0 || Ownership.Of(e) == (Session.Instance?.MyColony ?? 0)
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
		int num = binaryReader.CheckCount(binaryReader.ReadInt32(), 8);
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
