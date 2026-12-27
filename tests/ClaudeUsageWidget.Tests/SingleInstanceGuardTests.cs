using ClaudeUsageWidgetProvider;
using Xunit;

namespace ClaudeUsageWidget.Tests;

public sealed class SingleInstanceGuardTests
{
    [Fact]
    public void TryAcquire_RefusesSecondOwnerWithoutTakingOver()
    {
        var name = $"Local\\ClaudeUsageWidget.Tests.{Guid.NewGuid():N}";

        using var first = SingleInstanceGuard.TryAcquire(name);
        using var second = SingleInstanceGuard.TryAcquire(name);

        Assert.NotNull(first);
        Assert.Null(second);
    }

    [Fact]
    public void TryAcquire_SecondInstanceSignalsActivation()
    {
        var name = $"Local\\ClaudeUsageWidget.Tests.{Guid.NewGuid():N}";
        using var fired = new ManualResetEventSlim();
        using var first = SingleInstanceGuard.TryAcquire(name, () => fired.Set());
        Assert.NotNull(first);

        using var second = SingleInstanceGuard.TryAcquire(name);

        Assert.Null(second);
        Assert.True(fired.Wait(TimeSpan.FromSeconds(5)), "Activation callback was not invoked.");
    }
}
