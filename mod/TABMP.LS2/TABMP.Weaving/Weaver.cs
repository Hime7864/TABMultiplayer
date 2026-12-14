using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Mono.Collections.Generic;

namespace TABMP.Weaving;

/// <summary>
/// Builds the "woven" engine: the game's own DXVision.dll with the mod's determinism hooks added to its IL with
/// Mono.Cecil, on the player's PC. The mod thus ships none of the game's code (unlike the rebuilt engine).
/// <para>The hook interface comes from TABMP.SimShim.dll: the classes DXVision.DXSim (static entry points named H_*,
/// plus Touch) and DXVision.DXSimHooks (the abstract hooks the mod implements, <see cref="TABMP.Sim.SimHooks"/>).
/// They are copied into DXVision, then calls to them are inserted at fixed places: at the start of a method
/// ("if the hook handled it, return"), before every return, or in place of a call.</para>
/// <para>The inserted code is checked against the expected IL (e.g. "instruction 65 is a call"), so a different engine
/// build fails to weave instead of being woven wrong; the mod then falls back to the original engine.</para>
/// </summary>
public sealed class Weaver
{
	/// <summary>Resolves references for Cecil: "DXVision" is the assembly being woven; anything else from the framework folder.</summary>
	private sealed class Resolver : IAssemblyResolver, IDisposable
	{
		public AssemblyDefinition Target;

		private readonly DefaultAssemblyResolver _default = new DefaultAssemblyResolver();

		public Resolver(params string[] dirs)
		{
			foreach (string text in dirs)
			{
				if (text != null)
				{
					_default.AddSearchDirectory(text);
				}
			}
		}

		public AssemblyDefinition Resolve(AssemblyNameReference name)
		{
			if (!(name.Name == "DXVision"))
			{
				return _default.Resolve(name);
			}
			return Target;
		}

		public AssemblyDefinition Resolve(AssemblyNameReference name, ReaderParameters p)
		{
			if (!(name.Name == "DXVision"))
			{
				return _default.Resolve(name, p);
			}
			return Target;
		}

		public void Dispose()
		{
			_default.Dispose();
		}
	}

	/// <summary>The weaving version: part of the woven-engine cache key, so a change here re-weaves. 3: the every-N-steps
	/// checks ask DXSim.Every (<see cref="AddEvery"/>).</summary>
	public const int Version = 3;

	private ModuleDefinition _m;

	private ModuleDefinition _shim;

	/// <summary>Shim types/methods/fields and their copies in DXVision (to remap references while copying).</summary>
	private readonly Dictionary<string, TypeDefinition> _types = new Dictionary<string, TypeDefinition>();

	private readonly Dictionary<MethodDefinition, MethodDefinition> _methods = new Dictionary<MethodDefinition, MethodDefinition>();

	private readonly Dictionary<FieldDefinition, FieldDefinition> _fields = new Dictionary<FieldDefinition, FieldDefinition>();

	private TypeDefinition _dxsim;

	private readonly List<string> _log = new List<string>();

	private int _edits;

	/// <summary>Weaves the hooks into the original DXVision; returns the new assembly and a report of every edit.</summary>
	public static byte[] Weave(byte[] original, byte[] shim, string searchDir, out string report)
	{
		Weaver weaver = new Weaver();
		Resolver resolver = new Resolver(searchDir);
		ReaderParameters parameters = new ReaderParameters
		{
			AssemblyResolver = resolver,
			ReadingMode = ReadingMode.Immediate
		};
		using AssemblyDefinition assemblyDefinition = AssemblyDefinition.ReadAssembly(new MemoryStream(original), parameters);
		resolver.Target = assemblyDefinition;
		using AssemblyDefinition assemblyDefinition2 = AssemblyDefinition.ReadAssembly(new MemoryStream(shim), parameters);
		weaver._m = assemblyDefinition.MainModule;
		weaver._shim = assemblyDefinition2.MainModule;
		// Weaving twice (or weaving the rebuilt engine) would add the hooks again.
		if (weaver._m.GetType("DXVision.DXSim") != null)
		{
			throw new InvalidOperationException("this DXVision already has DXSim (it's the rebuilt or a woven engine, not the game's own)");
		}
		weaver.CopyShim();
		weaver.AddResetSearchState();
		weaver.Inject();
		weaver.AddEvery();
		MemoryStream memoryStream = new MemoryStream();
		assemblyDefinition.Write(memoryStream);
		report = $"weave {Version}: {weaver._edits} edits\n" + string.Join("\n", weaver._log);
		return memoryStream.ToArray();
	}

	private void Note(string s)
	{
		_log.Add(s);
		_edits++;
	}

