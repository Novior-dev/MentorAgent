using FluentAssertions;
using Novior.MentorAgent.Abstractions.Interfaces;
using Novior.MentorAgent.Abstractions.Models;
using Novior.MentorAgent.Core;
using Novior.MentorAgent.Tests.Harness;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Novior.MentorAgent.Tests.Desktop;

/// <summary>
/// The library's hosted services in a WPF or Windows Forms window (story 1304).
///
/// <para>
/// Without a generic host nobody starts an <see cref="IHostedService"/>. The warm-up of
/// <c>WarmUpAtStartup</c> never runs, so the first message pays for it. A custom <see cref="IMentorMetricsStore"/> is
/// not read when the window opens, not written on <c>MetricsPersistenceInterval</c> and not written when it closes, so
/// the dashboard starts from zero and loses what it counted. The README shows the window starting them itself after
/// <c>BuildServiceProvider()</c> and stopping them, in reverse order, when it closes: these tests run that code as it
/// is written there.
/// </para>
/// </summary>
public sealed class DesktopHostedServicesTests
{
    private static MentorHostFixture Desktop(RecordingStore store) =>
        MentorHostFixture.Create(
            o =>
            {
                o.WarmUpAtStartup = true;
                o.WarmUpChatModel = false;
            },
            // Before AddMentorAgent, the documented position: only then is the persistence service registered.
            configureServices: s => s.AddSingleton<IMentorMetricsStore>(store),
            withHostEnvironment: false,
            withAuthenticationState: false);

    // The README's code: start every hosted service in the container, then stop them in reverse order.
    private static async Task<IReadOnlyList<IHostedService>> StartHostedServicesAsync(IServiceProvider provider)
    {
        var hosted = provider.GetServices<IHostedService>().ToList();
        foreach (var service in hosted)
            await service.StartAsync(CancellationToken.None);
        return hosted;
    }

    private static async Task StopHostedServicesAsync(IReadOnlyList<IHostedService> hosted)
    {
        for (var i = hosted.Count - 1; i >= 0; i--)
            await hosted[i].StopAsync(CancellationToken.None);
    }

    private static MentorWarmUpService WarmUp(MentorHostFixture host) =>
        host.Scope.ServiceProvider.GetServices<IHostedService>().OfType<MentorWarmUpService>().Single();

    [Fact]
    public async Task The_container_holds_the_warm_up_and_the_metrics_persistence()
    {
        await using var host = Desktop(new RecordingStore());

        host.Scope.ServiceProvider.GetServices<IHostedService>().Select(s => s.GetType().Name)
            .Should().BeEquivalentTo(["MentorWarmUpService", "MentorMetricsPersistenceService"],
                "these are the two the main package registers; Server and Scanner add their own only in a web host");
    }

    [Fact]
    public async Task Started_by_the_window_the_warm_up_runs_and_the_metrics_store_is_read_and_written()
    {
        var store = new RecordingStore();
        await using var host = Desktop(store);

        var hosted = await StartHostedServicesAsync(host.Scope.ServiceProvider);

        store.Loads.Should().Be(1, "the persistence service seeds the dashboard from the store when it starts");
        var warmUp = WarmUp(host).Completed.Task;
        (await Task.WhenAny(warmUp, Task.Delay(TimeSpan.FromSeconds(10)))).Should().BeSameAs(warmUp,
            "without a host lifetime the warm-up starts at once instead of waiting for ApplicationStarted");
        host.Logs.Records.Should().Contain(r => r.Message.Contains("Warm-up finished", StringComparison.Ordinal),
            host.Logs.WarningText);

        await StopHostedServicesAsync(hosted);

        store.Saves.Should().BeGreaterThanOrEqualTo(1, "stopping the persistence service writes the last snapshot");
    }

    [Fact]
    public async Task Not_started_the_warm_up_never_runs_and_the_metrics_store_is_never_touched()
    {
        var store = new RecordingStore();
        await using (var host = Desktop(store))
        {
            _ = host.Orchestrator;
            await Task.Delay(500);

            WarmUp(host).Completed.Task.IsCompleted.Should().BeFalse("nobody called StartAsync: there is no host");
            host.Logs.Records.Should().NotContain(r => r.Message.Contains("Warm-up", StringComparison.Ordinal));
            store.Loads.Should().Be(0, "the dashboard is not seeded from the store");
        }

        store.Saves.Should().Be(0, "and disposing the container does not write it either: only StopAsync does");
    }

    private sealed class RecordingStore : IMentorMetricsStore
    {
        private int _loads, _saves;
        internal int Loads => Volatile.Read(ref _loads);
        internal int Saves => Volatile.Read(ref _saves);

        public Task<MentorMetricsSnapshot?> LoadForSeedAsync(CancellationToken ct = default)
        {
            Interlocked.Increment(ref _loads);
            return Task.FromResult<MentorMetricsSnapshot?>(null);
        }

        public Task SaveAsync(MentorMetricsSnapshot snapshot, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _saves);
            return Task.CompletedTask;
        }
    }
}
