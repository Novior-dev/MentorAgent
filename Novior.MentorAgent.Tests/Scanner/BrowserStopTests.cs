using System.ComponentModel;
using System.Diagnostics;
using FluentAssertions;
using Novior.MentorAgent.Scanner.Cdp;
using Novior.MentorAgent.Tests.Harness;
using Xunit;

namespace Novior.MentorAgent.Tests.Scanner;

/// <summary>
/// Closing the scan's browser does not fail on a helper that cannot be killed, and never leaves the job or the
/// profile behind (BUG-255).
///
/// <para>
/// A browser that did not exit within five seconds of being asked was killed with its whole process tree. A
/// helper already on its way out answers "access denied", and the kill reports it in an
/// <see cref="AggregateException"/>, which the stop did not expect: it left the browser's disposal, skipped
/// the job and the profile, and turned a scan that had worked into an error at its end.
/// </para>
/// </summary>
public sealed class BrowserStopTests
{
    [Fact]
    public void A_kill_that_could_not_reach_a_helper_on_its_way_out_is_not_an_error()
    {
        var stop = () => CdpBrowser.Stop(Process.GetCurrentProcess(), TimeSpan.Zero,
            _ => throw new AggregateException(new Win32Exception(5), new Win32Exception(5)));

        stop.Should().NotThrow("each process the kill could not reach was one that was exiting, or not ours");
    }

    [Fact]
    public void A_kill_that_failed_for_another_reason_too_is_still_an_error()
    {
        var stop = () => CdpBrowser.Stop(Process.GetCurrentProcess(), TimeSpan.Zero,
            _ => throw new AggregateException(new Win32Exception(5), new IOException("something else")));

        stop.Should().Throw<AggregateException>("only a kill whose every failure is harmless is let go");
    }

