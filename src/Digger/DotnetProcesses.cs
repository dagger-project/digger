using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;
using Digger.Interop.Native;

namespace Digger;

/// <summary>Discovers running .NET (CoreCLR) processes for <c>digger ps</c> and Neovim attach pickers.</summary>
internal static class DotnetProcesses
{
    internal sealed record Entry(int Pid, string Name, string Runtime);

    public static int Run(string[] args)
    {
        var json = Array.Exists(args, static a => a is "--json" or "-j");
        var processes = Discover();
        if (json)
        {
            using var stream = Console.OpenStandardOutput();
            using var writer = new Utf8JsonWriter(stream);
            writer.WriteStartArray();
            foreach (var entry in processes)
            {
                writer.WriteStartObject();
                writer.WriteNumber("pid"u8, entry.Pid);
                writer.WriteString("name"u8, entry.Name);
                writer.WriteString("runtime"u8, entry.Runtime);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.Flush();
            Console.WriteLine();
            return 0;
        }

        if (processes.Count == 0)
        {
            Console.WriteLine("No running .NET processes found.");
            return 0;
        }

        foreach (var entry in processes)
        {
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{entry.Pid,8}  {entry.Name,-28}  {entry.Runtime}"));
        }

        return 0;
    }

    public static unsafe List<Entry> Discover()
    {
        var self = Environment.ProcessId;
        var result = new List<Entry>();
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                int pid;
                string name;
                try
                {
                    pid = process.Id;
                    if (pid <= 4 || pid == self)
                    {
                        continue;
                    }

                    name = process.ProcessName;
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    continue;
                }

                if (DbgShim.EnumerateCLRs((uint)pid, out var handles, out var paths, out var count) < 0)
                {
                    continue;
                }

                try
                {
                    if (count == 0)
                    {
                        continue;
                    }

                    var runtimePath = paths[0] is null ? string.Empty : new string(paths[0]);
                    var runtime = Path.GetFileName(Path.GetDirectoryName(runtimePath)) ?? runtimePath;
                    result.Add(new Entry(pid, name, runtime));
                }
                finally
                {
                    _ = DbgShim.CloseCLREnumeration(handles, paths, count);
                }
            }
        }

        result.Sort(static (a, b) => a.Pid.CompareTo(b.Pid));
        return result;
    }
}
