using System.Runtime.InteropServices;

namespace Digger.Interop.Native;

/// <summary>Minimal Kernel32 bindings used for Windows stdio redirection, process termination and exit codes.</summary>
public static unsafe partial class Kernel32
{
    private const string Library = "kernel32.dll";

    public const int STD_INPUT_HANDLE = -10;
    public const int STD_OUTPUT_HANDLE = -11;
    public const int STD_ERROR_HANDLE = -12;

    public static readonly nint INVALID_HANDLE_VALUE = -1;

    public const uint DUPLICATE_SAME_ACCESS = 0x00000002;
    public const uint HANDLE_FLAG_INHERIT = 0x00000001;

    private const uint GENERIC_READ = 0x80000000;
    private const uint FILE_SHARE_READ = 0x00000001;
    private const uint FILE_SHARE_WRITE = 0x00000002;
    private const uint OPEN_EXISTING = 3;

    private const uint SYNCHRONIZE = 0x00100000;
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    private const uint PROCESS_TERMINATE = 0x0001;
    private const uint INFINITE = 0xFFFFFFFF;
    private const uint WAIT_OBJECT_0 = 0;
    private const uint STILL_ACTIVE = 259;

    [StructLayout(LayoutKind.Sequential)]
    private struct SECURITY_ATTRIBUTES
    {
        public int nLength;
        public nint lpSecurityDescriptor;
        public int bInheritHandle;
    }

    [LibraryImport(Library, SetLastError = true)]
    public static partial nint GetStdHandle(int nStdHandle);

    [LibraryImport(Library, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool SetStdHandle(int nStdHandle, nint hHandle);

    [LibraryImport(Library)]
    public static partial nint GetCurrentProcess();

    [LibraryImport(Library, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool DuplicateHandle(
        nint hSourceProcessHandle,
        nint hSourceHandle,
        nint hTargetProcessHandle,
        out nint lpTargetHandle,
        uint dwDesiredAccess,
        [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle,
        uint dwOptions);

    [LibraryImport(Library, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool SetHandleInformation(nint hObject, uint dwMask, uint dwFlags);

    [LibraryImport(Library, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreatePipe(
        out nint hReadPipe,
        out nint hWritePipe,
        SECURITY_ATTRIBUTES* lpPipeAttributes,
        uint nSize);

    [LibraryImport(Library, SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        SECURITY_ATTRIBUTES* lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        nint hTemplateFile);

    [LibraryImport(Library, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool CloseHandle(nint hObject);

    [LibraryImport(Library, SetLastError = true)]
    private static partial nint OpenProcess(
        uint dwDesiredAccess,
        [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle,
        uint dwProcessId);

    [LibraryImport(Library, SetLastError = true)]
    private static partial uint WaitForSingleObject(nint hHandle, uint dwMilliseconds);

    [LibraryImport(Library, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetExitCodeProcess(nint hProcess, out uint lpExitCode);

    [LibraryImport(Library, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool TerminateProcess(nint hProcess, uint uExitCode);

    public static bool IsValidHandle(nint handle) => handle != 0 && handle != INVALID_HANDLE_VALUE;

    /// <summary>Creates an anonymous pipe whose write end is inheritable and whose read end is not.</summary>
    public static bool TryCreateInheritablePipe(out nint readPipe, out nint writePipe)
    {
        var attributes = new SECURITY_ATTRIBUTES
        {
            nLength = sizeof(SECURITY_ATTRIBUTES),
            bInheritHandle = 1,
        };
        if (!CreatePipe(out readPipe, out writePipe, &attributes, 0))
        {
            return false;
        }

        if (!SetHandleInformation(readPipe, HANDLE_FLAG_INHERIT, 0))
        {
            _ = CloseHandle(readPipe);
            _ = CloseHandle(writePipe);
            readPipe = 0;
            writePipe = 0;
            return false;
        }

        return true;
    }

    /// <summary>Opens <c>NUL</c> for reading (the Windows equivalent of <c>/dev/null</c>).</summary>
    public static nint OpenNullInput(bool inheritable)
    {
        var attributes = new SECURITY_ATTRIBUTES
        {
            nLength = sizeof(SECURITY_ATTRIBUTES),
            bInheritHandle = inheritable ? 1 : 0,
        };
        return CreateFileW(
            "NUL",
            GENERIC_READ,
            FILE_SHARE_READ | FILE_SHARE_WRITE,
            &attributes,
            OPEN_EXISTING,
            0,
            0);
    }

    /// <summary>Opens a process handle suitable for waiting on exit and reading its exit code.</summary>
    public static nint OpenProcessForExit(int pid) =>
        pid <= 0 ? 0 : OpenProcess(SYNCHRONIZE | PROCESS_QUERY_LIMITED_INFORMATION, bInheritHandle: false, (uint)pid);

    /// <summary>Blocks until the process behind <paramref name="processHandle"/> exits, reads its exit code, and closes the handle.</summary>
    public static bool TryWaitForExitCode(nint processHandle, out int exitCode)
    {
        exitCode = 0;
        if (!IsValidHandle(processHandle))
        {
            return false;
        }

        try
        {
            if (WaitForSingleObject(processHandle, INFINITE) != WAIT_OBJECT_0
                || !GetExitCodeProcess(processHandle, out var code))
            {
                return false;
            }

            exitCode = unchecked((int)code);
            return true;
        }
        finally
        {
            _ = CloseHandle(processHandle);
        }
    }

    /// <summary>Forcefully terminates a process by PID.</summary>
    public static bool TryKillProcess(int pid)
    {
        if (pid <= 0)
        {
            return false;
        }

        var handle = OpenProcess(PROCESS_TERMINATE, bInheritHandle: false, (uint)pid);
        if (!IsValidHandle(handle))
        {
            return false;
        }

        try
        {
            return TerminateProcess(handle, 1);
        }
        finally
        {
            _ = CloseHandle(handle);
        }
    }

    /// <summary>Returns true while <paramref name="pid"/> is still running.</summary>
    public static bool IsProcessRunning(int pid)
    {
        if (pid <= 0)
        {
            return false;
        }

        var handle = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, bInheritHandle: false, (uint)pid);
        if (!IsValidHandle(handle))
        {
            return false;
        }

        try
        {
            return GetExitCodeProcess(handle, out var code) && code == STILL_ACTIVE;
        }
        finally
        {
            _ = CloseHandle(handle);
        }
    }
}
