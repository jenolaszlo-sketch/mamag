using FluentAssertions;

namespace Mamag.Language.Compiler.Tests;

public sealed class ScaffoldingTests
{
    [Fact]
    public void CompilerAssembly_HasExpectedIdentity()
    {
        typeof(AssemblyMarker).Assembly.GetName().Name
            .Should().Be("Mamag.Language.Compiler");
    }
}
