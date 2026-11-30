using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;

namespace TABMP.Game;

/// <summary>
/// Access to the game's obfuscated code by its decompiled names. TheyAreBillions.exe is obfuscated (Eazfuscator):
/// at runtime its types and members have names like "#=zUHTZrHc=". The mod is written against the names a decompiler
/// gives them ("Class54", "method_60", "int_6"), and a name map per game build (TABMP.namemap.tsv for GOG,
/// TABMP.namemap.steam.tsv for Steam, embedded in the mod) translates them. The map's lines are
/// "kind TAB decompiled name TAB runtime name", kind T (type), M (method), F (field) or S (a method's parameter
/// types, to pick between overloads).
/// </summary>
/// <example><c>G.M("Class54::method_5")</c>, <c>G.F("ZX.ZXLevelState::int_2")</c>, <c>G.T("ZX.Entities.Building")</c>.</example>
public static class G
{
	public const BindingFlags All = BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

	/// <summary>Decompiled name to runtime name, per kind ("Type::member" for members).</summary>
	private static readonly Dictionary<string, string> _types = new Dictionary<string, string>();

	private static readonly Dictionary<string, string> _methods = new Dictionary<string, string>();

	private static readonly Dictionary<string, string> _fields = new Dictionary<string, string>();

	private static readonly Dictionary<string, string> _sigs = new Dictionary<string, string>();

	/// <summary>The game's types by their runtime full name.</summary>
	private static readonly Dictionary<string, Type> _byOrigFullName = new Dictionary<string, Type>();

	private static readonly Dictionary<string, Type> _typeCache = new Dictionary<string, Type>();

	/// <summary>Runtime type to decompiled name (for logs and reports).</summary>
	private static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, string> _readable = new System.Collections.Concurrent.ConcurrentDictionary<Type, string>();   // 0.11.2: read from the parallel state capture

	private static Dictionary<string, string> _methodsRev;

	private static Dictionary<string, string> _fieldsRev;

	/// <summary>The game assembly (TheyAreBillions.exe).</summary>
	public static Assembly Asm { get; private set; }

	/// <summary>Loads this build's name map and indexes the game's types.</summary>
	public static void Init(Assembly gameAsm)
	{
		Asm = gameAsm;
		using (Stream stream = typeof(G).Assembly.GetManifestResourceStream(ModInfo.Build.NameMap) ?? throw new InvalidOperationException("the mod has no name map " + ModInfo.Build.NameMap))
		{
			using StreamReader streamReader = new StreamReader(stream);
			string text;
			while ((text = streamReader.ReadLine()) != null)
			{
				string[] array = text.Split('\t');
				if (array.Length >= 3)
				{
					Dictionary<string, string> dictionary = ((array[0] == "T") ? _types : ((array[0] == "M") ? _methods : ((array[0] == "S") ? _sigs : _fields)));
					// The first entry wins (the map lists the best structural match first).
					if (!dictionary.ContainsKey(array[1]))
					{
						dictionary[array[1]] = array[2];
					}
				}
			}
		}
		Type[] array2;
		try
		{
			array2 = gameAsm.GetTypes();
		}
		catch (ReflectionTypeLoadException ex)
		{
			array2 = ex.Types.Where((Type t) => t != null).ToArray();
		}
		Type[] array3 = array2;
		foreach (Type type in array3)
		{
			try
			{
				_byOrigFullName[FullName(type)] = type;
			}
			catch (Exception ex2)
			{
				Log.Warn("Name map: skipping type: " + ex2.Message);
			}
		}
		foreach (KeyValuePair<string, string> type2 in _types)
		{
			if (_byOrigFullName.TryGetValue(type2.Value, out var value))
			{
				_readable[value] = type2.Key;
			}
		}
		int num = _types.Values.Count((string v) => _byOrigFullName.ContainsKey(v));
		Log.Info($"Name map ({ModInfo.Build.Name}): {_types.Count} types ({num} found in the game), {_methods.Count} methods, {_fields.Count} fields; game types {array2.Length}");
	}

	private static string FullName(Type t)
	{
		if (t.DeclaringType != null)
		{
			return FullName(t.DeclaringType) + "+" + t.Name;
		}
		if (!string.IsNullOrEmpty(t.Namespace))
		{
			return t.Namespace + "." + t.Name;
		}
		return t.Name;
	}

