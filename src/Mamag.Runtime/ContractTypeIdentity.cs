using System.Reflection;

namespace Mamag.Runtime;

// Persisted runtime and activity contract IDs predate the Mamag CLR names.
// Derive the historical wire identity from the current type. Host-owned types
// keep their own CLR identity, including in arguments of framework generics.
internal static class ContractTypeIdentity
{
    private static readonly IReadOnlyDictionary<string, (string Name, string Version)> Historical =
        new Dictionary<string, (string, string)>(StringComparer.Ordinal)
        {
            ["Mamag.Runtime"] = ("Penghou.Zhinu", "0.2.0.0"),
            ["Mamag.Runtime.Sqlite"] = ("Penghou.Zhinu.Sqlite", "0.2.0.0"),
            ["Mamag.Runtime.Hosting"] = ("Penghou.Zhinu.Hosting", "0.2.0.0"),
            ["Mamag.Runtime.Hosting.AspNetCore"] = ("Penghou.Zhinu.Hosting.AspNetCore", "0.2.0.0"),
            ["Mamag.Runtime.OpenTelemetry"] = ("Penghou.Zhinu.OpenTelemetry", "0.2.0.0"),
            ["Mamag.Runtime.Testing"] = ("Penghou.Zhinu.Testing", "0.2.0.0"),
            ["Mamag.Runtime.Agents"] = ("Penghou.Zhinu.Agents", "0.2.0.0"),
            ["Mamag.Language"] = ("Penghou.Fuwen", "0.1.0.0"),
            ["Mamag.Language.Compiler"] = ("Penghou.Fuwen.Compiler", "0.1.0.0"),
            ["Mamag.Language.Runtime"] = ("Penghou.Fuwen.Zhinu", "0.1.0.0"),
            ["Mamag.Language.Inference.Baize"] = ("Penghou.Fuwen.Baize", "0.1.0.0")
        };

    public static string? AssemblyName(Type type)
    {
        var current = type.Assembly.GetName().Name;
        return current is not null && Historical.TryGetValue(current, out var historical)
            ? historical.Name
            : current;
    }

    public static string? FullName(Type type)
    {
        if (type.FullName is not { } current)
            return null;

        if (type.GetElementType() is { } element)
        {
            // The runtime supplies the suffix, including the distinction between
            // vectors and non-vector rank-one arrays.
            return FullName(element) + current[element.FullName!.Length..];
        }

        if (type.IsConstructedGenericType)
        {
            var definition = FullName(type.GetGenericTypeDefinition());
            var arguments = type.GetGenericArguments().Select(argument => $"[{FullName(argument)}, {AssemblyIdentity(argument.Assembly)}]");
            return $"{definition}[{string.Join(",", arguments)}]";
        }

        var assembly = type.Assembly.GetName().Name;
        return assembly is not null && Historical.TryGetValue(assembly, out var historical) &&
               current.StartsWith(assembly + ".", StringComparison.Ordinal)
            ? historical.Name + current[assembly.Length..]
            : current;
    }

    private static string? AssemblyIdentity(Assembly assembly)
    {
        var name = assembly.GetName().Name;
        return name is not null && Historical.TryGetValue(name, out var historical)
            ? $"{historical.Name}, Version={historical.Version}, Culture=neutral, PublicKeyToken=null"
            : assembly.FullName;
    }
}
