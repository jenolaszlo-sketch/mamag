using FluentAssertions;
using Mamag.Runtime.Declarative;

namespace Mamag.Runtime.Tests;

public sealed class ContractTypeIdentityTests
{
    [Fact]
    public void Runtime_and_activity_contracts_keep_the_historical_wire_name()
    {
        typeof(WorkflowDefinition).FullName.Should().Be("Mamag.Runtime.WorkflowDefinition");
        SerializationIdentity.TypeId(typeof(WorkflowDefinition))
            .Should().Be("Penghou.Zhinu.WorkflowDefinition, Penghou.Zhinu");
        ActivityContractIdentity.Create(typeof(WorkflowDefinition[]))
            .Should().Be("Penghou.Zhinu.WorkflowDefinition, Penghou.Zhinu[]");
    }

    [Fact]
    public void Nested_framework_arguments_keep_owned_historical_assembly_identity()
    {
        SerializationIdentity.TypeId(typeof(List<WorkflowDefinition[]>))
            .Should().Be("System.Collections.Generic.List`1[[Penghou.Zhinu.WorkflowDefinition[], Penghou.Zhinu, Version=0.2.0.0, Culture=neutral, PublicKeyToken=null]], System.Private.CoreLib");

        var hostType = typeof(List<ContractTypeIdentityTests>);
        SerializationIdentity.TypeId(hostType).Should().Be($"{hostType.FullName}, {hostType.Assembly.GetName().Name}");
    }
}
