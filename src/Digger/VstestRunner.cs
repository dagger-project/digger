using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;
using Digger.Engine.Runtime;

namespace Digger;

/// <summary>
/// Launches a VSTest project via <c>dotnet test</c> with <c>VSTEST_HOST_DEBUG=1</c>, waits for
/// testhost to print its PID, and hands that PID back so the session can attach to it.
/// </summary>
internal sealed class VstestRunner : IDisposable
{
    private readonly Process _process;

    private VstestRunner(Process process) => _process = process;

    public int HostProcessId { get; private set; }

    public static VstestRunner Start(
        string project,
        string? configuration,
        string? framework,
        string? testFilter,
        IReadOnlyList<string> extraArgs,
        IReadOnlyDictionary<string, string?>? environment,
        string? dotnetPath,
        Action<string, string> output,
        Action<int> onExited)
    {
        var info = new ProcessStartInfo
        {
            FileName = DotnetLocator.Find(dotnetPath) ?? "dotnet",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            WorkingDirectory = Directory.Exists(project) ? Path.GetFullPath(project) : Path.GetDirectoryName(Path.GetFullPath(project)) ?? Environment.CurrentDirectory,
        };

        info.ArgumentList.Add("test");
        info.ArgumentList.Add("--no-build");
        info.ArgumentList.Add(project);
        if (!string.IsNullOrWhiteSpace(configuration))
        {
            info.ArgumentList.Add("-c");
            info.ArgumentList.Add(configuration);
        }

        if (!string.IsNullOrWhiteSpace(framework))
        {
            info.ArgumentList.Add("-f");
            info.ArgumentList.Add(framework);
        }

        if (!string.IsNullOrWhiteSpace(testFilter))
        {
            info.ArgumentList.Add("--filter");
            info.ArgumentList.Add(testFilter);
        }

        foreach (var arg in extraArgs)
        {
            info.ArgumentList.Add(arg);
        }

        if (environment is not null)
        {
            foreach (var (key, value) in environment)
            {
                if (value is null)
                {
                    _ = info.Environment.Remove(key);
                }
                else
                {
                    info.Environment[key] = value;
                }
            }
        }

        info.Environment["VSTEST_HOST_DEBUG"] = "1";

        var process = Process.Start(info) ?? throw new InvalidOperationException("Failed to start 'dotnet test'.");
        process.StandardInput.Close();

        var pidSource = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var runner = new VstestRunner(process);
        runner.StartWatching(output, pidSource, onExited);

        try
        {
            if (!pidSource.Task.Wait(TimeSpan.FromSeconds(30)))
            {
                runner.Kill();
                throw new InvalidOperationException("Timed out waiting for VSTest testhost to report its process id.");
            }

            runner.HostProcessId = pidSource.Task.GetAwaiter().GetResult();
            return runner;
        }
        catch
        {
            runner.Dispose();
            throw;
        }
    }

    private void StartWatching(Action<string, string> output, TaskCompletionSource<int> pidSource, Action<int> onExited)
    {
        var stdout = PumpLinesAsync(_process.StandardOutput, "stdout", output, pidSource);
        var stderr = PumpLinesAsync(_process.StandardError, "stderr", output, pidSource);
        _ = Task.Run(async () =>
        {
            try
            {
                await _process.WaitForExitAsync();
                await Task.WhenAll(stdout, stderr);
                _ = pidSource.TrySetException(new InvalidOperationException($"dotnet test exited ({_process.ExitCode}) before starting testhost."));
                onExited(_process.ExitCode);
            }
            catch (ObjectDisposedException)
            {
                // Runner was disposed while shutting down.
            }
        });
    }

    public void Kill()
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
    }

    private static async Task PumpLinesAsync(StreamReader reader, string category, Action<string, string> output, TaskCompletionSource<int> pidSource)
    {
        while (await reader.ReadLineAsync() is { } line)
        {
            output(category, line + "\n");
            if (!pidSource.Task.IsCompleted && TryParseHostPid(line, out var pid))
            {
                _ = pidSource.TrySetResult(pid);
            }
        }
    }

    internal static bool TryParseHostPid(string line, out int pid)
    {
        const string Marker = "Process Id:";
        var index = line.IndexOf(Marker, StringComparison.OrdinalIgnoreCase);
        if (index >= 0)
        {
            var span = line.AsSpan(index + Marker.Length).TrimStart();
            var end = 0;
            while (end < span.Length && char.IsAsciiDigit(span[end]))
            {
                end++;
            }

            if (end > 0 && int.TryParse(span[..end], NumberStyles.None, CultureInfo.InvariantCulture, out pid) && pid > 0)
            {
                return true;
            }
        }

        pid = 0;
        return false;
    }

    public void Dispose() => _process.Dispose();
}
