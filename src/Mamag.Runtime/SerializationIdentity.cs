using System.Security.Cryptography;
using System.Text;

namespace Mamag.Runtime;

internal static class SerializationIdentity
{
    public static string TypeId(Type type) =>
        $"{ContractTypeIdentity.FullName(type)}, {ContractTypeIdentity.AssemblyName(type)}";

    public static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)))
            .ToLowerInvariant();

    public static Guid HashId(string value) =>
        new(SHA256.HashData(Encoding.UTF8.GetBytes(value)).AsSpan(0, 16));
}
