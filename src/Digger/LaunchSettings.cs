using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using Digger.Cli;

namespace Digger;

/// <summary>Values extracted from a profile in <c>Properties/launchSettings.json</c>.</summary>
internal sealed record LaunchProfileSettings
{
    public IReadOnlyList<string> Arguments { get; init; } = [];

    public IReadOnlyDictionary<string, string?> Environment { get; init; } = new Dictionary<string, string?>(StringComparer.Ordinal);

    public string? WorkingDirectory { get; init; }
}

/// <summary>Reads ASP.NET Core / .NET <c>Properties/launchSettings.json</c> profiles.</summary>
internal static class LaunchSettings
{
    private static readonly JsonDocumentOptions Options = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    /// <summary>
    /// Loads a named profile (or the first <c>"commandName": "Project"</c> profile when
    /// <paramref name="profileName"/> is <c>"*"</c>) from <c>Properties/launchSettings.json</c>.
    /// </summary>
    public static LaunchProfileSettings? Load(string projectDirectory, string? profileName)
    {
        if (string.IsNullOrWhiteSpace(profileName))
        {
            return null;
        }

        var file = Path.Combine(projectDirectory, "Properties", "launchSettings.json");
        if (!File.Exists(file))
        {
            throw new FileNotFoundException($"Launch profile '{profileName}' requested, but '{file}' does not exist.", file);
        }

        using var document = JsonDocument.Parse(File.ReadAllText(file), Options);
        if (!document.RootElement.TryGetProperty("profiles", out var profiles) || profiles.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidOperationException($"'{file}' has no 'profiles' object.");
        }

        JsonElement selected = default;
        var found = false;
        if (profileName == "*")
        {
            foreach (var entry in profiles.EnumerateObject())
            {
                if (entry.Value.ValueKind == JsonValueKind.Object
                    && entry.Value.TryGetProperty("commandName", out var commandName)
                    && string.Equals(commandName.GetString(), "Project", StringComparison.OrdinalIgnoreCase))
                {
                    selected = entry.Value;
                    found = true;
                    break;
                }
            }
        }
        else
        {
            foreach (var entry in profiles.EnumerateObject())
            {
                if (string.Equals(entry.Name, profileName, StringComparison.OrdinalIgnoreCase) && entry.Value.ValueKind == JsonValueKind.Object)
                {
                    selected = entry.Value;
                    found = true;
                    break;
                }
            }
        }

        if (!found)
        {
            throw new InvalidOperationException($"Launch profile '{profileName}' was not found in '{file}'.");
        }

        return ParseProfile(selected);
    }

    /// <summary>Lists all Project-type profile names in <c>Properties/launchSettings.json</c>.</summary>
    public static List<string> ListProfiles(string projectDirectory)
    {
        var file = Path.Combine(projectDirectory, "Properties", "launchSettings.json");
        if (!File.Exists(file))
        {
            return [];
        }

        var result = new List<string>();
        using var document = JsonDocument.Parse(File.ReadAllText(file), Options);
        if (document.RootElement.TryGetProperty("profiles", out var profiles) && profiles.ValueKind == JsonValueKind.Object)
        {
            foreach (var entry in profiles.EnumerateObject())
            {
                if (entry.Value.ValueKind == JsonValueKind.Object
                    && (!entry.Value.TryGetProperty("commandName", out var commandName)
                        || string.Equals(commandName.GetString(), "Project", StringComparison.OrdinalIgnoreCase)))
                {
                    result.Add(entry.Name);
                }
            }
        }

        return result;
    }

    internal static LaunchProfileSettings ParseProfile(JsonElement profile)
    {
        var env = new Dictionary<string, string?>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        if (profile.TryGetProperty("applicationUrl", out var url) && url.GetString() is { Length: > 0 } applicationUrl)
        {
            env["ASPNETCORE_URLS"] = applicationUrl;
        }

        if (profile.TryGetProperty("environmentVariables", out var envVars) && envVars.ValueKind == JsonValueKind.Object)
        {
            foreach (var entry in envVars.EnumerateObject())
            {
                env[entry.Name] = entry.Value.ValueKind == JsonValueKind.Null ? null : entry.Value.GetString();
            }
        }

        var args = profile.TryGetProperty("commandLineArgs", out var cmdArgs) && cmdArgs.GetString() is { Length: > 0 } rawArgs
            ? TerminalCommand.SplitFlags(rawArgs)
            : [];

        var workingDirectory = profile.TryGetProperty("workingDirectory", out var cwd) && cwd.GetString() is { Length: > 0 } dir
            ? dir
            : null;

        return new LaunchProfileSettings
        {
            Arguments = args,
            Environment = env,
            WorkingDirectory = workingDirectory,
        };
    }
}
