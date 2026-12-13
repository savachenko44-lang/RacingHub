using FFBeast.Core.Diagnostics;

namespace FFBeast.Core.Tests;

/// <summary>
/// M-03: command-line and bound validation must fail in a controlled way before any HID
/// access. NaN/Infinity/overflow-sized values and a feature bound that does not exceed the
/// adapter watchdog are rejected with a message, not an unhandled exception.
/// </summary>
public sealed class ProbeCommandLineTests
{
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(2);

    [Theory]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    [InlineData("-Infinity")]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("abc")]
    [InlineData("1e300")]
    [InlineData("601")]
    public void TryParse_RejectsUnusableSecondValues(string value)
    {
        bool parsed = ProbeCommandLine.TryParse(
            ["--telemetry-seconds", value],
            Watchdog,
            out _,
            out string? error);

        Assert.False(parsed);
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void TryParse_RejectsMissingValue()
    {
        bool parsed = ProbeCommandLine.TryParse(["--telemetry-seconds"], Watchdog, out _, out string? error);

        Assert.False(parsed);
        Assert.Contains("Missing value", error);
    }

    [Fact]
    public void TryParse_RejectsUnknownArgument()
    {
        bool parsed = ProbeCommandLine.TryParse(["--save-settings"], Watchdog, out _, out string? error);

        Assert.False(parsed);
        Assert.Contains("Unknown argument", error);
    }

    [Fact]
    public void TryParse_RejectsFeatureTimeoutThatDoesNotExceedWatchdog()
    {
        Assert.False(ProbeCommandLine.TryParse(["--feature-timeout-seconds", "2"], Watchdog, out _, out string? error));
        Assert.Contains("must exceed", error);

        Assert.False(ProbeCommandLine.TryParse(["--feature-timeout-seconds", "1.5"], Watchdog, out _, out error));
        Assert.Contains("must exceed", error);
    }

    [Fact]
    public void TryParse_AcceptsFeatureTimeoutAboveWatchdog()
    {
        bool parsed = ProbeCommandLine.TryParse(["--feature-timeout-seconds", "2.5"], Watchdog, out ProbeOptions options, out string? error);

        Assert.True(parsed);
        Assert.Null(error);
        Assert.True(options.FeatureTimeout > Watchdog);
    }

    [Fact]
    public void TryParse_AcceptsValidValues()
    {
        bool parsed = ProbeCommandLine.TryParse(
            ["--telemetry-seconds", "0.5", "--feature-timeout-seconds", "3", "--close-timeout-seconds", "1.5"],
            Watchdog,
            out ProbeOptions options,
            out string? error);

        Assert.True(parsed);
        Assert.Null(error);
        Assert.Equal(TimeSpan.FromSeconds(0.5), options.TelemetryWindow);
        Assert.Equal(TimeSpan.FromSeconds(3), options.FeatureTimeout);
        Assert.Equal(TimeSpan.FromSeconds(1.5), options.PhysicalCloseTimeout);
    }

    [Fact]
    public void Runner_AcceptsDefaults()
    {
        _ = new ProbeRunner();
    }

    [Fact]
    public void Runner_RejectsNonPositiveBounds()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new ProbeRunner(new ProbeOptions { TelemetryWindow = TimeSpan.Zero }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ProbeRunner(new ProbeOptions { EnumerateTimeout = TimeSpan.FromSeconds(-1) }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ProbeRunner(new ProbeOptions { OpenTimeout = TimeSpan.FromMilliseconds(-1) }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ProbeRunner(new ProbeOptions { FeatureTimeout = TimeSpan.Zero }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ProbeRunner(new ProbeOptions { PhysicalCloseTimeout = TimeSpan.Zero }));
    }

    [Fact]
    public void Runner_RejectsOversizedBounds()
    {
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new ProbeRunner(new ProbeOptions { TelemetryWindow = ProbeOptions.MaxTimeout + TimeSpan.FromSeconds(1) }));
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new ProbeRunner(new ProbeOptions { PhysicalCloseTimeout = TimeSpan.MaxValue }));
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new ProbeRunner(new ProbeOptions { EnumerateTimeout = TimeSpan.FromDays(400) }));
    }
}
