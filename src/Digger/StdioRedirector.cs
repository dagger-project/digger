using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Digger.Engine.Infrastructure;
using Digger.Interop.Native;
using Microsoft.Win32.SafeHandles;

namespace Digger;

/// <summary>
/// Separates the protocol channel from the debuggee's stdio.
///
/// dbgshim starts the debuggee with our stdio handles (fds 0/1/2 on Unix, standard handles on
/// Windows), and stdin/stdout carry the protocol. So before anything else we move the protocol
/// to private non-inheritable handles, point stdin at /dev/null (or NUL) and stdout/stderr at
/// pipes, and turn whatever arrives on those pipes (the debuggee's output, or anything else
/// written to our stdout/stderr) into DAP output events.
/// </summary>
internal sealed class StdioRedirector : IDisposable
{
    private readonly nint _stdoutRead;
    private readonly nint _stderrRead;
    private readonly nint[] _windowsOwnedHandles;

    private StdioRedirector(Stream input, Stream output, nint stdoutRead, nint stderrRead, nint[]? windowsOwnedHandles = null)
    {
        ProtocolInput = input;
        ProtocolOutput = output;
        _stdoutRead = stdoutRead;
        _stderrRead = stderrRead;
        _windowsOwnedHandles = windowsOwnedHandles ?? [];
    }

    public Stream ProtocolInput { get; }

    public Stream ProtocolOutput { get; }

    public static unsafe StdioRedirector Create(bool protocolOnStdio)
    {
        if (OperatingSystem.IsWindows())
        {
            return CreateWindows(protocolOnStdio);
        }

        var protocolIn = !protocolOnStdio ? -1 : CloseOnExec(Check(Libc.dup(0), "dup(0)"));
        var protocolOut = !protocolOnStdio ? -1 : CloseOnExec(Check(Libc.dup(1), "dup(1)"));

        var devNull = Check(Libc.open("/dev/null", Libc.O_RDONLY), "open(/dev/null)");
        _ = Check(Libc.dup2(devNull, 0), "dup2(stdin)");
        _ = Libc.close(devNull);

        var stdoutRead = RedirectToPipe(1);
        var stderrRead = RedirectToPipe(2);

        Stream input = protocolIn < 0 ? Stream.Null : OpenHandle(protocolIn, FileAccess.Read);
        Stream output = protocolOut < 0 ? Stream.Null : OpenHandle(protocolOut, FileAccess.Write);
        return new StdioRedirector(input, output, stdoutRead, stderrRead);

        static int RedirectToPipe(int target)
        {
            var fds = stackalloc int[2];
            _ = Check(Libc.pipe(fds), "pipe");
            _ = Check(Libc.dup2(fds[1], target), "dup2(pipe)");
            _ = Libc.close(fds[1]);
            return CloseOnExec(fds[0]);
        }
    }

