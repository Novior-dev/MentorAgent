using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Routing;

namespace Novior.MentorAgent.Core;

/// <summary>
/// Story 2036 — waits until a circuit's <see cref="NavigationManager"/> shows the page at a URL: the browser said it went
/// there. Made before the navigation is asked, so its change cannot be missed; disposed, it stops listening.
/// </summary>
internal sealed class MentorLocationWait : IDisposable
{
    private readonly NavigationManager _navigation;
    private readonly string _url;
    private readonly TaskCompletionSource _arrived = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal MentorLocationWait(NavigationManager navigation, string url)
    {
        _navigation = navigation;
        _url = url;
        _navigation.LocationChanged += OnLocationChanged;
    }

    private void OnLocationChanged(object? sender, LocationChangedEventArgs e)
    {
        try
        {
            if (MentorOrchestrator.SamePagePath(_navigation.ToBaseRelativePath(e.Location), _url))
                _arrived.TrySetResult();
        }
        catch (ArgumentException)
        {
            // A location outside the application's base: not the page waited for.
        }
    }

    /// <summary>True once the page is shown; false when <paramref name="timeoutMs"/> passed first.</summary>
    internal async Task<bool> WaitAsync(int timeoutMs, CancellationToken ct)
    {
        try
        {
            await _arrived.Task.WaitAsync(TimeSpan.FromMilliseconds(Math.Max(0, timeoutMs)), ct);
            return true;
        }
        catch (TimeoutException)
        {
            // BUG-308: the browser may have said so before the time was up, and only the end of this wait came late,
            // queued behind a busy thread pool, which the timer that ends it does not wait for.
            return _arrived.Task.IsCompleted;
        }
    }

    public void Dispose() => _navigation.LocationChanged -= OnLocationChanged;
}
