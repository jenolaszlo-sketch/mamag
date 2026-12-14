namespace Mamag.Runtime.Tests;

public sealed class RetryPolicyBoundaryTests
{
    [Fact]
    public void Null_failures_are_rejected_and_unfiltered_failures_can_retry()
    {
        var defaults = new RetryPolicy();
        Assert.Throws<ArgumentNullException>("exception", () => defaults.IsRetryable(null!));
        Assert.True(defaults.IsRetryable(new ArithmeticException()));
        Assert.True(new RetryPolicy { NonRetryableErrorTypes = ["System.TimeoutException"] }
            .IsRetryable(new ArithmeticException()));
    }

    [Fact]
    public void Validation_accepts_exact_boundaries_and_identifies_invalid_settings()
    {
        new RetryPolicy
        {
            MaxAttempts = 1,
            InitialDelay = TimeSpan.Zero,
            BackoffCoefficient = 1,
            MaximumDelay = TimeSpan.Zero,
            JitterFactor = 1,
        }.Validate();
        new RetryPolicy { JitterFactor = 0 }.Validate();

        (RetryPolicy Policy, string Parameter)[] invalid =
        [
            (new() { MaxAttempts = 0 }, nameof(RetryPolicy.MaxAttempts)),
            (new() { InitialDelay = TimeSpan.FromTicks(-1) }, nameof(RetryPolicy.InitialDelay)),
            (new() { BackoffCoefficient = 0.5 }, nameof(RetryPolicy.BackoffCoefficient)),
            (new() { BackoffCoefficient = double.NaN }, nameof(RetryPolicy.BackoffCoefficient)),
            (new() { MaximumDelay = TimeSpan.FromTicks(-1) }, nameof(RetryPolicy.MaximumDelay)),
            (new() { JitterFactor = -0.01 }, nameof(RetryPolicy.JitterFactor)),
            (new() { JitterFactor = 1.01 }, nameof(RetryPolicy.JitterFactor)),
            (new() { JitterFactor = double.NaN }, nameof(RetryPolicy.JitterFactor)),
        ];
        foreach (var (policy, parameter) in invalid)
            Assert.Throws<ArgumentOutOfRangeException>(parameter, policy.Validate);
    }

    [Fact]
    public void Default_backoff_grows_until_the_explicit_delay_cap()
    {
        var policy = new RetryPolicy { InitialDelay = TimeSpan.FromSeconds(2), MaximumDelay = TimeSpan.FromSeconds(5) };
        Assert.Equal(TimeSpan.FromSeconds(2), policy.DelayAfter(1));
        Assert.Equal(TimeSpan.FromSeconds(4), policy.DelayAfter(2));
        Assert.Equal(TimeSpan.FromSeconds(5), policy.DelayAfter(3));
        Assert.Equal(TimeSpan.FromSeconds(8), (policy with { MaximumDelay = null }).DelayAfter(3));
    }
}
