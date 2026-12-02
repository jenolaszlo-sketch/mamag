using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;

internal static class StartupHook
{
    private static readonly object Gate = new();
    private static readonly string Framework = $"net{Environment.Version.Major}.0";
    private static string? receipt;

    public static void Initialize()
    {
        var directory = Environment.GetEnvironmentVariable("MAMAG_ASSEMBLY_EVIDENCE_DIRECTORY");
        if (string.IsNullOrEmpty(directory))
            return;

        receipt = Path.Combine(directory, $"{Environment.ProcessId}-{Guid.NewGuid():N}.jsonl");
        AppDomain.CurrentDomain.AssemblyLoad += (_, args) => Record(args.LoadedAssembly);
        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            Record(assembly);

        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            if (!File.Exists(receipt))
                return;
            using var process = Process.GetCurrentProcess();
            foreach (ProcessModule module in process.Modules)
            {
                if (Path.GetFileNameWithoutExtension(module.FileName) is "e_sqlite3" or "libe_sqlite3")
                    Write("native", Path.GetFileName(module.FileName), "", "", module.FileName);
            }
        };
    }

    private static void Record(Assembly assembly)
    {
        if (assembly.IsDynamic || string.IsNullOrEmpty(assembly.Location))
            return;
        var name = assembly.GetName().Name!;
        if (!name.StartsWith("Penghou.", StringComparison.Ordinal) &&
            name != "Microsoft.Data.Sqlite" &&
            !name.StartsWith("SQLitePCLRaw.", StringComparison.Ordinal))
            return;

        Write("managed", name, assembly.FullName!, assembly.ManifestModule.ModuleVersionId.ToString(), assembly.Location);
    }

    private static void Write(string kind, string name, string identity, string mvid, string path)
    {
        using var assembly = File.OpenRead(path);
        var record = JsonSerializer.Serialize(new
        {
            kind, name, identity, mvid, path, framework = Framework,
            sha256 = Convert.ToHexString(SHA256.HashData(assembly)).ToLowerInvariant()
        });
        lock (Gate)
            File.AppendAllText(receipt!, record + Environment.NewLine);
    }
}
