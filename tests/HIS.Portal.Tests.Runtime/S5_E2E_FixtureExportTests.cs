using Xunit;

namespace HIS.Portal.Tests.Runtime;

/// <summary>
/// E2E fixture export. It is a no-op unless HIS_PORTAL_S5_E2E_OUT names a lab directory; the Windows
/// E2E script sets it and then drives the real Host executable against these signed neutral packages.
/// </summary>
public sealed class S5_E2E_FixtureExportTests
{
    [Fact]
    public async Task Export_signed_neutral_v1_v2_and_trust_reference()
    {
        var output = Environment.GetEnvironmentVariable("HIS_PORTAL_S5_E2E_OUT");
        if (string.IsNullOrWhiteSpace(output))
            return;

        var lab = await S3Lab.GetAsync();
        Directory.CreateDirectory(output);
        await File.WriteAllBytesAsync(Path.Combine(output, "sample.neutral.1.0.0.nupkg"), lab.V1Package);
        await File.WriteAllBytesAsync(Path.Combine(output, "sample.neutral.2.0.0.nupkg"), lab.V2Package);
        await File.WriteAllTextAsync(Path.Combine(output, "trust-directory.txt"), lab.Pki.Directory);
    }
}
