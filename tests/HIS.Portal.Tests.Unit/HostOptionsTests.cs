using HIS.Portal.Host.Bootstrap;

namespace HIS.Portal.Tests.Unit;

public class HostOptionsTests
{
    private static readonly string Store = Path.Combine(Path.GetTempPath(), "his-portal-s0-tests", "store");
    private static readonly string Diagnostics = Path.Combine(Path.GetTempPath(), "his-portal-s0-tests", "diagnostics");

    [Fact]
    public void Parse_NoPluginsSafeModeAndStoreRoot_AreRecorded()
    {
        var ok = HostOptions.TryParse(
            ["--no-plugins", "--safe-mode", "--store-root", Store, "--diagnostics-dir", Diagnostics],
            Store,
            Diagnostics,
            out var options,
            out var errors,
            out var help);

        Assert.True(ok);
        Assert.Empty(errors);
        Assert.False(help);
        Assert.True(options.NoPlugins);
        Assert.True(options.SafeMode);
        Assert.Equal(Path.GetFullPath(Store), options.StoreRoot);
        Assert.Equal(Path.GetFullPath(Diagnostics), options.DiagnosticsDirectory);
        Assert.Null(options.SelfTestPath);
    }

    [Fact]
    public void Parse_SelfTestWithoutValue_UsesFinalDiagnosticsDirectoryDefault()
    {
        var customDiagnostics = Path.Combine(Path.GetTempPath(), "his-portal-s0-tests", "diagnostics-custom");
        var ok = HostOptions.TryParse(
            ["--self-test", "--diagnostics-dir", customDiagnostics],
            Store,
            Diagnostics,
            out var options,
            out _,
            out _);

        Assert.True(ok);
        Assert.Equal(
            Path.Combine(Path.GetFullPath(customDiagnostics), "self-test.json"),
            options.SelfTestPath);
    }

    [Fact]
    public void Parse_ExplicitSelfTestPath_IsPreserved()
    {
        var output = Path.Combine(Path.GetTempPath(), "his-portal-s0-tests", "evidence.json");

        var ok = HostOptions.TryParse(
            ["--self-test", output],
            Store,
            Diagnostics,
            out var options,
            out _,
            out _);

        Assert.True(ok);
        Assert.Equal(Path.GetFullPath(output), options.SelfTestPath);
    }

    [Fact]
    public void Parse_UnknownOption_IsRejected()
    {
        var ok = HostOptions.TryParse(
            ["--pretend-plugins-loaded"],
            Store,
            Diagnostics,
            out _,
            out var errors,
            out _);

        Assert.False(ok);
        Assert.Contains(errors, error => error.Contains("Unknown option", StringComparison.Ordinal));
    }

    [Fact]
    public void Parse_DiagnosticsInsideStore_IsRejected()
    {
        var inside = Path.Combine(Store, "logs");

        var ok = HostOptions.TryParse(
            ["--store-root", Store, "--diagnostics-dir", inside],
            Store,
            Diagnostics,
            out _,
            out var errors,
            out _);

        Assert.False(ok);
        Assert.Contains(errors, error => error.Contains("must not be inside", StringComparison.Ordinal));
    }

    [Fact]
    public void Parse_SelfTestInsideStore_IsRejected()
    {
        var inside = Path.Combine(Store, "self-test.json");

        var ok = HostOptions.TryParse(
            ["--store-root", Store, "--self-test", inside],
            Store,
            Diagnostics,
            out _,
            out var errors,
            out _);

        Assert.False(ok);
        Assert.Contains(errors, error => error.Contains("must not be inside", StringComparison.Ordinal));
    }

    [Fact]
    public void Parse_Help_DoesNotRequireOtherOptions()
    {
        var ok = HostOptions.TryParse(["--help"], Store, Diagnostics, out _, out _, out var help);

        Assert.True(ok);
        Assert.True(help);
    }

    [Fact]
    public void Parse_EmptyStoreRoot_ReturnsErrorInsteadOfThrowing()
    {
        var ok = HostOptions.TryParse(
            ["--store-root", "", "--diagnostics-dir", Diagnostics],
            Store,
            Diagnostics,
            out _,
            out var errors,
            out _);

        Assert.False(ok);
        Assert.Contains(errors, error => error.Contains("--store-root", StringComparison.Ordinal));
    }

    [Fact]
    public void Parse_EmptyDiagnosticsDirectory_ReturnsErrorInsteadOfThrowing()
    {
        var ok = HostOptions.TryParse(
            ["--store-root", Store, "--diagnostics-dir", ""],
            Store,
            Diagnostics,
            out _,
            out var errors,
            out _);

        Assert.False(ok);
        Assert.Contains(errors, error => error.Contains("--diagnostics-dir", StringComparison.Ordinal));
    }

    [Fact]
    public void Parse_EmptySelfTestPath_ReturnsErrorInsteadOfThrowing()
    {
        var ok = HostOptions.TryParse(
            ["--store-root", Store, "--self-test", ""],
            Store,
            Diagnostics,
            out _,
            out var errors,
            out _);

        Assert.False(ok);
        Assert.Contains(errors, error => error.Contains("--self-test", StringComparison.Ordinal));
    }

    [Fact]
    public void Parse_DevicePath_IsRejected()
    {
        var ok = HostOptions.TryParse(
            ["--store-root", @"\\?\D:\s0-device-path", "--diagnostics-dir", Diagnostics],
            Store,
            Diagnostics,
            out _,
            out var errors,
            out _);

        Assert.False(ok);
        Assert.Contains(errors, error => error.Contains("Device path", StringComparison.Ordinal));
    }
}
