using FluentAssertions;
using Novior.MentorAgent.Core;
using Novior.MentorAgent.Tests.Harness;
using Xunit;

namespace Novior.MentorAgent.Tests.Pages;

/// <summary>
/// BUG-308: <c>navigate_to</c>'s wait for a page read from the routes, on a server whose thread pool is busy. These tests
/// fill the process's thread pool and put it back as it was: they run alone.
/// </summary>
[Collection(BusyThreadPoolCollection.Name)]
public sealed class LocationWaitTests
{
    [Fact]
    [Trait("Rule", "page.navigate-routes")]
    public async Task A_page_the_browser_showed_in_time_is_shown_also_when_the_thread_pool_is_busy()
    {
        var navigation = new TestNavigationManager();
        navigation.StartAt("r/form");
        using var wait = new MentorLocationWait(navigation, "/r/grid");

        ThreadPool.GetMinThreads(out var minWorkers, out var minIo);
        ThreadPool.GetMaxThreads(out var maxWorkers, out var maxIo);
        var busyUntil = DateTime.UtcNow.AddSeconds(2.5);
        void Restore()
        {
            ThreadPool.SetMaxThreads(maxWorkers, maxIo);
            ThreadPool.SetMinThreads(minWorkers, minIo);
        }
        // The cap is as many threads as processors: 4 on the release pipeline's agent. Threads of the pool that the test
        // host keeps blocked can take every one of them, and then nothing queued runs again, not the busy work and not the
        // end of this wait: the run hung until the pipeline's limit. The limits come back from a thread of their own once
        // the busy time is over, whatever the pool does.
        var restorer = new Thread(() =>
        {
            var left = busyUntil - DateTime.UtcNow;
            if (left > TimeSpan.Zero) Thread.Sleep(left);
            Restore();
        }) { IsBackground = true };
        try
        {
            // As many threads as processors, each busy 100 ms at a time until busyUntil: a work item queued now starts
            // about 2 seconds later, as on a server under load.
            ThreadPool.SetMinThreads(Environment.ProcessorCount, minIo).Should().BeTrue();
            ThreadPool.SetMaxThreads(Environment.ProcessorCount, maxIo).Should().BeTrue();
            void Busy(object? _)
            {
                var spin = System.Diagnostics.Stopwatch.StartNew();
                while (spin.ElapsedMilliseconds < 100) { }
                if (DateTime.UtcNow < busyUntil) ThreadPool.QueueUserWorkItem(Busy);
            }
            restorer.Start();
            for (var i = 0; i < Environment.ProcessorCount * 20; i++) ThreadPool.QueueUserWorkItem(Busy);

            // The browser says it shows the page 100 ms later, on a thread of its own, as a circuit hears it.
            new Thread(() =>
            {
                Thread.Sleep(100);
                navigation.Arrive("r/grid");
            }) { IsBackground = true }.Start();

            (await wait.WaitAsync(1000, CancellationToken.None)).Should().BeTrue(
                "the browser showed the page 900 ms before the time was up; only the end of the wait came late");
        }
        finally
        {
            Restore();
        }
    }
}

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class BusyThreadPoolCollection
{
    public const string Name = "Busy thread pool";
}
