using System;
using System.Collections.Generic;
using System.Drawing;
using System.Reflection;
using DXVision;
using HarmonyLib;

namespace TABMP.Net;

/// <summary>
/// Protects a joining player from a malicious host. The game's save format names the .NET type of every object it
/// stores, and the reader creates whatever type it is told - so a crafted save could make the joiner's game create
/// arbitrary types (a classic deserialization attack). While <see cref="Enforce"/> is on (a client loading a save that
/// came over the network), only the game's own types, primitives and a short list of safe framework types are
/// allowed; any other type stops the load.
/// </summary>
public static class SaveFilter
{
	/// <summary>On while a co-op client loads the host's save; local saves are never blocked (only logged).</summary>
	public static volatile bool Enforce;

	public static int Blocked;

	private static readonly HashSet<string> _logged = new HashSet<string>();

	private static readonly HashSet<string> GameAssemblies = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "TheyAreBillions", "DXVision", "DXPlatform_Desktop" };

	private static readonly HashSet<string> SafeNamespaces = new HashSet<string> { "System.Collections.Generic", "System.Collections.ObjectModel", "System.Collections" };

	private static readonly HashSet<Type> SafeTypes = new HashSet<Type>
	{
		typeof(string),
		typeof(decimal),
		typeof(DateTime),
		typeof(TimeSpan),
		typeof(Guid),
		typeof(DateTimeOffset),
		typeof(Version),
		typeof(object),
		typeof(Point),
		typeof(PointF),
		typeof(Size),
		typeof(SizeF),
		typeof(Rectangle),
		typeof(RectangleF),
		typeof(Color)
	};

	private static readonly HashSet<string> SafeGenerics = new HashSet<string> { "System.Nullable`1", "System.Collections.Generic.KeyValuePair`2" };

	/// <summary>Hooks the save reader's type-name lookup (DXVision's TypeNameConverter.ConvertToType).</summary>
	public static void Patch(Harmony h)
	{
		MethodInfo methodInfo = typeof(DXGame).Assembly.GetType("DXVision.Serialization.Advanced.TypeNameConverter")?.GetMethod("ConvertToType", BindingFlags.Instance | BindingFlags.Public, null, new Type[1] { typeof(string) }, null);
		if (methodInfo == null)
		{
			Log.Warn("Save filter: the save reader's type lookup wasn't found - not filtering");
			return;
		}
		h.Patch(methodInfo, null, new HarmonyMethod(typeof(SaveFilter).GetMethod("ConvertToType_Postfix", BindingFlags.Static | BindingFlags.NonPublic)));
		Log.Info("Save filter: installed (co-op clients load the host's saves with an allow-list of types)");
	}

	/// <summary>Checks every type the reader resolves; a disallowed one throws (enforced) or is logged once.</summary>
	private static void ConvertToType_Postfix(string typeName, Type __result)
	{
		if (!(__result == null) && !Allowed(__result))
		{
			bool flag;
			lock (_logged)
			{
				flag = _logged.Add(__result.AssemblyQualifiedName ?? typeName);
			}
			if (Enforce)
			{
				Blocked++;
				Log.Warn("Save filter: BLOCKED the type " + __result.FullName + " (" + __result.Assembly.GetName().Name + ") in a save from the network - the load stops");
				throw new InvalidOperationException("TABMP: the host's save names a type that isn't allowed: " + __result.FullName);
			}
			if (flag)
			{
				Log.Info("Save filter: a local save uses " + __result.FullName + " (" + __result.Assembly.GetName().Name + ") - allowed for local saves, would be blocked in a host's save");
			}
		}
	}

	/// <summary>
	/// Allowed: primitives, enums, the listed safe types, anything from the game's own assemblies, and generic collections /
	/// nullables / tuples from System - each only if its generic arguments are allowed too.
	/// </summary>
	public static bool Allowed(Type t)
	{
		if (t == null)
		{
			return true;
		}
		if (t.IsArray || t.IsByRef || t.IsPointer)
		{
			return Allowed(t.GetElementType());
		}
		if (t.IsPrimitive || t.IsEnum || SafeTypes.Contains(t))
		{
			return true;
		}
		if (GameAssemblies.Contains(t.Assembly.GetName().Name))
		{
			return GenericArgsAllowed(t);
		}
		if (t.IsGenericType)
		{
			Type genericTypeDefinition = t.GetGenericTypeDefinition();
			string text = genericTypeDefinition.FullName ?? "";
			if (SafeGenerics.Contains(text) || (genericTypeDefinition.Namespace != null && SafeNamespaces.Contains(genericTypeDefinition.Namespace)) || text.StartsWith("System.Tuple`") || text.StartsWith("System.ValueTuple`"))
			{
				return GenericArgsAllowed(t);
			}
			return false;
		}
		if (t.Namespace != null && SafeNamespaces.Contains(t.Namespace))
		{
			if (!(t.Assembly == typeof(object).Assembly))
			{
				return t.Assembly == typeof(Uri).Assembly;
			}
			return true;
		}
		return false;
	}

	private static bool GenericArgsAllowed(Type t)
	{
		if (!t.IsGenericType)
		{
			return true;
		}
		Type[] genericArguments = t.GetGenericArguments();
		for (int i = 0; i < genericArguments.Length; i++)
		{
			if (!Allowed(genericArguments[i]))
			{
				return false;
			}
		}
		return true;
	}
}
