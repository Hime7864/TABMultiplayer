using System;
using System.IO;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;
using TABMP.Rendering;

namespace TABMP.Weaving;

/// <summary>Only the desktop platform constructs a concrete renderer. Keep its window, input, sound and video,
/// and give it an IDXRenderer rather than changing DXVision (the engine shared with other players).</summary>
internal static class RendererWeaver
{
	internal static byte[] Weave(byte[] desktop)
	{
		using var module = ModuleDefinition.ReadModule(new MemoryStream(desktop));
		var platform = module.GetType("DXPlatform_Desktop.DXPlatform_DirectX");
		var field = platform?.Fields.FirstOrDefault(f => f.Name == "_Renderer");
		var oldRenderer = module.GetType("DXPlatform_Desktop.DXRender_SlimDX");
		var getRenderer = platform?.Methods.FirstOrDefault(m => m.Name == "GetRenderer");
		var window = platform?.Methods.FirstOrDefault(m => m.Name == "get_Window");
		var releaseInput = module.GetType("DXPlatform_Desktop.Helper")?.Methods.FirstOrDefault(m => m.Name == "DisposeInput");
		if (oldRenderer == null || field?.FieldType != oldRenderer || getRenderer?.ReturnType.FullName != "DXVision.IDXRenderer" ||
			window == null || releaseInput == null || !releaseInput.IsStatic || releaseInput.HasParameters)
		{
			throw new InvalidDataException("Unexpected desktop renderer contract");
		}

		field.FieldType = getRenderer.ReturnType;
		var create = module.ImportReference(typeof(DesktopGraphics).GetMethod(nameof(DesktopGraphics.TryCreate)));
		int created = 0, released = 0;
		foreach (var method in platform.Methods)
		{
			if (!method.HasBody) continue;
			var il = method.Body.GetILProcessor();
			foreach (var instruction in method.Body.Instructions.ToArray())
			{
				if (!(instruction.Operand is MethodReference call)) continue;
				if (call.DeclaringType.FullName == field.FieldType.FullName && call.Name == "FinishRenderer")
				{
					// The old renderer used to own the platform's gamepad shutdown. DisposeInput clears
					// the handle, so the original shutdown is safe on the compatibility path too.
					il.InsertAfter(instruction, il.Create(OpCodes.Call, releaseInput));
					released++;
				}
				if (call.DeclaringType != oldRenderer) continue;
				if (instruction.OpCode == OpCodes.Newobj && !call.HasParameters && instruction.Next.Operand == field)
				{
					// The platform calls InitRenderer after storing the result. DX11 initializes here so a
					// failed device creation can still use the original constructor, before DXImage uploads.
					il.InsertBefore(instruction, il.Create(OpCodes.Ldarg_0));
					il.InsertBefore(instruction, il.Create(OpCodes.Call, window));
					il.InsertBefore(instruction, il.Create(OpCodes.Call, create));
					il.InsertBefore(instruction, il.Create(OpCodes.Dup));
					il.InsertBefore(instruction, il.Create(OpCodes.Brtrue_S, instruction.Next));
					il.InsertBefore(instruction, il.Create(OpCodes.Pop));
					created++;
					continue;
				}
				// Monitor queries are the only calls outside IDXRenderer. They use the platform's
				// window coordinates; don't construct a second graphics device to answer them.
				var query = typeof(DesktopGraphics).GetMethod(call.Name);
				var receiver = call.HasParameters ? instruction.Previous.Previous : instruction.Previous;
				if (query == null || !query.IsStatic || query.GetParameters().Length != call.Parameters.Count ||
					query.ReturnType.FullName != call.ReturnType.FullName || receiver.OpCode != OpCodes.Ldfld ||
					receiver.Operand != field || receiver.Previous.OpCode != OpCodes.Ldarg_0)
				{
					throw new InvalidDataException("Unexpected desktop call: " + call.FullName);
				}
				receiver.Previous.OpCode = OpCodes.Nop;
				receiver.OpCode = OpCodes.Nop;
				receiver.Operand = null;
				instruction.OpCode = OpCodes.Call;
				instruction.Operand = module.ImportReference(query);
			}
		}
		if (created == 0 || released == 0) throw new InvalidDataException("Desktop renderer lifetime not found");
		using var output = new MemoryStream();
		module.Write(output);
		return output.ToArray();
	}
}
