using ClaudeUsageWidgetProvider;
using Xunit;

namespace ClaudeUsageWidget.Core.Tests;

public sealed class AsyncOperationGateTests
{
    [Fact]
    public async Task TryRunAsync_skips_a_second_call_until_the_first_finishes()
    {
        var gate = new AsyncOperationGate();
        var release = new TaskCompletionSource();
        var first = gate.TryRunAsync(() => release.Task);

        Assert.False(await gate.TryRunAsync(() => Task.CompletedTask));

        release.SetResult();

        Assert.True(await first);
    }

    [Fact]
    public async Task TryRunAsync_releases_the_gate_when_the_action_fails()
    {
        var gate = new AsyncOperationGate();

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => gate.TryRunAsync(() => Task.FromException(new InvalidOperationException())));

        Assert.True(await gate.TryRunAsync(() => Task.CompletedTask));
    }

    [Fact]
    public async Task RunAsync_waits_for_an_active_operation_then_runs()
    {
        var gate = new AsyncOperationGate();
        var release = new TaskCompletionSource();
        var first = gate.TryRunAsync(() => release.Task);
        bool secondRan = false;

        var second = gate.RunAsync(() =>
        {
            secondRan = true;
            return Task.CompletedTask;
        });

        Assert.False(second.IsCompleted);

        release.SetResult();

        await Task.WhenAll(first, second);
        Assert.True(secondRan);
    }
}
