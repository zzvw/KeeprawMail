using KeeprawMail.Core.Sync;

namespace KeeprawMail.Core.Tests.Sync;

public class AccountCriticalSectionTests
{
    [Fact]
    public async Task SameAccountWorkQueuesInsteadOfOverlapping()
    {
        var section = new AccountCriticalSection();
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondStarted = false;

        var first = section.RunAsync("acc", async _ =>
        {
            firstStarted.SetResult();
            await releaseFirst.Task;
            return 1;
        });
        await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        var second = section.RunAsync("acc", _ =>
        {
            secondStarted = true;
            return Task.FromResult(2);
        });

        await Task.Delay(100);
        Assert.False(secondStarted);
        releaseFirst.SetResult();
        Assert.Equal(1, await first);
        Assert.Equal(2, await second);
        Assert.True(secondStarted);
    }
}
