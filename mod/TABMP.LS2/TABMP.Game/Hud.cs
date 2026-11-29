using System;
using System.Collections;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Reflection;
using DXVision;

namespace TABMP.Game;

public static class Hud
{
	public struct Target
	{
		public ulong Entity;

		public PointF Pos;

		public SizeF Size;

		public PointF Origin;
	}

	public static Type HudType;

	public static Type SelectableType;

	public static Type CommandType;

	public static Type CommandTargetType;

	public static Type ZXEntityType;

	public static Type LevelStateType;

	public static MethodInfo GetHud;

	public static MethodInfo ExecuteCommand;

	public static MethodInfo RightClick;

	public static MethodInfo CommandById;

	public static FieldInfo SelectionSet;

	public static FieldInfo F_Command;

	public static FieldInfo F_Target;

	public static FieldInfo F_MouseEntity;

	public static FieldInfo F_MousePoint;

	public static FieldInfo F_Bool4;

	public static FieldInfo F_Reentry;

	public static FieldInfo F_MouseCell;

	public static FieldInfo T_EntityRef;

	public static FieldInfo T_Pos;

	public static FieldInfo T_Size;

	public static FieldInfo T_Origin;

	public static PropertyInfo Ref_IDEntity;

	public static PropertyInfo Cmd_ID;

	public static PropertyInfo Sel_Entity;

	public static MethodInfo LevelStateCurrent;

	public static MethodInfo RepairAll;

	private static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, PropertyInfo> _slotProps = new System.Collections.Concurrent.ConcurrentDictionary<Type, PropertyInfo>();   // 0.12.4: read from the parallel capture

	private static MethodInfo _commandable;

	private static PropertyInfo _available;

