using FanucStudio.Contracts.Models;
using FanucStudio.Desktop.Services;
using Xunit;

namespace FanucStudio.Tests;

public sealed class CrashBackoffPolicyTests
{
    [Fact]
    public void Returns_1s_2s_then_null_on_third_crash_within_60s()
    {
        var now = new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
        var policy = new CrashBackoffPolicy(clock: () => now);

        Assert.Equal(TimeSpan.FromSeconds(1), policy.RecordCrash());
        now = now.AddSeconds(10);
        Assert.Equal(TimeSpan.FromSeconds(2), policy.RecordCrash());
        now = now.AddSeconds(10);
        Assert.Null(policy.RecordCrash());
        Assert.True(policy.IsPaused);
    }

    [Fact]
    public void Resets_cleanly_after_60s_quiet_window()
    {
        var now = new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
        var policy = new CrashBackoffPolicy(clock: () => now);

        Assert.Equal(TimeSpan.FromSeconds(1), policy.RecordCrash());
        now = now.AddSeconds(5);
        Assert.Equal(TimeSpan.FromSeconds(2), policy.RecordCrash());

        now = now.AddSeconds(61);
        Assert.Equal(TimeSpan.FromSeconds(1), policy.RecordCrash());
        Assert.False(policy.IsPaused);
    }

    [Fact]
    public void Expires_only_crashes_outside_sliding_60s_window()
    {
        var now = new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
        var policy = new CrashBackoffPolicy(clock: () => now);

        Assert.Equal(TimeSpan.FromSeconds(1), policy.RecordCrash()); // t=0
        now = now.AddSeconds(30);
        Assert.Equal(TimeSpan.FromSeconds(2), policy.RecordCrash()); // t=30
        now = now.AddSeconds(31);
        Assert.Equal(TimeSpan.FromSeconds(2), policy.RecordCrash()); // t=61 (t=0 expired; 2 crashes in window)
    }

    [Fact]
    public void Supports_full_1s_2s_5s_10s_backoff_schedule_when_limit_allows()
    {
        var now = new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
        var policy = new CrashBackoffPolicy(maxCrashesInWindow: 5, clock: () => now);

        Assert.Equal(TimeSpan.FromSeconds(1), policy.RecordCrash());
        Assert.Equal(TimeSpan.FromSeconds(2), policy.RecordCrash());
        Assert.Equal(TimeSpan.FromSeconds(5), policy.RecordCrash());
        Assert.Equal(TimeSpan.FromSeconds(10), policy.RecordCrash());
        Assert.Null(policy.RecordCrash());
    }

    [Fact]
    public void Reset_clears_paused_state()
    {
        var now = new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
        var policy = new CrashBackoffPolicy(clock: () => now);

        policy.RecordCrash();
        policy.RecordCrash();
        Assert.Null(policy.RecordCrash());
        Assert.True(policy.IsPaused);

        policy.Reset();
        Assert.False(policy.IsPaused);
        Assert.Equal(TimeSpan.FromSeconds(1), policy.RecordCrash());
    }

    [Fact]
    public void Sidecar_arch_resolution_picks_x86_on_windows_auto_when_bundled()
    {
        const string baseDir = "/app";
        var x86Path = Path.Combine(baseDir, "drivers", "win-x86", "fanuc.exe");
        var x64Path = Path.Combine(baseDir, "drivers", "win-x64", "fanuc.exe");
        var linuxPath = Path.Combine(baseDir, "drivers", "linux-x64", "fanuc");

        var autoBoth = SidecarProcessManager.ResolveExecutable(
            DriverArchitecture.Auto,
            baseDir,
            p => p == x86Path || p == x64Path,
            isWindows: true);
        Assert.Equal("win-x86", autoBoth.Arch);
        Assert.Equal(x86Path, autoBoth.ExecutablePath);

        var autoX64Only = SidecarProcessManager.ResolveExecutable(
            DriverArchitecture.Auto,
            baseDir,
            p => p == x64Path,
            isWindows: true);
        Assert.Equal("win-x64", autoX64Only.Arch);
        Assert.Equal(x64Path, autoX64Only.ExecutablePath);

        var explicitX64 = SidecarProcessManager.ResolveExecutable(
            DriverArchitecture.X64,
            baseDir,
            p => p == x86Path || p == x64Path,
            isWindows: true);
        Assert.Equal("win-x64", explicitX64.Arch);
        Assert.Equal(x64Path, explicitX64.ExecutablePath);

        var linux = SidecarProcessManager.ResolveExecutable(
            DriverArchitecture.Auto,
            baseDir,
            p => p == linuxPath,
            isWindows: false);
        Assert.Equal("linux-x64", linux.Arch);
        Assert.Equal(linuxPath, linux.ExecutablePath);
    }
}