	/// <summary>Copies DXSim and DXSimHooks (fields, methods with their IL) from the shim into DXVision, remapping references to the shim's own types to the copies.</summary>
	private void CopyShim()
	{
		List<TypeDefinition> list = _shim.Types.Where((TypeDefinition t) => t.Namespace == "DXVision" && (t.Name == "DXSimHooks" || t.Name == "DXSim")).ToList();
		if (list.Count != 2)
		{
			throw new InvalidOperationException("the shim has no DXSim / DXSimHooks");
		}
		foreach (TypeDefinition item2 in list)
		{
			TypeDefinition typeDefinition = new TypeDefinition(item2.Namespace, item2.Name, item2.Attributes);
			_m.Types.Add(typeDefinition);
			_types[item2.FullName] = typeDefinition;
		}
		foreach (TypeDefinition item3 in list)
		{
			TypeDefinition typeDefinition2 = _types[item3.FullName];
			typeDefinition2.BaseType = Map(item3.BaseType);
			foreach (FieldDefinition field in item3.Fields)
			{
				FieldDefinition fieldDefinition = new FieldDefinition(field.Name, field.Attributes, Map(field.FieldType));
				if (field.HasConstant)
				{
					fieldDefinition.Constant = field.Constant;
				}
				foreach (CustomAttribute customAttribute in field.CustomAttributes)
				{
					fieldDefinition.CustomAttributes.Add(new CustomAttribute(_m.ImportReference(customAttribute.Constructor)));
				}
				typeDefinition2.Fields.Add(fieldDefinition);
				_fields[field] = fieldDefinition;
			}
			foreach (MethodDefinition method in item3.Methods)
			{
				MethodDefinition methodDefinition = new MethodDefinition(method.Name, method.Attributes, Map(method.ReturnType))
				{
					ImplAttributes = method.ImplAttributes
				};
				foreach (ParameterDefinition parameter in method.Parameters)
				{
					ParameterDefinition parameterDefinition = new ParameterDefinition(parameter.Name, parameter.Attributes, Map(parameter.ParameterType));
					if (parameter.HasConstant)
					{
						parameterDefinition.Constant = parameter.Constant;
					}
					methodDefinition.Parameters.Add(parameterDefinition);
				}
				typeDefinition2.Methods.Add(methodDefinition);
				_methods[method] = methodDefinition;
			}
			foreach (PropertyDefinition property in item3.Properties)
			{
				PropertyDefinition propertyDefinition = new PropertyDefinition(property.Name, property.Attributes, Map(property.PropertyType));
				if (property.GetMethod != null)
				{
					propertyDefinition.GetMethod = _methods[property.GetMethod];
				}
				if (property.SetMethod != null)
				{
					propertyDefinition.SetMethod = _methods[property.SetMethod];
				}
				typeDefinition2.Properties.Add(propertyDefinition);
			}
		}
		foreach (KeyValuePair<MethodDefinition, MethodDefinition> item4 in _methods.ToList())
		{
			MethodDefinition key = item4.Key;
			MethodDefinition value = item4.Value;
			if (!key.HasBody)
			{
				continue;
			}
			MethodBody body = value.Body;
			body.InitLocals = key.Body.InitLocals;
			body.MaxStackSize = key.Body.MaxStackSize;
			Dictionary<VariableDefinition, VariableDefinition> dictionary = new Dictionary<VariableDefinition, VariableDefinition>();
			foreach (VariableDefinition variable in key.Body.Variables)
			{
				VariableDefinition variableDefinition = new VariableDefinition(Map(variable.VariableType));
				body.Variables.Add(variableDefinition);
				dictionary[variable] = variableDefinition;
			}
			Dictionary<Instruction, Instruction> ins = new Dictionary<Instruction, Instruction>();
			foreach (Instruction instruction2 in key.Body.Instructions)
			{
				Instruction instruction = Instruction.Create(OpCodes.Nop);
				instruction.OpCode = instruction2.OpCode;
				instruction.Operand = instruction2.Operand;
				ins[instruction2] = instruction;
				body.Instructions.Add(instruction);
			}
			foreach (Instruction instruction3 in body.Instructions)
			{
				object operand = instruction3.Operand;
				if (!(operand is Instruction key2))
				{
					if (!(operand is Instruction[] source))
					{
						if (!(operand is VariableDefinition key3))
						{
							if (!(operand is ParameterDefinition item))
							{
								if (!(operand is FieldReference f))
								{
									if (!(operand is MethodReference m))
									{
										if (operand is TypeReference t2)
										{
											instruction3.Operand = Map(t2);
										}
									}
									else
									{
										instruction3.Operand = MapMethod(m);
									}
								}
								else
								{
									instruction3.Operand = MapField(f);
								}
							}
							else
							{
								instruction3.Operand = value.Parameters[key.Parameters.IndexOf(item)];
							}
						}
						else
						{
							instruction3.Operand = dictionary[key3];
						}
					}
					else
					{
						instruction3.Operand = source.Select((Instruction x) => ins[x]).ToArray();
					}
				}
				else
				{
					instruction3.Operand = ins[key2];
				}
			}
			foreach (ExceptionHandler exceptionHandler in key.Body.ExceptionHandlers)
			{
				body.ExceptionHandlers.Add(new ExceptionHandler(exceptionHandler.HandlerType)
				{
					TryStart = ((exceptionHandler.TryStart == null) ? null : ins[exceptionHandler.TryStart]),
					TryEnd = ((exceptionHandler.TryEnd == null) ? null : ins[exceptionHandler.TryEnd]),
					HandlerStart = ((exceptionHandler.HandlerStart == null) ? null : ins[exceptionHandler.HandlerStart]),
					HandlerEnd = ((exceptionHandler.HandlerEnd == null) ? null : ins[exceptionHandler.HandlerEnd]),
					FilterStart = ((exceptionHandler.FilterStart == null) ? null : ins[exceptionHandler.FilterStart]),
					CatchType = ((exceptionHandler.CatchType == null) ? null : Map(exceptionHandler.CatchType))
				});
			}
		}
		_dxsim = _types["DXVision.DXSim"];
		Note(string.Format("copied DXSimHooks ({0} methods) and DXSim ({1} methods) into DXVision", _types["DXVision.DXSimHooks"].Methods.Count, _dxsim.Methods.Count));
	}

	private bool FromShim(TypeReference t)
	{
		if (!(t.Scope is ModuleDefinition moduleDefinition) || moduleDefinition != _shim)
		{
			if (t.Module == _shim)
			{
				return t.Scope.MetadataScopeType == MetadataScopeType.ModuleDefinition;
			}
			return false;
		}
		return true;
	}

	private bool FromDXVision(TypeReference t)
	{
		if (t.Scope is AssemblyNameReference assemblyNameReference)
		{
			return assemblyNameReference.Name == "DXVision";
		}
		return false;
	}

	/// <summary>A type reference from the shim, as seen from DXVision (shim types to their copies, DXVision types to the real ones, the rest imported).</summary>
	private TypeReference Map(TypeReference t)
	{
		if (t == null)
		{
			return null;
		}
		if (!(t is ByReferenceType byReferenceType))
		{
			if (!(t is ArrayType arrayType))
			{
				if (!(t is GenericInstanceType genericInstanceType))
				{
					if (t is GenericParameter)
					{
						return t;
					}
					if (FromShim(t))
					{
						if (!_types.TryGetValue(t.FullName, out var value))
						{
							throw new InvalidOperationException("shim type not copied: " + t.FullName);
						}
						return value;
					}
					if (FromDXVision(t))
					{
						return _m.GetType(t.FullName) ?? throw new InvalidOperationException("DXVision has no " + t.FullName);
					}
					return _m.ImportReference(t);
				}
				GenericInstanceType genericInstanceType2 = new GenericInstanceType(Map(genericInstanceType.ElementType));
				{
					foreach (TypeReference genericArgument in genericInstanceType.GenericArguments)
					{
						genericInstanceType2.GenericArguments.Add(Map(genericArgument));
					}
					return genericInstanceType2;
				}
			}
			if (arrayType.Rank != 1)
			{
				return new ArrayType(Map(arrayType.ElementType), arrayType.Rank);
			}
			return new ArrayType(Map(arrayType.ElementType));
		}
		return new ByReferenceType(Map(byReferenceType.ElementType));
	}

