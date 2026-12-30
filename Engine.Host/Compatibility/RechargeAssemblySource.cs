using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Mono.Cecil.Rocks;

internal static class RechargeAssemblySource
{
    internal static string SelectFile(string directory)
    {
        const string assemblyFile = "Assembly-CSharp.dll";
        const string loader = "Recharge.Loader";
        using var active = AssemblyDefinition.ReadAssembly(Path.Combine(directory, assemblyFile));
        if (!active.MainModule.AssemblyReferences.Any(reference => reference.Name == loader))
            return assemblyFile;

        string originalFile = assemblyFile + ".recharge-original";
        string originalPath = Path.Combine(directory, originalFile);
        if (!File.Exists(originalPath))
            throw new InvalidDataException("This Recharge installation is missing its original game assembly. Repair the loader in Recharge.");
        using var original = AssemblyDefinition.ReadAssembly(originalPath);
        if (original.Name.FullName != active.Name.FullName ||
            original.MainModule.Mvid != active.MainModule.Mvid ||
            original.MainModule.AssemblyReferences.Any(reference => reference.Name == loader))
            throw new InvalidDataException("Recharge's original game assembly does not match the deployed game. Repair the loader in Recharge.");
        return originalFile;
    }

    internal static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    internal static void AddSurfaceWitness(AssemblyDefinition game, string directory, string source)
    {
        const string activeFile = "Assembly-CSharp.dll";
        const string fieldName = "rechargeNonRefillingBox";
        if (source == activeFile) return;
        using var active = AssemblyDefinition.ReadAssembly(Path.Combine(directory, activeFile));
        var field = active.MainModule.GetType("Movement").Fields.FirstOrDefault(candidate => candidate.Name == fieldName);
        if (field == null) return;
        if (field.IsStatic || field.FieldType.MetadataType != MetadataType.Boolean)
            throw new InvalidDataException("This Recharge version changed the physics-box surface state.");
        // The game exports this field even on maps with no boxes.
        game.MainModule.GetType("Movement").Fields.Add(
            new FieldDefinition(field.Name, field.Attributes, game.MainModule.TypeSystem.Boolean));
    }

    // The local worker runs the original movement code without the loader.
    // Reconnect only the two movement decisions that depend on a box.
    internal static void WireBoxes(ModuleDefinition game, ModuleDefinition shim)
    {
        var movement = game.GetType("Movement");
        var plain = movement.Fields.SingleOrDefault(f => f.Name == "rechargeNonRefillingBox");
        if (plain == null) return;
        MethodReference Hook(string name) => game.ImportReference(shim.GetType("IGTAP.EngineSim.StudioFrameControls").Methods.Single(m => m.Name == name));
        var update = movement.Methods.Single(m => m.Name == "FixedUpdate");
        update.Body.SimplifyMacros();
        var il = update.Body.GetILProcessor();
        int probes = 0;
        foreach (var instruction in update.Body.Instructions.ToArray())
        {
            if (instruction.Operand is not MethodReference { Name: "CompareTag" } ||
                instruction.Previous?.Operand as string != "Ground" ||
                instruction.Previous.Previous?.Operand is not MethodReference { Name: "get_collider" } getter ||
                instruction.Previous.Previous.Previous?.Operand is not VariableDefinition hit ||
                instruction.Next.Operand is not Instruction moss ||
                moss.Next?.Next?.Operand is not MethodReference { Name: "touchedMossyGround" }) continue;
            // A plain box is metal for movement, but must preserve spent abilities.
            var next = instruction.Next;
            il.InsertBefore(next, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(next, il.Create(OpCodes.Ldloca, hit));
            il.InsertBefore(next, il.Create(OpCodes.Call, getter));
            il.InsertBefore(next, il.Create(OpCodes.Call, Hook("IsPlainBox")));
            il.InsertBefore(next, il.Create(OpCodes.Stfld, plain));
            il.InsertBefore(next, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(next, il.Create(OpCodes.Ldfld, plain));
            il.InsertBefore(next, il.Create(OpCodes.Or));
            probes++;
        }
        if (probes == 0 || probes != update.Body.Instructions.Count(i => i.Operand is MethodReference { Name: "touchedMossyGround" }))
            throw new InvalidDataException("Unexpected box surface probes in Movement.");
        update.Body.OptimizeMacros();
        foreach (var name in new[] { "touchedSolidGround", "CheckForSuperJump" })
        {
            var method = movement.Methods.Single(m => m.Name == name);
            method.Body.SimplifyMacros();
            il = method.Body.GetILProcessor();
            var stores = method.Body.Instructions.Where(i => i.OpCode == OpCodes.Stfld &&
                i.Operand is FieldReference current && i.Previous?.Operand is FieldReference max &&
                (current.Name, max.Name) is ("airJumpsLeft", "maxAirJumps") or ("airDashesLeft", "maxAirDashes") or ("wallJumpsLeft", "maxWallJumps")).ToArray();
            if (stores.Length != (name == "touchedSolidGround" ? 3 : 1)) throw new InvalidDataException("Unexpected box refill layout in " + name);
            for (int i = 1; i < stores.Length; ++i)
                if (stores[i].Previous.Previous.Previous.Previous != stores[i-1]) throw new InvalidDataException("Non-contiguous box refills.");
            var start = stores[0].Previous.Previous.Previous;
            foreach (var store in stores)
            {
                if (store.Previous.Previous.Previous.Operand != method.Body.ThisParameter || store.Previous.Previous.Operand != method.Body.ThisParameter)
                    throw new InvalidDataException("Unexpected refill expression.");
            }
            il.InsertBefore(start, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(start, il.Create(OpCodes.Ldfld, plain));
            il.InsertBefore(start, il.Create(OpCodes.Brtrue, stores.Last().Next));
            method.Body.OptimizeMacros();
        }
        var inherit = movement.Methods.Single(m => m.Name == "MovingPlatformMomentumInherit");
        il = inherit.Body.GetILProcessor();
        var first = inherit.Body.Instructions.First();
        il.InsertBefore(first, il.Create(OpCodes.Ldarg_2));
        il.InsertBefore(first, il.Create(OpCodes.Call, Hook("TryBoxJump")));
        il.InsertBefore(first, il.Create(OpCodes.Brfalse, first));
        il.InsertBefore(first, il.Create(OpCodes.Ret));
    }
}
