using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;

namespace TABMP.Game;

public static class G
{
	public const BindingFlags All = BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

	private static readonly Dictionary<string, string> _types = new Dictionary<string, string>();

	private static readonly Dictionary<string, string> _methods = new Dictionary<string, string>();

	private static readonly Dictionary<string, string> _fields = new Dictionary<string, string>();

	private static readonly Dictionary<string, string> _sigs = new Dictionary<string, string>();

	private static readonly Dictionary<string, Type> _byOrigFullName = new Dictionary<string, Type>();

	private static readonly Dictionary<string, Type> _typeCache = new Dictionary<string, Type>();

	private static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, string> _readable = new System.Collections.Concurrent.ConcurrentDictionary<Type, string>();   // 0.11.2: read from the parallel state capture

	private static Dictionary<string, string> _methodsRev;

	private static Dictionary<string, string> _fieldsRev;

	public static Assembly Asm { get; private set; }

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

	public static string ReadableTypeName(Type t)
	{
		string value;
		return _readable.TryGetValue(t, out value) ? value : null;
	}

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

	public static string OrigFieldName(string type, string field)
	{
		if (!_fields.TryGetValue(type + "::" + field, out var value))
		{
			return field;
		}
		return value;
	}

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

	public static PropertyInfo P(string typeName, string prop)
	{
		PropertyInfo property = T(typeName).GetProperty(prop, BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
		if (property == null)
		{
			throw new MissingMemberException("Game property not found: " + typeName + "." + prop);
		}
		return property;
	}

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