    private static StdioRedirector CreateWindows(bool protocolOnStdio)
    {
        var currentProcess = Kernel32.GetCurrentProcess();
        nint originalIn = 0;
        nint originalOut = 0;
        nint protocolIn = 0;
        nint protocolOut = 0;

        if (protocolOnStdio)
        {
            originalIn = Kernel32.GetStdHandle(Kernel32.STD_INPUT_HANDLE);
            originalOut = Kernel32.GetStdHandle(Kernel32.STD_OUTPUT_HANDLE);
            if (Kernel32.IsValidHandle(originalIn))
            {
                CheckWin32(
                    Kernel32.DuplicateHandle(currentProcess, originalIn, currentProcess, out protocolIn, 0, bInheritHandle: false, Kernel32.DUPLICATE_SAME_ACCESS),
                    "DuplicateHandle(stdin)");
            }

            if (Kernel32.IsValidHandle(originalOut))
            {
                CheckWin32(
                    Kernel32.DuplicateHandle(currentProcess, originalOut, currentProcess, out protocolOut, 0, bInheritHandle: false, Kernel32.DUPLICATE_SAME_ACCESS),
                    "DuplicateHandle(stdout)");
            }
        }

        var nul = Kernel32.OpenNullInput(inheritable: true);
        if (!Kernel32.IsValidHandle(nul))
        {
            throw new IOException($"CreateFileW(NUL) failed (error {Marshal.GetLastPInvokeError()}).");
        }

        CheckWin32(Kernel32.SetStdHandle(Kernel32.STD_INPUT_HANDLE, nul), "SetStdHandle(stdin)");
        var (stdoutRead, stdoutWrite) = CreateInheritablePipe(Kernel32.STD_OUTPUT_HANDLE, "stdout");
        var (stderrRead, stderrWrite) = CreateInheritablePipe(Kernel32.STD_ERROR_HANDLE, "stderr");

        // Drop the original inheritable protocol handles so the debuggee cannot inherit them.
        if (Kernel32.IsValidHandle(originalIn))
        {
            _ = Kernel32.CloseHandle(originalIn);
        }

        if (Kernel32.IsValidHandle(originalOut))
        {
            _ = Kernel32.CloseHandle(originalOut);
        }

        Stream input = !protocolOnStdio || !Kernel32.IsValidHandle(protocolIn)
            ? Stream.Null
            : OpenHandle(protocolIn, FileAccess.Read);
        Stream output = !protocolOnStdio || !Kernel32.IsValidHandle(protocolOut)
            ? Stream.Null
            : OpenHandle(protocolOut, FileAccess.Write);

        return new StdioRedirector(
            input,
            output,
            stdoutRead,
            stderrRead,
            [nul, stdoutWrite, stderrWrite]);

        static (nint Read, nint Write) CreateInheritablePipe(int stdHandle, string name)
        {
            CheckWin32(Kernel32.TryCreateInheritablePipe(out var read, out var write), $"CreatePipe({name})");
            CheckWin32(Kernel32.SetStdHandle(stdHandle, write), $"SetStdHandle({name})");
            return (read, write);
        }
    }

    /// <summary>Starts background readers that forward debuggee output.</summary>
    public void StartPumping(Action<string, string> onOutput)
    {
        if (IsReadable(_stdoutRead))
        {
            Pump(_stdoutRead, "stdout", onOutput);
        }

        if (IsReadable(_stderrRead))
        {
            Pump(_stderrRead, "stderr", onOutput);
        }
    }

    private static bool IsReadable(nint handle) =>
        OperatingSystem.IsWindows() ? Kernel32.IsValidHandle(handle) : handle >= 0;

    private static void Pump(nint handle, string category, Action<string, string> onOutput)
    {
        var thread = new Thread(() =>
        {
            using var stream = OpenHandle(handle, FileAccess.Read);
            var decoder = Encoding.UTF8.GetDecoder();
            var bytes = new byte[8192];
            var chars = new char[Encoding.UTF8.GetMaxCharCount(bytes.Length)];
            try
            {
                int read;
                while ((read = stream.Read(bytes, 0, bytes.Length)) > 0)
                {
                    var count = decoder.GetChars(bytes, 0, read, chars, 0);
                    if (count > 0)
                    {
                        onOutput(category, new string(chars, 0, count));
                    }
                }
            }
            catch (IOException ex)
            {
                Log.Warn($"{category} pump stopped: {ex.Message}");
            }
        })
        {
            IsBackground = true,
            Name = "Digger " + category,
        };
        thread.Start();
    }

    // The FileStream takes ownership of the handle.
#pragma warning disable CA2000
    private static FileStream OpenHandle(nint handle, FileAccess access) =>
        new(new SafeFileHandle(handle, ownsHandle: true), access, bufferSize: 0);
#pragma warning restore CA2000

    private static int CloseOnExec(int fd)
    {
        _ = Libc.fcntl(fd, Libc.F_SETFD, Libc.FD_CLOEXEC);
        return fd;
    }

    private static int Check(int result, string what) =>
        result >= 0 ? result : throw new IOException($"{what} failed (errno {Marshal.GetLastPInvokeError()}).");

    private static void CheckWin32(bool ok, string what)
    {
        if (!ok)
        {
            throw new IOException($"{what} failed (error {Marshal.GetLastPInvokeError()}).");
        }
    }

    public void Dispose()
    {
        ProtocolInput.Dispose();
        ProtocolOutput.Dispose();
        foreach (var handle in _windowsOwnedHandles)
        {
            if (Kernel32.IsValidHandle(handle))
            {
                _ = Kernel32.CloseHandle(handle);
            }
        }
    }
}