	private MethodReference MapMethod(MethodReference m)
	{
		if (m is GenericInstanceMethod genericInstanceMethod)
		{
			GenericInstanceMethod genericInstanceMethod2 = new GenericInstanceMethod(MapMethod(genericInstanceMethod.ElementMethod));
			{
				foreach (TypeReference genericArgument in genericInstanceMethod.GenericArguments)
				{
					genericInstanceMethod2.GenericArguments.Add(Map(genericArgument));
				}
				return genericInstanceMethod2;
			}
		}
		TypeReference declaringType = m.DeclaringType;
		if (FromShim(declaringType.GetElementType()))
		{
			return _methods[m.Resolve()];
		}
		if (FromDXVision(declaringType.GetElementType()))
		{
			if (declaringType is GenericInstanceType)
			{
				throw new InvalidOperationException("generic DXVision call in the shim: " + m.FullName);
			}
			return _m.GetType(declaringType.FullName)?.Methods.FirstOrDefault((MethodDefinition x) => x.Name == m.Name && x.Parameters.Count == m.Parameters.Count && x.Parameters.Select((ParameterDefinition p) => p.ParameterType.FullName).SequenceEqual(m.Parameters.Select((ParameterDefinition p) => p.ParameterType.FullName)) && x.ReturnType.FullName == m.ReturnType.FullName) ?? throw new InvalidOperationException("DXVision has no " + m.FullName);
		}
		return _m.ImportReference(m);
	}

	private FieldReference MapField(FieldReference f)
	{
		if (FromShim(f.DeclaringType))
		{
			return _fields[f.Resolve()];
		}
		if (FromDXVision(f.DeclaringType))
		{
			return _m.GetType(f.DeclaringType.FullName)?.Fields.FirstOrDefault((FieldDefinition x) => x.Name == f.Name) ?? throw new InvalidOperationException("DXVision has no " + f.FullName);
		}
		return _m.ImportReference(f);
	}