	/// <summary>A game type by its decompiled name; throws if it isn't in the map or the game.</summary>
	public static Type T(string name)
	{
		lock (_typeCache)
		{
			if (_typeCache.TryGetValue(name, out var value))
			{
				return value;
			}
			if (!_types.TryGetValue(name, out var value2))
			{
				throw new MissingMemberException("Unknown game type " + name);
			}
			if (!_byOrigFullName.TryGetValue(value2, out var value3))
			{
				throw new MissingMemberException("Game type not found at runtime: " + name + " => " + value2);
			}
			_typeCache[name] = value3;
			return value3;
		}
	}

	/// <summary>The decompiled name of a game type, or null if it has none (an engine or framework type).</summary>
	public static string ReadableTypeName(Type t)
	{
		string value;
		return _readable.TryGetValue(t, out value) ? value : null;
	}

	/// <summary>The decompiled name of a method (just the method name), or its runtime name if it isn't in the map.</summary>
	public static string ReadableMethodName(MethodBase m)
	{
		if (m == null)
		{
			return "?";
		}
		if (_methodsRev == null)
		{
			Dictionary<string, string> dictionary = new Dictionary<string, string>();
			foreach (KeyValuePair<string, string> method in _methods)
			{
				int num = method.Key.IndexOf("::");
				if (num >= 0)
				{
					string key = method.Key.Substring(0, num) + "::" + method.Value;
					if (!dictionary.ContainsKey(key))
					{
						dictionary[key] = method.Key.Substring(num + 2);
					}
				}
			}
			_methodsRev = dictionary;
		}
		string text = ((m.DeclaringType != null) ? (ReadableTypeName(m.DeclaringType) ?? m.DeclaringType.FullName) : "");
		if (!_methodsRev.TryGetValue(text + "::" + m.Name, out var value))
		{
			return m.Name;
		}
		return value;
	}

	/// <summary>The runtime name of a method given by its decompiled type and method names (unchanged if not in the map).</summary>
	public static string OrigMethodName(string type, string method)
	{
		if (method == ".ctor" || method == ".cctor")
		{
			return method;
		}
		if (!_methods.TryGetValue(type + "::" + method, out var value))
		{
			return method;
		}
		return value;
	}

	/// <summary>The decompiled name of a field given its runtime name.</summary>
	public static string ReadableFieldName(string type, string orig)
	{
		if (_fieldsRev == null)
		{
			Dictionary<string, string> dictionary = new Dictionary<string, string>();
			foreach (KeyValuePair<string, string> field in _fields)
			{
				int num = field.Key.IndexOf("::");
				if (num >= 0)
				{
					string key = field.Key.Substring(0, num) + "::" + field.Value;
					if (!dictionary.ContainsKey(key))
					{
						dictionary[key] = field.Key.Substring(num + 2);
					}
				}
			}
			_fieldsRev = dictionary;
		}
		if (!_fieldsRev.TryGetValue(type + "::" + orig, out var value))
		{
			return orig;
		}
		return value;
	}

	/// <summary>The runtime name of a field given by decompiled names.</summary>
	public static string OrigFieldName(string type, string field)
	{
		if (!_fields.TryGetValue(type + "::" + field, out var value))
		{
			return field;
		}
		return value;
	}