	public static void Init()
	{
		HudType = G.T("Class54");
		SelectableType = G.T("ZX.Components.CSelectable");
		CommandType = G.T("ZX.Commands.ZXCommand");
		CommandTargetType = G.T("ZX.Commands.ZXCommandTarget");
		ZXEntityType = G.T("ZX.Entities.ZXEntity");
		LevelStateType = G.T("ZX.ZXLevelState");
		GetHud = G.M("Class54::smethod_1");
		RepairAll = G.M("Class54::method_12");
		ExecuteCommand = G.M("Class54::method_60");
		RightClick = G.M("Class54::method_40");
		CommandById = G.M("ZX.Commands.ZXCommand::smethod_3");
		LevelStateCurrent = G.M("ZX.ZXLevelState::smethod_0");
		SelectionSet = G.F("ZX.Components.CSelectable::dxconcurrentHashSet_0");
		F_Command = G.F("Class54::zxcommand_0");
		F_Target = G.F("Class54::zxcommandTarget_0");
		F_MouseEntity = G.F("Class54::dxentity_0");
		F_MousePoint = G.F("Class54::pointF_0");
		F_MouseCell = G.F("Class54::point_1");
		F_Bool4 = G.F("Class54::bool_4");
		F_Reentry = G.F("Class54::bool_11");
		T_EntityRef = G.F("ZX.Commands.ZXCommandTarget::dxentityRef_0");
		T_Pos = G.F("ZX.Commands.ZXCommandTarget::pointF_0");
		T_Size = G.F("ZX.Commands.ZXCommandTarget::sizeF_0");
		T_Origin = G.F("ZX.Commands.ZXCommandTarget::pointF_1");
		Ref_IDEntity = T_EntityRef.FieldType.GetProperty("IDEntity");
		Cmd_ID = CommandType.GetProperty("ID", BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
		Sel_Entity = typeof(DXComponent).GetProperty("Entity", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
	}

	public static object Current()
	{
		return GetHud.Invoke(null, null);
	}

	public static object LevelState()
	{
		return LevelStateCurrent.Invoke(null, null);
	}

	public static List<DXEntity> SelectedEntities()
	{
		object value = SelectionSet.GetValue(null);
		IEnumerable obj = (IEnumerable)value.GetType().GetMethod("ToList").Invoke(value, null);
		List<DXEntity> list = new List<DXEntity>();
		foreach (object item2 in obj)
		{
			if (Sel_Entity.GetValue(item2) is DXEntity item)
			{
				list.Add(item);
			}
		}
		return list;
	}

	public static object MakeSelectionSet(IEnumerable<DXEntity> entities)
	{
		object obj = Activator.CreateInstance(SelectionSet.FieldType);
		MethodInfo method = SelectionSet.FieldType.GetMethod("Add");
		MethodInfo methodInfo = typeof(DXEntity).GetMethods(BindingFlags.Instance | BindingFlags.Public).First((MethodInfo m) => m.Name == "GetComponent" && m.IsGenericMethodDefinition && m.GetParameters().Length == 0).MakeGenericMethod(SelectableType);
		foreach (DXEntity entity in entities)
		{
			object obj2 = methodInfo.Invoke(entity, null);
			if (obj2 != null)
			{
				method.Invoke(obj, new object[1] { obj2 });
			}
		}
		return obj;
	}

	public static int CommandId(object cmd)
	{
		if (cmd == null)
		{
			return -1;
		}
		int num = (int)Cmd_ID.GetValue(cmd);
		Type type = cmd.GetType();
		if (!_slotProps.TryGetValue(type, out var value))
		{
			value = type.GetProperty("NSlot", BindingFlags.Instance | BindingFlags.Public);
			_slotProps[type] = value;
		}
		if (value != null && value.PropertyType == typeof(int))
		{
			num ^= ((int)value.GetValue(cmd) + 1) * 16777619;
		}
		return num;
	}

	public static bool IsPlacement(object cmd)
	{
		if (cmd == null)
		{
			return false;
		}
		string text = G.ReadableTypeName(cmd.GetType());
		if (text == "ZX.Commands.Build")
		{
			return true;
		}
		if (text != "ZX.Commands.EntityBonusCreation")
		{
			return false;
		}
		try
		{
			return cmd.GetType().GetProperty("TargetType")?.GetValue(cmd)?.ToString() == "CellArea";
		}
		catch
		{
			return false;
		}
	}

	public static int SlotOf(object cmd)
	{
		PropertyInfo propertyInfo = cmd?.GetType().GetProperty("NSlot");
		if (!(propertyInfo != null) || !(propertyInfo.PropertyType == typeof(int)))
		{
			return -1;
		}
		return (int)propertyInfo.GetValue(cmd);
	}

	public static object CommandFromId(int id)
	{
		return CommandFromId(id, null);
	}

	public static object CommandFromId(int id, IEnumerable<DXEntity> owners)
	{
		if (id == -1)
		{
			return null;
		}
		if (owners != null)
		{
			if (_commandable == null)
			{
				_commandable = G.M("ZX.Entities.ZXEntity::method_2");
				_available = _commandable.ReturnType.GetProperty("AvailableCommands", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
			}
			foreach (DXEntity owner in owners)
			{
				if (!ZXEntityType.IsInstanceOfType(owner))
				{
					continue;
				}
				object obj = _commandable.Invoke(owner, null);
				if (obj == null || !(_available.GetValue(obj) is IEnumerable enumerable))
				{
					continue;
				}
				foreach (object item in enumerable)
				{
					if (item != null && CommandId(item) == id)
					{
						return item;
					}
				}
			}
		}
		return CommandById.Invoke(null, new object[1] { id });
	}

	public static Target ReadTarget(object boxedTarget)
	{
		object value = T_EntityRef.GetValue(boxedTarget);
		Target result = default(Target);
		result.Entity = (ulong)Ref_IDEntity.GetValue(value);
		result.Pos = (PointF)T_Pos.GetValue(boxedTarget);
		result.Size = (SizeF)T_Size.GetValue(boxedTarget);
		result.Origin = (PointF)T_Origin.GetValue(boxedTarget);
		return result;
	}

	public static object MakeTarget(Target t)
	{
		object obj = Activator.CreateInstance(CommandTargetType);
		object obj2 = Activator.CreateInstance(T_EntityRef.FieldType);
		Ref_IDEntity.SetValue(obj2, t.Entity);
		T_EntityRef.SetValue(obj, obj2);
		T_Pos.SetValue(obj, t.Pos);
		T_Size.SetValue(obj, t.Size);
		T_Origin.SetValue(obj, t.Origin);
		return obj;
	}
}