    [Fact]
    public void A_profile_whose_file_a_helper_holds_for_three_seconds_is_still_deleted()
    {
        // On a busy machine the helpers of a killed browser held its files longer than the 2 seconds the profile was
        // tried for, and the profile stayed until the next scan. Windows refuses to delete a file that is open.
        if (!OperatingSystem.IsWindows()) return;
        var profile = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "mentor-profile-test-" + Guid.NewGuid().ToString("N"))).FullName;
        var held = new FileStream(Path.Combine(profile, "Cookies"), FileMode.Create, FileAccess.ReadWrite, FileShare.None);
        // On a thread of its own: under the release gate's load a delay on the thread pool could come after the 5 seconds,
        // and the test failed with the code right.
        var release = new Thread(() =>
        {
            Thread.Sleep(TimeSpan.FromSeconds(3));
            held.Dispose();
        }) { IsBackground = true };
        release.Start();
        try
        {
            CdpBrowser.DeleteProfile(profile);

            Directory.Exists(profile).Should().BeFalse("the profile is tried for 5 seconds, longer than the helper holds it");
        }
        finally
        {
            release.Join();
            if (Directory.Exists(profile)) Directory.Delete(profile, recursive: true);
        }
    }

    [Fact]
    public void A_profile_whose_file_a_killed_helper_holds_for_seven_seconds_is_deleted_once_the_helper_is_gone()
    {
        // BUG-284: on a busy machine a killed helper of the browser kept its files open longer than the 5 seconds the profile
        // was tried for, and the profile, with the cookies of the scanned page, stayed on the disk. The profile now waits
        // for the job's processes to be gone; here the helper goes, and lets its file go, after 7 seconds.
        if (!OperatingSystem.IsWindows()) return;
        var profile = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "mentor-profile-test-" + Guid.NewGuid().ToString("N"))).FullName;
        var held = new FileStream(Path.Combine(profile, "Cookies"), FileMode.Create, FileAccess.ReadWrite, FileShare.None);
        var gone = false;
        var helper = new Thread(() =>
        {
            Thread.Sleep(TimeSpan.FromSeconds(7));
            held.Dispose();
            Volatile.Write(ref gone, true);
        }) { IsBackground = true };
        helper.Start();
        try
        {
            CdpBrowser.DeleteProfile(profile, () => Volatile.Read(ref gone), CdpBrowser.JobWait);

            Directory.Exists(profile).Should().BeFalse("the profile waits for the helper to be gone, then goes");
        }
        finally
        {
            helper.Join();
            if (Directory.Exists(profile)) Directory.Delete(profile, recursive: true);
        }
    }

    [Fact]
    public void A_profile_no_process_holds_goes_without_waiting_for_a_process_still_ending()
    {
        // BUG-297: on a very busy machine a renderer of the browser, which holds no file of the profile, could take more
        // than the 30 seconds to end, and the profile waited for it, then stayed when the browser's main process still held
        // its files. The profile is now tried while the processes end, and goes as soon as none of its files is held.
        var profile = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "mentor-profile-test-" + Guid.NewGuid().ToString("N"))).FullName;
        File.WriteAllText(Path.Combine(profile, "Cookies"), "");
        using var slow = Process.Start(OperatingSystem.IsWindows()
            ? new ProcessStartInfo("ping", "-n 120 127.0.0.1") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true }
            : new ProcessStartInfo("sleep", "120") { UseShellExecute = false })!;
        try
        {
            var waited = Stopwatch.StartNew();

            CdpBrowser.DeleteProfile(profile, () => slow.HasExited, CdpBrowser.JobWait);

            Directory.Exists(profile).Should().BeFalse();
            waited.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10),
                "the profile goes as soon as no file of it is held, not when every process has ended");
        }
        finally
        {
            if (!slow.HasExited) slow.Kill(entireProcessTree: true);
            if (Directory.Exists(profile)) Directory.Delete(profile, recursive: true);
        }
    }

    [Fact]
    public void A_job_has_ended_only_once_each_of_its_processes_has_a_child_that_outlives_its_parent_too()
    {
        // BUG-284, BUG-297: what the profile waits for. A job that answered "ended" at once would wait for nothing, and one
        // that never did would hold every scan for 30 seconds. The child is started once its parent is in the job, so it
        // is in the job too, and it runs on after its parent is killed, as a browser's helper can.
        if (!OperatingSystem.IsWindows()) return;
        using var parent = Process.Start(new ProcessStartInfo("cmd.exe", "/c set /p go= & ping -n 120 127.0.0.1 >nul")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
        })!;
        using var job = BrowserJob.TryContain(parent);
        try
        {
            job.Should().NotBeNull("Windows puts the process in a job");
            parent.StandardInput.WriteLine("go");
            // The job also holds the parent's console host: the child is told by its name.
            bool ChildInJob() => job!.ProcessIds().Any(id =>
            {
                try
                {
                    using var process = Process.GetProcessById(id);
                    return process.ProcessName.Equals("PING", StringComparison.OrdinalIgnoreCase);
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
                {
                    return false;   // ended meanwhile
                }
            });
            var waited = Stopwatch.StartNew();
            while (!ChildInJob() && waited.Elapsed < TimeSpan.FromSeconds(30)) Thread.Sleep(50);
            ChildInJob().Should().BeTrue("the parent started its child in the job");
            job!.Ended.Should().BeFalse("its processes run");

            parent.Kill();   // the parent only
            parent.WaitForExit(10_000).Should().BeTrue();
            job.Ended.Should().BeFalse("the child runs on");

            job.TerminateAndHold();

            waited.Restart();
            while (!job.Ended && waited.Elapsed < TimeSpan.FromSeconds(30)) Thread.Sleep(50);
            job.Ended.Should().BeTrue("the child ended with the job");
            job.IsEmpty.Should().BeTrue();
            job.IsClosed.Should().BeFalse("ended, the job stays open until it is disposed");
        }
        finally
        {
            if (!parent.HasExited) parent.Kill(entireProcessTree: true);
        }
    }

    [Fact]
    public void A_process_that_ended_before_its_job_was_ended_is_not_waited_for()
    {
        // BUG-297: a process gone before the handles are taken has nothing left to hold, and the profile does not wait the
        // 30 seconds for it. Its console host, in the job too, leaves a moment after it: a few seconds at most are waited.
        if (!OperatingSystem.IsWindows()) return;
        using var helper = Process.Start(new ProcessStartInfo("cmd.exe", "/c set /p go=")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
        })!;
        using var job = BrowserJob.TryContain(helper);
        job.Should().NotBeNull("Windows puts the process in a job");
        helper.StandardInput.WriteLine("go");
        helper.WaitForExit(30_000).Should().BeTrue();

        job!.TerminateAndHold();

        var waited = Stopwatch.StartNew();
        while (!job.Ended && waited.Elapsed < TimeSpan.FromSeconds(10)) Thread.Sleep(50);
        job.Ended.Should().BeTrue("the process had ended, and what was left of the job ended with it");
    }

    [BrowserTheory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Rule", "page.scan-browser")]
    public async Task A_browser_that_does_not_stop_cleanly_still_closes_its_job_and_deletes_its_profile(bool harmless)
    {
        var browser = await CdpBrowser.StartAsync(CdpBrowser.Find(null)!, CancellationToken.None);
        var profile = browser.Profile!;
        browser.ExitWait = TimeSpan.Zero;   // not exited at once: killed
        browser.KillProcess = process =>
        {
            // Killed for real and exited, as the stop's own wait would see it; then the kill reports a failure.
            process.Kill(entireProcessTree: true);
            process.WaitForExit(10_000);
            throw harmless
                ? new AggregateException(new Win32Exception(5))
                : new InvalidDataException("a failure the stop does not know");
        };

        var dispose = async () => await browser.DisposeAsync();

        if (harmless)
            await dispose.Should().NotThrowAsync("a helper on its way out is not the scan's error");
        else
            await dispose.Should().ThrowAsync<InvalidDataException>("an unknown failure is not hidden");
        Directory.Exists(profile).Should().BeFalse("the profile goes also when the stop fails");
        if (OperatingSystem.IsWindows())
            browser.Job!.IsClosed.Should().BeTrue("the job closes also when the stop fails");
    }

    [Fact]
    [Trait("Rule", "page.scan-browser")]
    public void A_profile_whose_file_a_helper_out_of_the_job_holds_is_deleted_once_the_helper_is_gone()
    {
        // BUG-309: on a busy machine the browser could start its helpers before it was put in its job, and they stayed out
        // of it; the browser's sandbox does not let them be put in it afterwards. The profile waited only for the job's
        // processes, was tried for 5 seconds, and stayed while such a helper still held a file of it. Here the helper is
        // started before its parent is put in the job, and holds its file for 10 seconds; its parent is killed at once.
        if (!OperatingSystem.IsWindows()) return;
        var profile = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "mentor-profile-test-" + Guid.NewGuid().ToString("N"))).FullName;
        var file = Path.Combine(profile, "Cookies");
        var hold = "$f = [IO.File]::Open('" + file + "', 'OpenOrCreate', 'ReadWrite', 'None'); Start-Sleep -Seconds 10; $f.Close()";
        var encoded = Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(hold));
        using var parent = Process.Start(new ProcessStartInfo("cmd.exe",
            "/c start \"\" /b powershell -NoProfile -NonInteractive -EncodedCommand " + encoded + " & set /p go=")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
        })!;
        BrowserTree? tree = null;
        try
        {
            bool Held()
            {
                if (!File.Exists(file)) return false;
                try
                {
                    using var _ = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    return false;
                }
                catch (IOException)
                {
                    return true;
                }
            }
            var waited = Stopwatch.StartNew();
            while (!Held() && waited.Elapsed < TimeSpan.FromSeconds(30)) Thread.Sleep(50);
            Held().Should().BeTrue("the helper holds the file");

            var job = BrowserJob.TryContain(parent);
            job.Should().NotBeNull("Windows puts the process in a job");
            tree = BrowserTree.Of(parent);
            tree.ProcessIds.Should().NotBeEmpty("the helper runs").And.NotIntersectWith(job!.ProcessIds(),
                "the helper was started before its parent was put in the job");

            parent.Kill();   // the parent only: the helper, out of the job, runs on
            parent.WaitForExit(10_000).Should().BeTrue();

            CdpBrowser.EndAndDelete(job, profile, parent, tree);

            Directory.Exists(profile).Should().BeFalse("the profile waits for the helper out of the job to be gone, then goes");
        }
        finally
        {
            foreach (var id in tree?.ProcessIds ?? [])
            {
                try
                {
                    using var helper = Process.GetProcessById(id);
                    helper.Kill();
                    helper.WaitForExit(10_000);
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception)
                {
                    // ended already
                }
            }
            tree?.Dispose();
            if (!parent.HasExited) parent.Kill(entireProcessTree: true);
            if (Directory.Exists(profile)) Directory.Delete(profile, recursive: true);
        }
    }
}
