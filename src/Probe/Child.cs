using System.Diagnostics;

namespace Probe;

/// <summary>Runs Bridge or LineDriver from this repository as a child process and keeps its output lines.</summary>
public sealed class Child : IDisposable
{
    private readonly Process _process;
    private readonly string _name;
    private readonly List<(long Ticks, string Line)> _lines = [];
    private readonly List<(Func<string, bool> Match, TaskCompletionSource<string> Done)> _waiters = [];

    private Child(string project, string arguments, bool echo)
    {
        _name = project;
        string dll = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
            "..", "..", "..", "..", project, "bin", "Release", "net10.0", $"{project}.dll"));
        _process = new Process
        {
            StartInfo = new ProcessStartInfo("dotnet", $"\"{dll}\" {arguments}")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            }
        };
        _process.OutputDataReceived += (_, e) => OnLine(e.Data, echo);
        _process.ErrorDataReceived += (_, e) => OnLine(e.Data, echo);
        _process.Start();
        _process.BeginOutputReadLine();
        _process.BeginErrorReadLine();
    }

    public static Child Start(string project, string arguments = "", bool echo = true) => new(project, arguments, echo);

    private void OnLine(string? line, bool echo)
    {
        if (line is null) return;
        lock (_lines)
        {
            _lines.Add((Stopwatch.GetTimestamp(), line));
            for (int i = _waiters.Count - 1; i >= 0; i--)
            {
                if (!_waiters[i].Match(line)) continue;
                _waiters[i].Done.TrySetResult(line);
                _waiters.RemoveAt(i);
            }
        }
        if (echo) Console.WriteLine($"    [{_name}] {line}");
    }

    public Task<string> WaitForLineAsync(Func<string, bool> match, TimeSpan timeout)
    {
        var done = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_lines) _waiters.Add((match, done));
        return done.Task.WaitAsync(timeout);
    }

    public List<(long Ticks, string Line)> LinesSince(long ticks)
    {
        lock (_lines) return [.. _lines.Where(l => l.Ticks >= ticks)];
    }

    /// <summary>Ends the process at once, the way a crash or a power cut would. No clean shutdown code runs.</summary>
    public void Kill()
    {
        if (!_process.HasExited) _process.Kill(entireProcessTree: true);
        _process.WaitForExit(10_000);
    }

    public void Dispose()
    {
        Kill();
        _process.Dispose();
    }
}
