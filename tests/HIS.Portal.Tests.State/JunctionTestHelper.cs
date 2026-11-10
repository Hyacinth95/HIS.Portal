using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace HIS.Portal.Tests.State;

internal static class JunctionTestHelper
{
    public static string CreateTarget(string label)
    {
        var path = Path.Combine(
            S2TestEnvironment.BaseDirectory,
            $"junction-target-{label}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        File.WriteAllText(Path.Combine(path, "sentinel.txt"), $"sentinel-{label}", Encoding.UTF8);
        return path;
    }

    public static string CreateLink(string label, string target)
    {
        var link = Path.Combine(
            S2TestEnvironment.BaseDirectory,
            $"junction-link-{label}-{Guid.NewGuid():N}");
        CreateJunction(link, target);
        return link;
    }

    public static void CreateJunction(string linkPath, string targetPath)
    {
        Directory.CreateDirectory(targetPath);
        var startInfo = new ProcessStartInfo("cmd.exe")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        startInfo.ArgumentList.Add("/c");
        startInfo.ArgumentList.Add("mklink");
        startInfo.ArgumentList.Add("/J");
        startInfo.ArgumentList.Add(linkPath);
        startInfo.ArgumentList.Add(targetPath);
        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Could not start cmd.exe for mklink.");
        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit(15_000);
        if (process.ExitCode != 0 || !Directory.Exists(linkPath))
        {
            throw new InvalidOperationException(
                $"mklink /J failed for '{linkPath}' -> '{targetPath}': {stdout}{stderr}");
        }
    }

    public static void DeleteJunction(string linkPath)
    {
        if (!Directory.Exists(linkPath))
        {
            return;
        }

        try
        {
            Directory.Delete(linkPath);
        }
        catch (IOException)
        {
            var startInfo = new ProcessStartInfo("cmd.exe")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            startInfo.ArgumentList.Add("/c");
            startInfo.ArgumentList.Add("rmdir");
            startInfo.ArgumentList.Add(linkPath);
            using var process = Process.Start(startInfo);
            process?.WaitForExit(10_000);
        }
    }

    public static string? FindOtherFixedNtfsDrive(string currentRoot)
    {
        var current = Path.GetPathRoot(Path.GetFullPath(currentRoot));
        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                if (!drive.IsReady
                    || drive.DriveType != DriveType.Fixed
                    || !string.Equals(drive.DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(drive.Name, current, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var probe = Path.Combine(
                    drive.RootDirectory.FullName,
                    "HIS.Portal-S2-R1",
                    $"probe-{Guid.NewGuid():N}");
                Directory.CreateDirectory(probe);
                Directory.Delete(probe);
                return drive.RootDirectory.FullName;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
            }
        }

        return null;
    }

    public static string CaptureDirectory(string directory) =>
        Directory.Exists(directory)
            ? string.Join(
                "\n",
                Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
                    .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                    .Select(path =>
                        Path.GetRelativePath(directory, path).Replace('\\', '/')
                        + "|"
                        + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)))))
            : "<missing>";
}