	/// <summary>
	/// Adds PathFinderFast.ResetSearchState(): clears the path finder's node grid and its open/close markers, so a
	/// path search doesn't depend on the searches before it (the mod resets the finders at a session start and a repair).
	/// </summary>
	private void AddResetSearchState()
	{
		TypeDefinition typeDefinition = Type("Algorithms.PathFinderFast");
		FieldDefinition field = typeDefinition.Fields.Single((FieldDefinition f) => f.Name == "mCalcGrid");
		FieldDefinition field2 = typeDefinition.Fields.Single((FieldDefinition f) => f.Name == "mOpenNodeValue");
		FieldDefinition field3 = typeDefinition.Fields.Single((FieldDefinition f) => f.Name == "mCloseNodeValue");
		MethodDefinition methodDefinition = new MethodDefinition("ResetSearchState", MethodAttributes.Public | MethodAttributes.HideBySig, _m.TypeSystem.Void);
		typeDefinition.Methods.Add(methodDefinition);
		MethodBody body = methodDefinition.Body;
		body.InitLocals = true;
		VariableDefinition variableDefinition = new VariableDefinition(_m.TypeSystem.Object);
		VariableDefinition variableDefinition2 = new VariableDefinition(_m.TypeSystem.Boolean);
		body.Variables.Add(variableDefinition);
		body.Variables.Add(variableDefinition2);
		MethodReference method = Corlib("System.Threading.Monitor", "Enter", "System.Object", "System.Boolean&");
		MethodReference method2 = Corlib("System.Threading.Monitor", "Exit", "System.Object");
		MethodReference method3 = Corlib("System.Array", "Clear", "System.Array", "System.Int32", "System.Int32");
		ILProcessor iLProcessor = body.GetILProcessor();
		Instruction instruction = iLProcessor.Create(OpCodes.Ret);
		Instruction instruction2 = iLProcessor.Create(OpCodes.Ldarg_0);
		Instruction instruction3 = iLProcessor.Create(OpCodes.Endfinally);
		iLProcessor.Append(iLProcessor.Create(OpCodes.Ldarg_0));
		iLProcessor.Append(iLProcessor.Create(OpCodes.Stloc, variableDefinition));
		iLProcessor.Append(iLProcessor.Create(OpCodes.Ldc_I4_0));
		iLProcessor.Append(iLProcessor.Create(OpCodes.Stloc, variableDefinition2));
		Instruction instruction4 = iLProcessor.Create(OpCodes.Ldloc, variableDefinition);
		iLProcessor.Append(instruction4);
		iLProcessor.Append(iLProcessor.Create(OpCodes.Ldloca_S, variableDefinition2));
		iLProcessor.Append(iLProcessor.Create(OpCodes.Call, method));
		iLProcessor.Append(iLProcessor.Create(OpCodes.Ldarg_0));
		iLProcessor.Append(iLProcessor.Create(OpCodes.Ldfld, field));
		iLProcessor.Append(iLProcessor.Create(OpCodes.Brfalse_S, instruction2));
		iLProcessor.Append(iLProcessor.Create(OpCodes.Ldarg_0));
		iLProcessor.Append(iLProcessor.Create(OpCodes.Ldfld, field));
		iLProcessor.Append(iLProcessor.Create(OpCodes.Ldc_I4_0));
		iLProcessor.Append(iLProcessor.Create(OpCodes.Ldarg_0));
		iLProcessor.Append(iLProcessor.Create(OpCodes.Ldfld, field));
		iLProcessor.Append(iLProcessor.Create(OpCodes.Ldlen));
		iLProcessor.Append(iLProcessor.Create(OpCodes.Conv_I4));
		iLProcessor.Append(iLProcessor.Create(OpCodes.Call, method3));
		iLProcessor.Append(instruction2);
		iLProcessor.Append(iLProcessor.Create(OpCodes.Ldc_I4_1));
		iLProcessor.Append(iLProcessor.Create(OpCodes.Stfld, field2));
		iLProcessor.Append(iLProcessor.Create(OpCodes.Ldarg_0));
		iLProcessor.Append(iLProcessor.Create(OpCodes.Ldc_I4_2));
		iLProcessor.Append(iLProcessor.Create(OpCodes.Stfld, field3));
		iLProcessor.Append(iLProcessor.Create(OpCodes.Leave_S, instruction));
		Instruction instruction5 = iLProcessor.Create(OpCodes.Ldloc, variableDefinition2);
		iLProcessor.Append(instruction5);
		iLProcessor.Append(iLProcessor.Create(OpCodes.Brfalse_S, instruction3));
		iLProcessor.Append(iLProcessor.Create(OpCodes.Ldloc, variableDefinition));
		iLProcessor.Append(iLProcessor.Create(OpCodes.Call, method2));
		iLProcessor.Append(instruction3);
		iLProcessor.Append(instruction);
		body.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Finally)
		{
			TryStart = instruction4,
			TryEnd = instruction5,
			HandlerStart = instruction5,
			HandlerEnd = instruction
		});
		Note("added PathFinderFast.ResetSearchState");
	}

	/// <summary>
	/// 0.25.17: the engine's every-N-steps checks ask DXSim.Every while DXSim.EveryOn - DXGame.IsIAIterationModule (every
	/// n steps), DXGame.IsFrameIAModule (every n / 2) and DXEntity.IsIAFrameModule (every n / 2, staggered by the
	/// entity's hash; DXComponent's asks its entity's). At a tick rate other than 30 the mod counts them in the game's own
	/// 30-a-second steps (TABMP.Sim.TickScale, through DXSim.EveryFunc), for every caller: also the game's methods
	/// Harmony can't patch (their exception filters), which ran at the tick rate's pace before.
	/// </summary>
	private void AddEvery()
	{
		FieldDefinition on = new FieldDefinition("EveryOn", FieldAttributes.Public | FieldAttributes.Static, _m.TypeSystem.Boolean);
		_dxsim.Fields.Add(on);
		FieldDefinition func = new FieldDefinition("EveryFunc", FieldAttributes.Public | FieldAttributes.Static, _m.ImportReference(typeof(Func<long, int, bool>)));
		_dxsim.Fields.Add(func);
		MethodDefinition every = new MethodDefinition("Every", MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig, _m.TypeSystem.Boolean);
		every.Parameters.Add(new ParameterDefinition("offset", ParameterAttributes.None, _m.TypeSystem.Int64));
		every.Parameters.Add(new ParameterDefinition("n", ParameterAttributes.None, _m.TypeSystem.Int32));
		ILProcessor il = every.Body.GetILProcessor();
		il.Append(il.Create(OpCodes.Ldsfld, func));
		il.Append(il.Create(OpCodes.Ldarg_0));
		il.Append(il.Create(OpCodes.Ldarg_1));
		il.Append(il.Create(OpCodes.Callvirt, _m.ImportReference(typeof(Func<long, int, bool>).GetMethod("Invoke"))));
		il.Append(il.Create(OpCodes.Ret));
		_dxsim.Methods.Add(every);
		Note("added DXSim.EveryOn, EveryFunc and Every (the every-N-steps checks at another tick rate)");
		MethodDefinition hash = Type("DXVision.DXEntity").Methods.Single((MethodDefinition x) => x.Name == "get_HashCode" && x.Parameters.Count == 0);
		EveryPrefix(Method("DXVision.DXGame", "IsIAIterationModule", "Int32"), on, every, null, half: false);
		EveryPrefix(Method("DXVision.DXGame", "IsFrameIAModule", "Int32"), on, every, null, half: true);
		EveryPrefix(Method("DXVision.DXEntity", "IsIAFrameModule", "Int32"), on, every, hash, half: true);
	}

	/// <summary>Inserts at the start of a check (an instance method, n its argument): "if (DXSim.EveryOn) return
	/// DXSim.Every(offset, n or n / 2)" - the offset 0, or the entity's hash (an entity's n of 1 or less: every step).</summary>
	private void EveryPrefix(MethodDefinition m, FieldDefinition on, MethodDefinition every, MethodDefinition hash, bool half)
	{
		MethodBody body = m.Body;
		ILProcessor il = body.GetILProcessor();
		Instruction original = body.Instructions[0];
		List<Instruction> list = new List<Instruction>
		{
			il.Create(OpCodes.Ldsfld, on),
			il.Create(OpCodes.Brfalse, original)
		};
		if (hash != null)
		{
			Instruction hashed = il.Create(OpCodes.Ldarg_0);
			list.Add(il.Create(OpCodes.Ldarg_1));
			list.Add(il.Create(OpCodes.Ldc_I4_1));
			list.Add(il.Create(OpCodes.Bgt, hashed));
			list.Add(il.Create(OpCodes.Ldc_I4_0));
			list.Add(il.Create(OpCodes.Conv_I8));
			list.Add(il.Create(OpCodes.Ldc_I4_1));
			list.Add(il.Create(OpCodes.Call, every));
			list.Add(il.Create(OpCodes.Ret));
			list.Add(hashed);
			list.Add(il.Create(OpCodes.Call, hash));
			list.Add(il.Create(OpCodes.Conv_I8));
		}
		else
		{
			list.Add(il.Create(OpCodes.Ldc_I4_0));
			list.Add(il.Create(OpCodes.Conv_I8));
		}
		list.Add(il.Create(OpCodes.Ldarg_1));
		if (half)
		{
			list.Add(il.Create(OpCodes.Ldc_I4_1));
			list.Add(il.Create(OpCodes.Shr));
		}
		list.Add(il.Create(OpCodes.Call, every));
		list.Add(il.Create(OpCodes.Ret));
		foreach (Instruction item in list)
		{
			il.InsertBefore(original, item);
		}
		Note(m.DeclaringType.Name + "." + m.Name + ": if (DXSim.EveryOn) return DXSim.Every(" + (hash != null ? "hash" : "0") + ", n" + (half ? " / 2" : "") + ")");
	}

	private MethodReference Corlib(string type, string name, params string[] ps)
	{
		MethodDefinition method = ((_m.TypeSystem.Object.Resolve() ?? throw new InvalidOperationException("mscorlib not found")).Module.GetType(type) ?? throw new InvalidOperationException("mscorlib has no " + type)).Methods.Single((MethodDefinition x) => x.Name == name && x.Parameters.Select((ParameterDefinition p) => p.ParameterType.FullName).SequenceEqual(ps));
		return _m.ImportReference(method);
	}

	private TypeDefinition Type(string fullName)
	{
		return _m.GetType(fullName) ?? throw new InvalidOperationException("DXVision has no type " + fullName);
	}

	private MethodDefinition Method(string type, string name, params string[] paramTypes)
	{
		List<MethodDefinition> list = Type(type).Methods.Where((MethodDefinition m) => m.Name == name && m.HasBody && ((paramTypes.Length == 0 && name.StartsWith("get_")) || (paramTypes.Length == 1 && paramTypes[0] == "" && m.Parameters.Count == 0) || (m.Parameters.Count == paramTypes.Length && m.Parameters.Select((ParameterDefinition p) => Short(p.ParameterType)).SequenceEqual(paramTypes)))).ToList();
		if (list.Count != 1)
		{
			throw new InvalidOperationException(string.Format("{0}::{1}({2}): {3} matches", type, name, string.Join(", ", paramTypes), list.Count));
		}
		return list[0];
	}

	private static string Short(TypeReference t)
	{
		string result = t.Name;
		if (t is GenericInstanceType genericInstanceType)
		{
			result = genericInstanceType.ElementType.Name + "<" + string.Join(",", genericInstanceType.GenericArguments.Select(Short)) + ">";
		}
		return result;
	}

	/// <summary>A DXSim entry point by name.</summary>
	private MethodDefinition H(string name)
	{
		return _dxsim.Methods.Single((MethodDefinition m) => m.Name == name);
	}

	/// <summary>
	/// Inserts at the start of <paramref name="m"/>: "if (helper(args)) return [result];". With
	/// <paramref name="resultIsHelperValue"/> the helper returns an object instead: "if non-null, return it".
	/// </summary>
	private void PrefixReturn(MethodDefinition m, string helper, Func<ILProcessor, IEnumerable<Instruction>> args, VariableDefinition result = null, bool resultIsHelperValue = false)
	{
		MethodBody body = m.Body;
		ILProcessor iLProcessor = body.GetILProcessor();
		Instruction target = body.Instructions[0];
		List<Instruction> list = new List<Instruction>();
		list.AddRange(args(iLProcessor));
		list.Add(iLProcessor.Create(OpCodes.Call, H(helper)));
		if (resultIsHelperValue)
		{
			Instruction instruction = iLProcessor.Create(OpCodes.Pop);
			list.Add(iLProcessor.Create(OpCodes.Dup));
			list.Add(iLProcessor.Create(OpCodes.Brfalse, instruction));
			list.Add(iLProcessor.Create(OpCodes.Ret));
			list.Add(instruction);
		}
		else
		{
			list.Add(iLProcessor.Create(OpCodes.Brfalse, target));
			if (result != null)
			{
				list.Add(iLProcessor.Create(OpCodes.Ldloc, result));
			}
			list.Add(iLProcessor.Create(OpCodes.Ret));
		}
		foreach (Instruction item in list)
		{
			iLProcessor.InsertBefore(target, item);
		}
		Note(m.DeclaringType.Name + "." + m.Name + ": if (" + helper + ") return");
	}

	/// <summary>Inserts a call at the start of the method.</summary>
	private void PrefixCall(MethodDefinition m, MethodReference call, Func<ILProcessor, IEnumerable<Instruction>> args, string what)
	{
		MethodBody body = m.Body;
		ILProcessor iLProcessor = body.GetILProcessor();
		Instruction target = body.Instructions[0];
		foreach (Instruction item in args(iLProcessor).Concat(new Instruction[1] { iLProcessor.Create(OpCodes.Call, call) }))
		{
			iLProcessor.InsertBefore(target, item);
		}
		Note(m.DeclaringType.Name + "." + m.Name + ": " + what + " at the start");
	}

	/// <summary>Inserts a call before every return of the method (branches to a return are retargeted to the call).</summary>
	private void BeforeReturn(MethodDefinition m, string helper, Func<ILProcessor, IEnumerable<Instruction>> args)
	{
		MethodBody body = m.Body;
		ILProcessor iLProcessor = body.GetILProcessor();
		foreach (Instruction item in body.Instructions.Where((Instruction i) => i.OpCode == OpCodes.Ret).ToList())
		{
			List<Instruction> list = args(iLProcessor).Concat(new Instruction[1] { iLProcessor.Create(OpCodes.Call, H(helper)) }).ToList();
			foreach (Instruction item2 in list)
			{
				iLProcessor.InsertBefore(item, item2);
			}
			Retarget(body, item, list[0]);
		}
		Note(m.DeclaringType.Name + "." + m.Name + ": " + helper + " before returning");
	}

	/// <summary>Points every branch (and try/handler end) that went to <paramref name="from"/> at <paramref name="to"/>.</summary>
	private static void Retarget(MethodBody b, Instruction from, Instruction to)
	{
		foreach (Instruction instruction in b.Instructions)
		{
			if (instruction.Operand == from)
			{
				instruction.Operand = to;
			}
			else
			{
				if (!(instruction.Operand is Instruction[] array))
				{
					continue;
				}
				for (int i = 0; i < array.Length; i++)
				{
					if (array[i] == from)
					{
						array[i] = to;
					}
				}
			}
		}
		foreach (ExceptionHandler exceptionHandler in b.ExceptionHandlers)
		{
			if (exceptionHandler.TryEnd == from)
			{
				exceptionHandler.TryEnd = to;
			}
			if (exceptionHandler.HandlerEnd == from)
			{
				exceptionHandler.HandlerEnd = to;
			}
		}
	}

	/// <summary>Replaces the calls <paramref name="which"/> selects with calls to a DXSim helper; throws unless exactly <paramref name="expected"/> were found.</summary>
	private void ReplaceCall(MethodDefinition m, Func<MethodReference, bool> which, string helper, int expected)
	{
		int num = 0;
		foreach (Instruction instruction in m.Body.Instructions)
		{
			if ((instruction.OpCode == OpCodes.Call || instruction.OpCode == OpCodes.Callvirt) && instruction.Operand is MethodReference arg && which(arg))
			{
				instruction.OpCode = OpCodes.Call;
				instruction.Operand = H(helper);
				num++;
			}
		}
		if (num != expected)
		{
			throw new InvalidOperationException($"{m.FullName}: {num} calls replaced, expected {expected}");
		}
		Note($"{m.DeclaringType.Name}.{m.Name}: {num} call(s) go through {helper}");
	}

	/// <summary>Loads the given arguments (0 = this for instance methods).</summary>
	private IEnumerable<Instruction> Args(ILProcessor il, params int[] args)
	{
		foreach (int num in args)
		{
			yield return num switch
			{
				3 => il.Create(OpCodes.Ldarg_3), 
				2 => il.Create(OpCodes.Ldarg_2), 
				1 => il.Create(OpCodes.Ldarg_1), 
				0 => il.Create(OpCodes.Ldarg_0), 
				_ => il.Create(OpCodes.Ldarg_S, (byte)num), 
			};
		}
	}

	/// <summary>
	/// Inserts DXSim.Touch(kind, subject, action) before instruction <paramref name="at"/> (which must be
	/// <paramref name="expect"/>): reports that code outside the simulation touches simulation state (physics, world
	/// grid, scene) - the runtime check behind <see cref="TABMP.Sim.OutsideTouch"/>.
	/// </summary>
	private void Touch(MethodDefinition m, int kind, int subjectArg, int actionArg = -1, int at = 0, Code expect = Code.Nop)
	{
		MethodDefinition method = _dxsim.Methods.Single((MethodDefinition x) => x.Name == "Touch");
		MethodBody body = m.Body;
		ILProcessor iLProcessor = body.GetILProcessor();
		if (at >= body.Instructions.Count || (at > 0 && body.Instructions[at].OpCode.Code != expect))
		{
			throw new InvalidOperationException($"{m.FullName}: instruction {at} is not the expected {expect} - a different engine build?");
		}
		Instruction instruction = body.Instructions[at];
		List<Instruction> list = new List<Instruction> { iLProcessor.Create(OpCodes.Ldc_I4, kind) };
		IEnumerable<Instruction> collection;
		if (subjectArg >= 0)
		{
			collection = Args(iLProcessor, subjectArg);
		}
		else
		{
			IEnumerable<Instruction> enumerable = new Instruction[1] { iLProcessor.Create(OpCodes.Ldnull) };
			collection = enumerable;
		}
		list.AddRange(collection);
		IEnumerable<Instruction> collection2;
		if (actionArg >= 0)
		{
			collection2 = Args(iLProcessor, actionArg);
		}
		else
		{
			IEnumerable<Instruction> enumerable = new Instruction[1] { iLProcessor.Create(OpCodes.Ldnull) };
			collection2 = enumerable;
		}
		list.AddRange(collection2);
		list.Add(iLProcessor.Create(OpCodes.Call, method));
		foreach (Instruction item in list)
		{
			iLProcessor.InsertBefore(instruction, item);
		}
		Retarget(body, instruction, list[0]);
		Note($"{m.DeclaringType.Name}.{m.Name}: Touch({kind}) " + ((at == 0) ? "at the start" : ("before instruction " + at)));
	}

	/// <summary>A constant of DXSim (the Touch kinds are defined there).</summary>
	private int Const(string name)
	{
		return (int)_dxsim.Fields.Single((FieldDefinition f) => f.Name == name).Constant;
	}

	/// <summary>
	/// Every hook. The same engine fixes as <see cref="Patches"/>' E patches: the frame's game logic, physics thread,
	/// pause, random numbers (creation, seeding, every draw), keyboard, helper randoms, ids, parallel loops, delayed and
	/// posted work, save reading, path finding and the path cache; then the Touch reports.
	/// </summary>
	private void Inject()
	{
		PrefixReturn(Method("DXVision.DXGame", "UpdateGameLogic", ""), "H_UpdateGameLogic", (ILProcessor il) => Args(il, default(int)));
		PrefixReturn(Method("DXVision.DXGame", "LoadPhysics", ""), "H_LoadPhysics", (ILProcessor il) => Args(il, default(int)));
		BeforeReturn(Method("DXVision.DXGame", "set_Paused", "Boolean"), "H_Paused", (ILProcessor il) => Args(il, 0, 1));
		BeforeReturn(Method("DXVision.DXRandom", ".ctor", ""), "H_RandomCreated", (ILProcessor il) => Args(il, default(int)));
		BeforeReturn(Method("DXVision.DXRandom", ".ctor", "Int32"), "H_RandomSeeded", (ILProcessor il) => Args(il, 0, 1));
		BeforeReturn(Method("DXVision.DXRandom", ".ctor", "Int32[]"), "H_RandomSeededArray", (ILProcessor il) => Args(il, 0, 1));
		MethodDefinition methodDefinition = Method("DXVision.DXRandom", "genrand_uint32", "");
		VariableDefinition v3 = new VariableDefinition(_m.TypeSystem.UInt32);
		methodDefinition.Body.Variables.Add(v3);
		methodDefinition.Body.InitLocals = true;
		PrefixReturn(methodDefinition, "H_NextRandom", (ILProcessor il) => new Instruction[2]
		{
			il.Create(OpCodes.Ldarg_0),
			il.Create(OpCodes.Ldloca, v3)
		}, v3);
		MethodDefinition methodDefinition2 = Method("DXVision.DXHelper_Keyboard", "IsKeyPressed", "DXKeys", "Boolean");
		VariableDefinition v2 = new VariableDefinition(_m.TypeSystem.Boolean);
		methodDefinition2.Body.Variables.Add(v2);
		methodDefinition2.Body.InitLocals = true;
		PrefixReturn(methodDefinition2, "H_KeyPressed", (ILProcessor il) => new Instruction[2]
		{
			il.Create(OpCodes.Ldarg_0),
			il.Create(OpCodes.Ldloca, v2)
		}, v2);
		PrefixReturn(Method("DXVision.DXHelper_Random", "get_Random"), "H_HelperRandom", (ILProcessor il) => new Instruction[0], null, resultIsHelperValue: true);
		PrefixReturn(Method("DXVision.DXBehaviour`1", "get_GlobalRandom"), "H_BehaviourRandom", (ILProcessor il) => new Instruction[0], null, resultIsHelperValue: true);
		BeforeReturn(Method("DXVision.DXEntity", "set_ID", "UInt64"), "H_EntityId", (ILProcessor il) => Args(il, 0, 1));
		ReplaceCall(Method("DXVision.DXGuid", "New", ""), (MethodReference r) => r.Name == "Next" && r.DeclaringType.FullName == "System.Random" && r.Parameters.Count == 0, "H_GuidPart", 2);
		ReplaceCall(Method("DXVision.DXImage", ".ctor", ""), (MethodReference r) => r.Name == "New" && r.DeclaringType.FullName == "DXVision.DXGuid", "H_VisualGuid", 1);
		PrefixReturn(Method("DXVision.DXHelper_Task", "For", "Int32", "Int32", "Action`1<Int32>", "Int32", "Int32"), "H_For1", (ILProcessor il) => Args(il, 0, 1, 2));
		PrefixReturn(Method("DXVision.DXHelper_Task", "For", "Int32", "Int32", "Action`2<Int32,Int32>", "Int32", "Int32"), "H_For2", (ILProcessor il) => Args(il, 0, 1, 2));
		PrefixReturn(Method("DXVision.DXHelper_Task", "For", "Int32", "Int32", "Action`3<Int32,Int32,Int32>", "Int32", "Int32"), "H_For3", (ILProcessor il) => Args(il, 0, 1, 2));
		PrefixReturn(Method("DXVision.DXHelper_Task", "ExecuteWithDelay", "Int32", "Action"), "H_DeferDelayed", (ILProcessor il) => Args(il, 0, 1));
		PrefixReturn(Method("DXVision.DXHelper_Task", "ExecuteWithDelay", "String", "Int32", "Action"), "H_DeferDelayed", (ILProcessor il) => Args(il, 1, 2));
		PrefixReturn(Method("DXVision.DXPostMethodManager", "Invoke", "Action"), "H_PostInvoke", (ILProcessor il) => Args(il, 0, 1));
		MethodDefinition methodDefinition3 = Method("DXVision.Serialization.ZipSerializer", "Read", "String", "String");
		VariableDefinition v = new VariableDefinition(_m.TypeSystem.Object);
		methodDefinition3.Body.Variables.Add(v);
		methodDefinition3.Body.InitLocals = true;
		PrefixReturn(methodDefinition3, "H_Read", (ILProcessor il) => new Instruction[3]
		{
			il.Create(OpCodes.Ldarg_0),
			il.Create(OpCodes.Ldarg_1),
			il.Create(OpCodes.Ldloca, v)
		}, v);
		(string, bool)[] array = new(string, bool)[2]
		{
			("FindPathConcurrent", false),
			("FindPathConcurrentWithHighPriority", true)
		};
		Instruction[] array2;
		for (int l = 0; l < array.Length; l++)
		{
			(string, bool) tuple = array[l];
			string name = tuple.Item1;
			bool item = tuple.Item2;
			MethodBody body = Type("DXVision.DXWorldGrid").Methods.Single((MethodDefinition x) => x.Name == name).Body;
			ILProcessor iLProcessor = body.GetILProcessor();
			Instruction next = body.Instructions.First((Instruction i) => i.OpCode == OpCodes.Stind_Ref).Next;
			array2 = new Instruction[6]
			{
				iLProcessor.Create(OpCodes.Ldarg_0),
				iLProcessor.Create(OpCodes.Ldind_Ref),
				iLProcessor.Create(item ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0),
				iLProcessor.Create(OpCodes.Call, H("H_FindPath")),
				iLProcessor.Create(OpCodes.Brfalse, next),
				iLProcessor.Create(OpCodes.Ret)
			};
			foreach (Instruction instruction in array2)
			{
				iLProcessor.InsertBefore(next, instruction);
			}
			Note("DXWorldGrid." + name + ": if (H_FindPath(pfr)) return, once the request is made");
		}
		BeforeReturn(Method("DXVision.DXWorldGrid", "CancelPathFindingFor", "Object"), "H_PathCancelled", (ILProcessor il) => Args(il, default(int)));
		BeforeReturn(Method("DXVision.DXWorldGrid", "ResetPathsCached", ""), "H_PathCacheReset", (ILProcessor il) => new Instruction[2]
		{
			il.Create(OpCodes.Ldc_I4_0),
			il.Create(OpCodes.Ldc_I4_1)
		});
		BeforeReturn(Method("DXVision.DXWorldGrid", "ResetPathsCachedWithMask", "UInt32"), "H_PathCacheReset", (ILProcessor il) => new Instruction[2]
		{
			il.Create(OpCodes.Ldarg_0),
			il.Create(OpCodes.Ldc_I4_0)
		});
		TypeDefinition typeDefinition = Type("Algorithms.PathFinderFast");
		MethodDefinition methodDefinition4 = typeDefinition.Methods.Single((MethodDefinition x) => x.Name == "FindPath" && x.Parameters.Count == 3);
		FieldDefinition fieldDefinition = typeDefinition.Fields.Single((FieldDefinition f) => f.Name == "mOpenNodeValue");
		MethodBody body2 = methodDefinition4.Body;
		ILProcessor iLProcessor2 = body2.GetILProcessor();
		Collection<Instruction> instructions = body2.Instructions;
		int num = -1;
		for (int n = 0; n + 3 < instructions.Count; n++)
		{
			if (instructions[n].OpCode == OpCodes.Ldfld && instructions[n].Operand == fieldDefinition && instructions[n + 1].OpCode == OpCodes.Ldc_I4_2 && instructions[n + 2].OpCode == OpCodes.Add)
			{
				num = n;
				break;
			}
		}
		if (num < 1)
		{
			throw new InvalidOperationException("PathFinderFast.FindPath: mOpenNodeValue += 2 not found");
		}
		Instruction instruction2 = ((instructions[num - 1].OpCode == OpCodes.Dup) ? instructions[num - 2] : ((instructions[num - 1].OpCode == OpCodes.Ldarg_0 && instructions[num - 2].OpCode == OpCodes.Ldarg_0) ? instructions[num - 2] : null));
		if (instruction2 == null)
		{
			throw new InvalidOperationException("PathFinderFast.FindPath: unexpected code before mOpenNodeValue += 2");
		}
		FieldDefinition field = _dxsim.Fields.Single((FieldDefinition f) => f.Name == "Hooks");
		Instruction[] array3 = new Instruction[8]
		{
			iLProcessor2.Create(OpCodes.Ldsfld, field),
			iLProcessor2.Create(OpCodes.Brfalse, instruction2),
			iLProcessor2.Create(OpCodes.Ldarg_0),
			iLProcessor2.Create(OpCodes.Ldfld, fieldDefinition),
			iLProcessor2.Create(OpCodes.Ldc_I4, 250),
			iLProcessor2.Create(OpCodes.Ble, instruction2),
			iLProcessor2.Create(OpCodes.Ldarg_0),
			iLProcessor2.Create(OpCodes.Call, typeDefinition.Methods.Single((MethodDefinition x) => x.Name == "ResetSearchState"))
		};
		array2 = array3;
		foreach (Instruction instruction3 in array2)
		{
			iLProcessor2.InsertBefore(instruction2, instruction3);
		}
		Retarget(body2, instruction2, array3[0]);
		array3[1].Operand = instruction2;
		array3[5].Operand = instruction2;
		Note("PathFinderFast.FindPath: the node grid is cleared when the markers would wrap");
		int kind = Const("TouchSceneAdd");
		int kind2 = Const("TouchSceneRemove");
		int kind3 = Const("TouchBodySet");
		int kind4 = Const("TouchGridCell");
		int kind5 = Const("TouchCellMove");
		int kind6 = Const("TouchPhysicsQuery");
		int kind7 = Const("TouchBodyNative");
		int kind8 = Const("TouchWorldGrid");
		int kind9 = Const("TouchPhysicsInvoke");
		Touch(Method("DXVision.DXEntity", "SceneChanged", "DXScene"), kind2, 0, -1, 65, Code.Call);
		Touch(Method("DXVision.DXEntity", "SceneChanged", "DXScene"), kind, 0, -1, 2, Code.Call);
		Touch(Method("DXVision.DXEntity", "UpdateWorldGrid", "Boolean"), kind8, 0);
		string[] array4 = new string[9] { "PhysicPosition", "PhysicAngle", "PhysicVelocity", "PhysicForce", "PhysicMass", "BodyType", "PhysicSize", "CategoryMask", "CollisionMask" };
		foreach (string p2 in array4)
		{
			Touch(Type("DXVision.DXPhysicBody").Methods.Single((MethodDefinition x) => x.Name == "set_" + p2), kind3, 0);
		}
		Touch(Type("DXVision.DXPhysicBody").Methods.Single((MethodDefinition x) => x.Name == "CreateSensor"), kind3, 0, -1, 6, Code.Newobj);
		array4 = new string[2] { "ApplyImpulseAtWorldPoint", "ApplyForceAtWorldPoint" };
		foreach (string k in array4)
		{
			Touch(Type("DXVision.DXPhysicBody").Methods.Single((MethodDefinition x) => x.Name == k), kind3, 0);
		}
		array4 = new string[3] { "Create", "CreateCircle", "CreateRectangle" };
		foreach (string j in array4)
		{
			MethodDefinition methodDefinition5 = Type("DXVision.DXPhysicBody").Methods.Single((MethodDefinition x) => x.Name == j && x.IsStatic && x.Parameters.Any((ParameterDefinition p) => p.Name == "userData"));
			Touch(methodDefinition5, kind7, methodDefinition5.Parameters.First((ParameterDefinition p) => p.Name == "userData").Index, -1, 4, Code.Ldsfld);
		}
		Touch(Method("DXVision.DXPhysicBody", "Dispose", ""), kind7, 0, -1, 7, Code.Ldarg_0);
		Touch(Method("DXVision.DXPhysicWorld", "Invoke", "Action"), kind9, -1, 0);
		Touch(Method("DXVision.DXPhysicWorld", "GetEntityInPath", "PointF", "PointF", "UInt32"), kind6, -1);
		Touch(Method("DXVision.DXPhysicWorld", "IsFreePath", "PointF", "PointF", "UInt32"), kind6, -1);
		Touch(Type("DXVision.DXPhysicWorld").Methods.Single((MethodDefinition x) => x.Name == "Space_GetAvailableSpace"), kind6, -1);
		Touch(Type("DXVision.DXPhysicWorld").Methods.Single((MethodDefinition x) => x.Name == "GetNearestEntity"), kind6, -1);
		Touch(Method("DXVision.DXPhysicWorld", "EntitiesAt", "RectangleF", "UInt32", "List`1<T>"), kind6, -1, -1, 15, Code.Ldsfld);
		Touch(Method("DXVision.DXPhysicWorld", "EntitiesAt", "PointF", "Single", "UInt32", "List`1<T>"), kind6, -1, -1, 21, Code.Ldsfld);
		Touch(Method("DXVision.DXPhysicWorld", "EntitiesAt", "PointF", "Single", "UInt32", "List`1<DXEntity>"), kind6, -1, -1, 20, Code.Ldsfld);
		Touch(Type("DXVision.DXPhysicWorld").Methods.Single((MethodDefinition x) => x.Name == "FastEntitiesAt"), kind6, -1, -1, 20, Code.Ldsfld);
		Touch(Method("DXVision.DXWorldGrid", "SetCell", "Int32", "Int32", "UInt32", "Boolean"), kind4, -1, -1, 4, Code.Ldc_I4_1);
		Touch(Method("DXVision.DXWorldGrid", "ClearCellFor", "DXEntity"), kind5, 0, -1, 8, Code.Ldarg_0);
		Touch(Method("DXVision.DXWorldGrid", "SetNewCellFor", "DXEntity"), kind5, 0, -1, 5, Code.Ldarg_0);
		Touch(Method("DXVision.DXWorldGrid", "SetNewCellFor", "DXEntity", "PointF"), kind5, 0, -1, 155, Code.Ldarg_0);
		Touch(Method("DXVision.DXWorldGrid", "SetNewCellFor", "DXEntity", "PointF"), kind5, 0, -1, 36, Code.Ldarg_0);
	}
}
