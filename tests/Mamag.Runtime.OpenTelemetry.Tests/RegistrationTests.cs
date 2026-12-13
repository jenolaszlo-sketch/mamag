using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using Mamag.Runtime.OpenTelemetry;

namespace Mamag.Runtime.OpenTelemetry.Tests;

public sealed class RegistrationTests
{
    [Fact]
    public async Task AddMamagInstrumentation_RegistersProvidersWithoutExporter()
    {
        var services = new ServiceCollection();
        services.AddOpenTelemetry().AddMamagInstrumentation();

        await using var provider = services.BuildServiceProvider();

        provider.GetService<TracerProvider>().Should().NotBeNull();
        provider.GetService<MeterProvider>().Should().NotBeNull();
    }
}
