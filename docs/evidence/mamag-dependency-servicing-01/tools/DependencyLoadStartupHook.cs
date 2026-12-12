using System.Reflection;
using System.Security.Cryptography;

internal static class StartupHook
{
    private static readonly object Gate = new();
    private static string? receipt;

    public static void Initialize()
    {
        var directory = Environment.GetEnvironmentVariable("MAMAG_DEPENDENCY_LOAD_RECEIPTS");
        if (string.IsNullOrEmpty(directory))
            return;

        receipt = Path.Combine(directory, $"{Environment.ProcessId}.tsv");
        AppDomain.CurrentDomain.AssemblyLoad += (_, args) => Record(args.LoadedAssembly);
        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            Record(assembly);
    }

    private static void Record(Assembly assembly)
    {
        if (assembly.IsDynamic || string.IsNullOrEmpty(assembly.Location))
            return;

        var name = assembly.GetName().Name!;
        if (name is not ("System.Text.Json" or "System.Text.Encodings.Web" or "System.IO.Pipelines") &&
            !name.StartsWith("Penghou.Zhinu", StringComparison.Ordinal))
            return;

        using var file = File.OpenRead(assembly.Location);
        var digest = Convert.ToHexString(SHA256.HashData(file)).ToLowerInvariant();
        var row = string.Join('\t', name, assembly.FullName, assembly.Location, digest, Environment.Version.ToString());
        lock (Gate)
            File.AppendAllText(receipt!, row + Environment.NewLine);
    }
}
