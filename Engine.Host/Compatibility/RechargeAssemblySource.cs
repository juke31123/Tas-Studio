using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using Mono.Cecil;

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
        // Carry the exported field until the offline physics-box adapter can
        // model it. The contact guard still rejects these surfaces.
        game.MainModule.GetType("Movement").Fields.Add(
            new FieldDefinition(field.Name, field.Attributes, game.MainModule.TypeSystem.Boolean));
    }
}
