using HIS.Portal.State;

namespace HIS.Portal.Tests.State;

public class P2_R1_DefaultTestEntryTests
{
    [Fact]
    public void P2_R1_DefaultTestEntry_ResolvesDriverForCurrentConfiguration()
    {
        var configuration = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(
            Path.DirectorySeparatorChar,
            Path.AltDirectorySeparatorChar)).Name;
        Assert.True(
            string.Equals(configuration, "debug", StringComparison.OrdinalIgnoreCase)
            || string.Equals(configuration, "release", StringComparison.OrdinalIgnoreCase),
            $"Unexpected test output configuration '{configuration}'.");

        var driver = TestDriverClient.Path;
        Assert.Contains(
            $"{Path.DirectorySeparatorChar}{configuration}{Path.DirectorySeparatorChar}",
            driver,
            StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(driver));
    }

    [Fact]
    public void P2_R1_DefaultTestEntry_HasSixCrashLabelsAndJournalPreflightLabel()
    {
        Assert.Equal(6, new[]
        {
            CommitSteps.AfterLockAcquired,
            CommitSteps.AfterNextWritten,
            CommitSteps.AfterFenceWritten,
            CommitSteps.BeforeReplace,
            CommitSteps.AfterReplace,
            CommitSteps.AfterJournalAppended,
        }.Distinct(StringComparer.Ordinal).Count());
        Assert.Equal("before-journal-append", CommitSteps.BeforeJournalAppend);
    }
}