	/// <summary>
	/// A game method by "Type::method" (decompiled names). Overloads are told apart by <paramref name="paramTypes"/>
	/// (Types, or decompiled type names with "&amp;" for by-ref) or, without them, by the map's signature line.
	/// Throws if none or several match.
	/// </summary>
	public static MethodInfo M(string spec, params object[] paramTypes)
	{
		int num = spec.IndexOf("::", StringComparison.Ordinal);
		string text = spec.Substring(0, num);
		string method = spec.Substring(num + 2);
		Type type = T(text);
		string orig = OrigMethodName(text, method);
		List<MethodInfo> list = (from m in type.GetMethods(BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
			where m.Name == orig
			select m).ToList();
		if (paramTypes != null && paramTypes.Length != 0)
		{
			Type[] pts = paramTypes.Select(Resolve).ToArray();
			list = list.Where(delegate(MethodInfo m)
			{
				ParameterInfo[] parameters = m.GetParameters();
				return parameters.Length == pts.Length && parameters.Select((ParameterInfo p) => p.ParameterType).SequenceEqual(pts);
			}).ToList();
		}
		if (list.Count > 1 && (paramTypes == null || paramTypes.Length == 0) && _sigs.TryGetValue(spec, out var sig))
		{
			List<MethodInfo> list2 = list.Where((MethodInfo m) => string.Join("|", from p in m.GetParameters()
				select ReadableFull(p.ParameterType)) == sig).ToList();
			if (list2.Count >= 1)
			{
				list = list2;
			}
		}
		if (list.Count == 1)
		{
			return list[0];
		}
		if (list.Count == 0)
		{
			throw new MissingMethodException("Game method not found: " + spec + " (" + orig + ")");
		}
		throw new AmbiguousMatchException("Ambiguous game method " + spec + ": " + string.Join(", ", list.Select((MethodInfo c) => c.ToString())));
	}

	/// <summary>A game field by "Type::field" (decompiled names).</summary>
	public static FieldInfo F(string spec)
	{
		int num = spec.IndexOf("::", StringComparison.Ordinal);
		string text = spec.Substring(0, num);
		string field = spec.Substring(num + 2);
		FieldInfo field2 = T(text).GetField(OrigFieldName(text, field), BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
		if (field2 == null)
		{
			throw new MissingFieldException("Game field not found: " + spec);
		}
		return field2;
	}

	/// <summary>A property of a game type (property names aren't obfuscated).</summary>
	public static PropertyInfo P(string typeName, string prop)
	{
		PropertyInfo property = T(typeName).GetProperty(prop, BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
		if (property == null)
		{
			throw new MissingMemberException("Game property not found: " + typeName + "." + prop);
		}
		return property;
	}

	// ------------------------------------------------------------------------------------ build-neutral names
	// 0.14.0 (cross-play): the GOG and Steam builds are obfuscated separately, so a game type or field has a different
	// runtime name on each. Anything two PCs compare or send (checksums, sort orders, repair data) uses these names
	// instead: a type by its decompiled name (both name maps give corresponding types the same one), a game field by
	// its position in its declaring type (the field order is the same in both builds; only the names differ).

	private static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, string> _neutralType = new System.Collections.Concurrent.ConcurrentDictionary<Type, string>();

	private static readonly System.Collections.Concurrent.ConcurrentDictionary<FieldInfo, string> _neutralField = new System.Collections.Concurrent.ConcurrentDictionary<FieldInfo, string>();

	private static readonly System.Collections.Concurrent.ConcurrentDictionary<FieldInfo, string> _fieldLabel = new System.Collections.Concurrent.ConcurrentDictionary<FieldInfo, string>();

	/// <summary>A type's name that is the same on both game builds: decompiled names for game types, the full name otherwise.</summary>
	public static string NeutralTypeName(Type t)
	{
		if (t == null)
		{
			return "";
		}
		return _neutralType.GetOrAdd(t, (Type x) => (Asm != null && x.Assembly == Asm) ? ReadableFull(x) : (x.FullName ?? x.Name));
	}

	/// <summary>A field's name that is the same on both game builds: "#index" (its position among its declaring type's
	/// fields) for a field declared by a game type, its own name for an engine or framework field.</summary>
	public static string NeutralFieldName(FieldInfo f)
	{
		return _neutralField.GetOrAdd(f, delegate(FieldInfo x)
		{
			Type d = x.DeclaringType;
			if (Asm == null || d == null || d.Assembly != Asm)
			{
				return x.Name;
			}
			FieldInfo[] all = d.GetFields(All);
			for (int i = 0; i < all.Length; i++)
			{
				if (all[i] == x || (all[i].MetadataToken == x.MetadataToken && all[i].Module == x.Module))
				{
					return "#" + i;
				}
			}
			return x.Name;
		});
	}

	/// <summary>A field's name for reports, readable and the same on both builds where possible: the decompiled name
	/// from the map, the neutral "#index" for an unmapped obfuscated game field, else its own name.</summary>
	public static string FieldLabel(FieldInfo f)
	{
		return _fieldLabel.GetOrAdd(f, delegate(FieldInfo x)
		{
			Type d = x.DeclaringType;
			if (Asm == null || d == null || d.Assembly != Asm)
			{
				return x.Name;
			}
			string r = ReadableFieldName(ReadableTypeName(d) ?? d.FullName, x.Name);
			if (r != x.Name || !x.Name.StartsWith("#"))
			{
				return r;
			}
			return NeutralFieldName(x);
		});
	}

	private static readonly System.Collections.Concurrent.ConcurrentDictionary<MethodBase, ulong> _neutralMethod = new System.Collections.Concurrent.ConcurrentDictionary<MethodBase, ulong>();

	/// <summary>Compiler-generated names carry the containing method's ordinal (b__27_0, DisplayClass26_0, &lt;&gt;9__27_0,
	/// d__12), which differs between the builds when a method was added above it; it is replaced by N.</summary>
	private static readonly System.Text.RegularExpressions.Regex ClosureOrdinal = new System.Text.RegularExpressions.Regex(@"(?<p>DisplayClass|b__|<>9__)\d+(?=_\d)|(?<p>d__)\d+", System.Text.RegularExpressions.RegexOptions.Compiled);

	/// <summary>Methods whose key still had an obfuscated name in it (no map entry): logged once each.</summary>
	public static int UnmappedMethodKeys;

	/// <summary>
	/// 0.14.1: a method's 64-bit key, the same on both game builds (it replaces the metadata token, which differs):
	/// FNV-1a of "neutral type::decompiled method name/parameter count", with compiler-generated ordinals removed.
	/// </summary>
	public static ulong NeutralMethodKey(MethodBase m)
	{
		if (m == null)
		{
			return 0uL;
		}
		return _neutralMethod.GetOrAdd(m, delegate(MethodBase x)
		{
			string name = (Asm != null && x.DeclaringType != null && x.DeclaringType.Assembly == Asm) ? ReadableMethodName(x) : x.Name;
			string s = ClosureOrdinal.Replace(NeutralTypeName(x.DeclaringType) + "::" + name + "/" + x.GetParameters().Length, "${p}N");
			if (s.Contains("#="))
			{
				int n = System.Threading.Interlocked.Increment(ref UnmappedMethodKeys);
				if (n <= 20)
				{
					Log.Warn("Neutral method key with an unmapped (build-specific) name: " + s);
				}
			}
			ulong h = 14695981039346656037uL;
			foreach (char c in s)
			{
				h ^= c;
				h *= 1099511628211uL;
			}
			return h;
		});
	}

	/// <summary>A game type by its <see cref="NeutralTypeName"/> (non-generic, non-array types), or null.</summary>
	public static Type TypeByNeutralName(string name)
	{
		if (string.IsNullOrEmpty(name))
		{
			return null;
		}
		lock (_typeCache)
		{
			if (_typeCache.TryGetValue(name, out var value))
			{
				return value;
			}
			if (_types.TryGetValue(name, out var orig) && _byOrigFullName.TryGetValue(orig, out var t))
			{
				_typeCache[name] = t;
				return t;
			}
			if (_byOrigFullName.TryGetValue(name, out var t2))
			{
				return t2;
			}
		}
		return Asm?.GetType(name);
	}

	/// <summary>A type's full name with decompiled names (generic arguments, arrays and by-ref included) - the form the map's signatures use.</summary>
	public static string ReadableFull(Type t)
	{
		if (t.IsByRef)
		{
			return ReadableFull(t.GetElementType()) + "&";
		}
		if (t.IsArray)
		{
			return ReadableFull(t.GetElementType()) + "[" + new string(',', t.GetArrayRank() - 1) + "]";
		}
		if (t.IsGenericParameter)
		{
			return "!" + t.Name;
		}
		if (t.IsGenericType && !t.IsGenericTypeDefinition)
		{
			return ReadableFull(t.GetGenericTypeDefinition()) + "<" + string.Join(",", t.GetGenericArguments().Select(ReadableFull)) + ">";
		}
		lock (_typeCache)
		{
			if (_readable.TryGetValue(t, out var value))
			{
				return value;
			}
		}
		if (t.DeclaringType != null)
		{
			return ReadableFull(t.DeclaringType) + "+" + t.Name;
		}
		if (!string.IsNullOrEmpty(t.Namespace))
		{
			return t.Namespace + "." + t.Name;
		}
		return t.Name;
	}

	private static Type Resolve(object o)
	{
		if (o is Type result)
		{
			return result;
		}
		string text = o as string;
		if (text != null)
		{
			bool num = text.EndsWith("&");
			if (num)
			{
				text = text.Substring(0, text.Length - 1);
			}
			Type type = T(text);
			if (!num)
			{
				return type;
			}
			return type.MakeByRefType();
		}
		throw new ArgumentException("bad param type spec");
	}

	public static Func<object, object> Getter(FieldInfo f)
	{
		return (object o) => f.GetValue(o);
	}

	public static T Get<T>(object instance, string spec)
	{
		return (T)F(spec).GetValue(instance);
	}

	public static void Set(object instance, string spec, object value)
	{
		F(spec).SetValue(instance, value);
	}
}
