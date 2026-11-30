using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using DXVision;
using HarmonyLib;
using TABMP.Game;
using TABMP.MP;

namespace TABMP.Sim;

/// <summary>
/// Game logic reads a unit's animation progress (CSprite.float_0) to time things like an attack's hit. The game sets
/// it when drawing, so its value depends on the frame rate. Every read of that field outside CSprite is replaced by
/// <see cref="Progress"/>, which computes it from game time while the lockstep runs.
/// </summary>
public static class SpriteAnim
{
	private static FieldInfo _progress;

	private static FieldInfo _anim;

	private static MethodInfo _eval;

	private static MethodInfo _start;

	/// <summary>How many reads were replaced, and where (for the log).</summary>
	public static int Sites;

	public static string SiteNames = "";

	public static long Reads;

	private static IEnumerable<Type> SafeTypes(Assembly a)
	{
		try
		{
			return a.GetTypes();
		}
		catch (ReflectionTypeLoadException ex)
		{
			return ex.Types.Where((Type x) => x != null);
		}
	}

	/// <summary>Finds every game method that reads CSprite.float_0 (IL scan for ldfld of its token) and transpiles it.</summary>
	public static void Patch(Harmony h)
	{
		_progress = G.F("ZX.Components.CSprite::float_0");
		_anim = G.F("ZX.Components.CSprite::spriteAnimation_0");
		_eval = G.M("ZX.Components.SpriteAnimation::method_0");
		_start = G.M("ZX.Components.CSprite::get_TimeAnimationStart");
		List<MethodBase> list = new List<MethodBase>();
		int metadataToken = _progress.MetadataToken;
		Module module = _progress.Module;
		Type declaringType = _progress.DeclaringType;
		foreach (Type item in SafeTypes(G.Asm))
		{
			if (item == declaringType)
			{
				continue;
			}
			foreach (MethodBase item2 in item.GetMethods(BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic).Cast<MethodBase>().Concat(item.GetConstructors(BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)))
			{
				byte[] array;
				try
				{
					if (item2.IsAbstract || item2.ContainsGenericParameters)
					{
						continue;
					}
					array = item2.GetMethodBody()?.GetILAsByteArray();
					goto IL_00f8;
				}
				catch
				{
				}
				continue;
				IL_00f8:
				if (array == null || item2.Module != module)
				{
					continue;
				}
				for (int i = 0; i + 4 < array.Length; i++)
				{
					if (array[i] == 123 && BitConverter.ToInt32(array, i + 1) == metadataToken)
					{
						list.Add(item2);
						break;
					}
				}
			}
		}
		List<string> list2 = new List<string>();
		foreach (MethodBase item3 in list)
		{
			int sites = Sites;
			try
			{
				h.Patch(item3, null, null, new HarmonyMethod(typeof(SpriteAnim), "Transpiler"));
			}
			catch (Exception ex)
			{
				Log.Warn("Sprite animation progress: can't patch " + item3.DeclaringType?.Name + "." + item3.Name + ": " + ex.Message);
				continue;
			}
			if (Sites > sites)
			{
				list2.Add((G.ReadableTypeName(item3.DeclaringType) ?? item3.DeclaringType?.Name) + "." + G.ReadableMethodName(item3) + ((Sites - sites > 1) ? $" x{Sites - sites}" : ""));
			}
		}
		SiteNames = string.Join(", ", list2);
		Log.Info($"Sprite animation progress: read sites replaced: {Sites} ({SiteNames})");
	}

	private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
	{
		MethodInfo repl = AccessTools.Method(typeof(SpriteAnim), "Progress");
		foreach (CodeInstruction instruction in instructions)
		{
			if (instruction.opcode == OpCodes.Ldfld && object.Equals(instruction.operand, _progress))
			{
				instruction.opcode = OpCodes.Call;
				instruction.operand = repl;
				Sites++;
			}
			yield return instruction;
		}
	}

	/// <summary>The animation progress at the current game time: SpriteAnimation.method_0(GameTimeInt - TimeAnimationStart).</summary>
	public static float Progress(object sprite)
	{
		if (sprite == null)
		{
			return 0f;
		}
		if (!Session.LockstepRunning)
		{
			return (float)_progress.GetValue(sprite);
		}
		Reads++;
		object value = _anim.GetValue(sprite);
		if (value == null)
		{
			return 0f;
		}
		int num = DXGame.Current.GameTimeInt - (int)_start.Invoke(sprite, null);
		return (float)_eval.Invoke(value, new object[1] { num });
	}
}
