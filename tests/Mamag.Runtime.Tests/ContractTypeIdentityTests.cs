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

    [Fact]
    public void Retry_policies_recognize_both_current_and_persisted_exception_names()
    {
        var failure = new WorkflowStateException("committed operation cannot be replayed");
        var legacy = new RetryPolicy { NonRetryableErrorTypes = ["Penghou.Zhinu.ZhinuException"] };
        var current = new RetryPolicy { NonRetryableErrorTypes = [typeof(WorkflowStateException).FullName!] };

        legacy.IsRetryable(failure).Should().BeFalse();
        current.IsRetryable(failure).Should().BeFalse();
        legacy.IsRetryable(new InvalidOperationException()).Should().BeTrue();
    }
}
