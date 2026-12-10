using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using Digger.Engine.Runtime;

namespace Digger.Cli;

/// <summary>What <c>digger debug</c> builds: a project (file or directory) and how.</summary>
internal sealed record BuildSettings(string? Project)
{
    public string Configuration { get; init; } = "Debug";

    public string? Framework { get; init; }

    public IReadOnlyList<string> ExtraArguments { get; init; } = [];
}

/// <summary>What a build produced.</summary>
/// <param name="TargetPath">The built assembly.</param>
/// <param name="IsExecutable">Whether it runs on its own (OutputType Exe), unlike a VSTest test library.</param>
/// <param name="IsTestProject">Whether the project is a test project.</param>
/// <param name="ProjectDirectory">Directory containing the project file (for <c>Properties/launchSettings.json</c>).</param>
internal sealed record BuiltProject(string TargetPath, bool IsExecutable, bool IsTestProject, string ProjectDirectory);

/// <summary>Builds a project with <c>dotnet build</c> and finds the assembly it produced.</summary>
internal static class ProjectBuilder
{
    /// <summary>Builds and returns what was built, or null (with the reason printed) on failure.</summary>
    public static BuiltProject? Build(BuildSettings settings, Action<string, string>? output = null, string? dotnetPath = null)
    {
        var dotnet = DotnetLocator.Find(dotnetPath) ?? "dotnet";
        var common = CommonArguments(settings);

        var (code, buildOut) = Run(dotnet, ["build", "-nologo", .. common], captureOutput: output is not null, output);
        if (code != 0)
        {
            ReportError(output, $"digger: build failed (dotnet build exited with {code})\n");
            if (output is null && buildOut.Length > 0)
            {
                Console.Error.Write(buildOut);
            }

            return null;
        }

        return FindTargetPath(dotnet, common, output);
    }

    /// <summary>The built assembly of an already-built project.</summary>
    public static BuiltProject? FindTargetPath(BuildSettings settings, Action<string, string>? output = null, string? dotnetPath = null)
    {
        var dotnet = DotnetLocator.Find(dotnetPath) ?? "dotnet";
        return FindTargetPath(dotnet, CommonArguments(settings), output);
    }

    private static List<string> CommonArguments(BuildSettings settings)
    {
        List<string> common = [];
        if (settings.Project is { } project)
        {
            common.Add(project);
        }

        common.Add("-p:Configuration=" + settings.Configuration);
        if (settings.Framework is { } framework)
        {
            common.Add("-p:TargetFramework=" + framework);
        }

        common.AddRange(settings.ExtraArguments);
        return common;
    }

    private static BuiltProject? FindTargetPath(string dotnet, List<string> common, Action<string, string>? output)
    {
        var (exitCode, msbuildOutput) = Run(
            dotnet,
            ["msbuild", "-nologo", "-getProperty:TargetPath", "-getProperty:TargetFrameworks", "-getProperty:OutputType", "-getProperty:IsTestProject", "-getProperty:MSBuildProjectDirectory", .. common],
            captureOutput: true,
            streamTo: null);
        if (exitCode != 0)
        {
            ReportError(output, msbuildOutput);
            ReportError(output, "digger: could not determine the program built by the project\n");
            return null;
        }

        var properties = ParseProperties(msbuildOutput);
        var targetPath = properties.GetValueOrDefault("TargetPath");
        var targetFrameworks = properties.GetValueOrDefault("TargetFrameworks");
        if (string.IsNullOrEmpty(targetPath))
        {
            ReportError(
                output,
                string.IsNullOrEmpty(targetFrameworks)
                    ? "digger: the project does not produce a program (no TargetPath)\n"
                    : $"digger: the project targets several frameworks ({targetFrameworks}); choose one with --framework\n");
            return null;
        }

        if (!File.Exists(targetPath))
        {
            ReportError(output, $"digger: '{targetPath}' does not exist; was the project built?\n");
            return null;
        }

        var projectDir = properties.GetValueOrDefault("MSBuildProjectDirectory");
        if (string.IsNullOrEmpty(projectDir))
        {
            projectDir = Path.GetDirectoryName(targetPath) ?? Environment.CurrentDirectory;
        }

        return new BuiltProject(
            targetPath,
            IsExecutable: properties.GetValueOrDefault("OutputType") is { } outputType && !outputType.Equals("Library", StringComparison.OrdinalIgnoreCase),
            IsTestProject: string.Equals(properties.GetValueOrDefault("IsTestProject"), "true", StringComparison.OrdinalIgnoreCase),
            ProjectDirectory: projectDir);
    }

    private static void ReportError(Action<string, string>? output, string message)
    {
        if (output is not null)
        {
            output("stderr", message);
        }
        else
        {
            Console.Error.Write(message);
        }
    }

    /// <summary>Reads the JSON that <c>-getProperty</c> prints for several properties.</summary>
    internal static Dictionary<string, string?> ParseProperties(string output)
    {
        var result = new Dictionary<string, string?>(StringComparer.Ordinal);
        var start = output.IndexOf('{', StringComparison.Ordinal);
        if (start < 0)
        {
            return result;
        }

        using var document = System.Text.Json.JsonDocument.Parse(output[start..]);
        if (document.RootElement.TryGetProperty("Properties", out var properties))
        {
            foreach (var property in properties.EnumerateObject())
            {
                result[property.Name] = property.Value.GetString();
            }
        }

        return result;
    }

    private static (int ExitCode, string Output) Run(string fileName, IEnumerable<string> arguments, bool captureOutput, Action<string, string>? streamTo)
    {
        var info = new ProcessStartInfo(fileName)
        {
            UseShellExecute = false,
            RedirectStandardOutput = captureOutput,
            RedirectStandardError = streamTo is not null,
        };
        foreach (var argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }

        using var process = Process.Start(info) ?? throw new InvalidOperationException($"Failed to start '{fileName}'.");
        if (streamTo is not null)
        {
            var errReader = process.StandardError;
            var errThread = new System.Threading.Thread(() =>
            {
                while (errReader.ReadLine() is { } line)
                {
                    streamTo("stderr", line + "\n");
                }
            })
            {
                IsBackground = true,
                Name = "Digger build stderr",
            };
            errThread.Start();
            while (process.StandardOutput.ReadLine() is { } line)
            {
                streamTo("console", line + "\n");
            }

            errThread.Join();
            process.WaitForExit();
            return (process.ExitCode, string.Empty);
        }

        var output = captureOutput ? process.StandardOutput.ReadToEnd() : "";
        process.WaitForExit();
        return (process.ExitCode, output);
    }
}
