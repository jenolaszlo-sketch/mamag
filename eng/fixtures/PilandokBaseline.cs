using System.Reflection;
using System.Text.Json;

var loaded = args.Select(name => Assembly.Load(new AssemblyName(name)))
    .Select(assembly => new { Assembly = assembly.FullName, PublicTypes = assembly.GetExportedTypes().Length })
    .ToArray();
if (loaded.Length != 7 || loaded.Any(entry => entry.PublicTypes == 0))
    throw new InvalidOperationException("The published Pilandok package surfaces did not all load.");
Console.WriteLine(JsonSerializer.Serialize(loaded));
