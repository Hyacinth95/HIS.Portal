using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace Plan1.C.Harness;

public sealed class ChildRun
{
    public int Pid { get; init; }
    public int ExitCode { get; init; }
    public string LogPath { get; init; } = "";
    public TimeSpan Duration { get; init; }
}

/// <summary>Wraps a real OS child process, streams its stdout/stderr into a log file and records
/// the actual PID and exit code.</summary>
public sealed class ChildProcess : IDisposable
{
    private readonly Process _process;
    private readonly StreamWriter _writer;
    private readonly object _sync = new();
    private bool _disposed;

    private ChildProcess(Process process, StreamWriter writer, string logPath)
    {
        _process = process;
        _writer = writer;
        LogPath = logPath;
    }

    public int Pid { get; private set; }
    public string LogPath { get; }

    public static ChildProcess Start(HarnessContext context, IReadOnlyList<string> args, string logPath)
    {
        var directory = Path.GetDirectoryName(logPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var writer = new StreamWriter(
            new FileStream(logPath, FileMode.Create, FileAccess.Write, FileShare.Read),
            new UTF8Encoding(false))
        {
            AutoFlush = true,
        };

        var arguments = context.SelfPrefix.Concat(args).ToList();
        writer.WriteLine("CMD " + context.SelfExe + " " + string.Join(" ", arguments));

        var psi = new ProcessStartInfo
        {
            FileName = context.SelfExe,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = context.WorkingDirectory,
        };
        foreach (var argument in arguments)
        {
            psi.ArgumentList.Add(argument);
        }

        var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        var wrapper = new ChildProcess(process, writer, logPath);
        process.OutputDataReceived += wrapper.OnOutput;
        process.ErrorDataReceived += wrapper.OnError;

        try
        {
            process.Start();
            wrapper.Pid = process.Id;
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            writer.WriteLine($"PID {process.Id}");
            return wrapper;
        }
        catch
        {
            writer.Dispose();
            process.Dispose();
            throw;
        }
    }

    public bool HasExited
    {
        get
        {
            try
            {
                return _process.HasExited;
            }
            catch
            {
                return true;
            }
        }
    }

    public int ExitCode => _process.ExitCode;

    public bool WaitForExit(int timeoutMs)
    {
        var exited = _process.WaitForExit(timeoutMs);
        if (exited)
        {
            _process.WaitForExit();
        }

        return exited;
    }

    /// <summary>TerminateProcess via System.Diagnostics.Process.Kill(entireProcessTree:true).</summary>
    public int KillAndWait(int waitMs)
    {
        try
        {
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
            }
        }
        catch (InvalidOperationException)
        {
            // Already exited.
        }
        catch (Win32Exception)
        {
            // Already exited or access denied; WaitForExit below reports the real state.
        }

        if (!_process.WaitForExit(waitMs))
        {
            throw new TimeoutException($"child process {Pid} did not exit {waitMs}ms after Process.Kill");
        }

        _process.WaitForExit();
        return _process.ExitCode;
    }

    private void OnOutput(object sender, DataReceivedEventArgs e)
    {
        if (e.Data is null)
        {
            return;
        }

        WriteLine("OUT " + e.Data);
    }

    private void OnError(object sender, DataReceivedEventArgs e)
    {
        if (e.Data is null)
        {
            return;
        }

        WriteLine("ERR " + e.Data);
    }

    private void WriteLine(string line)
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            try
            {
                _writer.WriteLine(line);
            }
            catch (ObjectDisposedException)
            {
            }
            catch (IOException)
            {
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        lock (_sync)
        {
            _disposed = true;
            try
            {
                _writer.Flush();
                _writer.Dispose();
            }
            catch (IOException)
            {
            }
        }

        _process.Dispose();
    }
}

public sealed class FaultOutcome
{
    public int Pid { get; init; }
    public int ExitCode { get; init; }
    public Plan1.C.Store.FaultMarker? Marker { get; init; }
    public string LogPath { get; init; } = "";
    public string FaultDirectory { get; init; } = "";
    public bool KilledExternally { get; init; }
    public string KillApi { get; init; } = "System.Diagnostics.Process.Kill(entireProcessTree: true)";
}
