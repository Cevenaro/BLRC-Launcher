using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace BlrClientUpdate.P2P;

public sealed class MemoryReadException : IOException
{
    public MemoryReadException(string message) : base(message)
    {
    }
}

public readonly record struct ProcessWindowInfo(
    IntPtr Handle,
    string ClassName,
    string Title,
    bool IsVisible,
    uint Style,
    uint ExStyle)
{
    private const uint WS_EX_TOOLWINDOW = 0x00000080;
    private const uint WS_EX_APPWINDOW = 0x00040000;

    public bool IsTaskbarEligible => (ExStyle & WS_EX_TOOLWINDOW) == 0 || (ExStyle & WS_EX_APPWINDOW) != 0;
}

/// <summary>
/// Win32 process handle wrapper for a 32-bit headless <c>BLR.exe</c>: suspended launch inside a
/// <c>JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE</c> Job Object, checked memory read/write, and allocation.
/// </summary>
public sealed class Win32Process : IDisposable
{
    private const uint CREATE_SUSPENDED = 0x00000004;
    private const uint CREATE_NO_WINDOW = 0x08000000;
    private const uint STARTF_USESHOWWINDOW = 0x00000001;
    private const ushort SW_HIDE = 0;
    private const int GWL_STYLE = -16;
    private const int GWL_EXSTYLE = -20;
    private const uint WS_EX_TOOLWINDOW = 0x00000080;
    private const uint WS_EX_APPWINDOW = 0x00040000;
    private const uint WS_EX_NOACTIVATE = 0x08000000;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_FRAMECHANGED = 0x0020;
    private const uint SWP_HIDEWINDOW = 0x0080;
    private const int OffScreenCoord = -32000;
    public const uint PAGE_READWRITE = 0x04;
    public const uint PAGE_EXECUTE_READ = 0x20;
    private const uint MEM_COMMIT_RESERVE = 0x3000;
    private const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x00002000;
    private const int JobObjectExtendedLimitInformation = 9;
    private const uint STILL_ACTIVE = 259;

    private static readonly object JobLock = new();
    private static IntPtr s_killOnCloseJob;

    private IntPtr _handle;
    private IntPtr _thread;
    private readonly ThreadLocal<int> _strictDepth = new(() => 0);
    private bool _disposed;

    private Win32Process(IntPtr handle, int pid, IntPtr thread)
    {
        _handle = handle;
        Pid = pid;
        _thread = thread;
    }

    public int Pid { get; }

    public static IntPtr EnsureKillOnCloseJob()
    {
        lock (JobLock)
        {
            if (s_killOnCloseJob != IntPtr.Zero)
            {
                return s_killOnCloseJob;
            }

            IntPtr job = NativeMethods.CreateJobObjectW(IntPtr.Zero, null);
            if (job == IntPtr.Zero)
            {
                int err = Marshal.GetLastWin32Error();
                throw new Win32Exception(err, $"CreateJobObjectW failed ({err}).");
            }

            var info = new NativeMethods.JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
            info.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
            int size = Marshal.SizeOf<NativeMethods.JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
            if (!NativeMethods.SetInformationJobObject(job, JobObjectExtendedLimitInformation, ref info, (uint)size))
            {
                int err = Marshal.GetLastWin32Error();
                NativeMethods.CloseHandle(job);
                throw new Win32Exception(err, $"SetInformationJobObject failed ({err}).");
            }

            s_killOnCloseJob = job;
            return job;
        }
    }

    public static Win32Process LaunchSuspended(string exePath, string args, string workingDirectory, bool hidden = true)
    {
        var si = new NativeMethods.STARTUPINFOW
        {
            cb = (uint)Marshal.SizeOf<NativeMethods.STARTUPINFOW>()
        };
        if (hidden)
        {
            si.dwFlags = STARTF_USESHOWWINDOW;
            si.wShowWindow = SW_HIDE;
        }

        string cmdLine = string.IsNullOrEmpty(args) ? $"\"{exePath}\"" : $"\"{exePath}\" {args}";
        char[] cmdBuf = new char[cmdLine.Length + 1];
        cmdLine.CopyTo(cmdBuf);
        cmdBuf[cmdLine.Length] = '\0';

        IntPtr job = EnsureKillOnCloseJob();
        if (!NativeMethods.CreateProcessW(
                null,
                cmdBuf,
                IntPtr.Zero,
                IntPtr.Zero,
                bInheritHandles: false,
                CREATE_SUSPENDED | CREATE_NO_WINDOW,
                IntPtr.Zero,
                workingDirectory,
                ref si,
                out NativeMethods.PROCESS_INFORMATION pi))
        {
            int err = Marshal.GetLastWin32Error();
            throw new Win32Exception(err, $"CreateProcessW failed ({err}).");
        }

        if (!NativeMethods.AssignProcessToJobObject(job, pi.hProcess))
        {
            int err = Marshal.GetLastWin32Error();
            NativeMethods.TerminateProcess(pi.hProcess, 1);
            NativeMethods.CloseHandle(pi.hThread);
            NativeMethods.CloseHandle(pi.hProcess);
            throw new Win32Exception(err, $"AssignProcessToJobObject failed ({err}); refusing to run unsupervised BLR.exe.");
        }

        return new Win32Process(pi.hProcess, (int)pi.dwProcessId, pi.hThread);
    }

    public void Resume()
    {
        if (_thread == IntPtr.Zero)
        {
            return;
        }

        IntPtr thread = _thread;
        _thread = IntPtr.Zero;
        uint prev = NativeMethods.ResumeThread(thread);
        int err = Marshal.GetLastWin32Error();
        NativeMethods.CloseHandle(thread);
        if (prev == unchecked((uint)-1))
        {
            throw new Win32Exception(err, $"ResumeThread failed ({err}).");
        }
    }

    public bool IsAlive()
    {
        if (_handle == IntPtr.Zero)
        {
            return false;
        }

        return NativeMethods.GetExitCodeProcess(_handle, out uint code) && code == STILL_ACTIVE;
    }

    public int? GetExitCode()
    {
        if (_handle == IntPtr.Zero)
        {
            return null;
        }

        if (!NativeMethods.GetExitCodeProcess(_handle, out uint code) || code == STILL_ACTIVE)
        {
            return null;
        }

        return unchecked((int)code);
    }

    /// <summary>
    /// Enumerates every top-level window owned by <see cref="Pid"/>.
    /// </summary>
    public IReadOnlyList<ProcessWindowInfo> EnumerateTopLevelWindows()
        => EnumerateTopLevelWindows(Pid);

    /// <summary>
    /// Enumerates every top-level window owned by <paramref name="pid"/>.
    /// </summary>
    public static IReadOnlyList<ProcessWindowInfo> EnumerateTopLevelWindows(int pid)
    {
        if (pid <= 0)
        {
            return [];
        }

        var windows = new List<ProcessWindowInfo>();
        NativeMethods.EnumWindows((hwnd, _) =>
        {
            NativeMethods.GetWindowThreadProcessId(hwnd, out uint ownerPid);
            if ((int)ownerPid != pid)
            {
                return true;
            }

            char[] classBuf = new char[256];
            int classLen = NativeMethods.GetClassNameW(hwnd, classBuf, classBuf.Length);
            string className = classLen > 0 ? new string(classBuf, 0, classLen) : string.Empty;

            char[] titleBuf = new char[256];
            int titleLen = NativeMethods.GetWindowTextW(hwnd, titleBuf, titleBuf.Length);
            string title = titleLen > 0 ? new string(titleBuf, 0, titleLen) : string.Empty;

            bool visible = NativeMethods.IsWindowVisible(hwnd);
            uint style = unchecked((uint)NativeMethods.GetWindowLongW(hwnd, GWL_STYLE));
            uint exStyle = unchecked((uint)NativeMethods.GetWindowLongW(hwnd, GWL_EXSTYLE));

            windows.Add(new ProcessWindowInfo(hwnd, className, title, visible, style, exStyle));
            return true;
        }, IntPtr.Zero);

        return windows;
    }

    /// <summary>
    /// Hides every top-level window owned by <see cref="Pid"/>, removes <c>WS_EX_APPWINDOW</c>,
    /// adds <c>WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE</c> so no Windows taskbar button appears, and
    /// moves the window off-screen (<c>-32000, -32000</c>). Returns how many windows were modified.
    /// </summary>
    public int HideAllWindows()
        => HideAllWindows(Pid);

    /// <summary>
    /// Hides every top-level window owned by <paramref name="pid"/> and strips taskbar eligibility.
    /// </summary>
    public static int HideAllWindows(int pid)
    {
        if (pid <= 0)
        {
            return 0;
        }

        int modified = 0;
        NativeMethods.EnumWindows((hwnd, _) =>
        {
            NativeMethods.GetWindowThreadProcessId(hwnd, out uint ownerPid);
            if ((int)ownerPid != pid)
            {
                return true;
            }

            bool wasVisible = NativeMethods.IsWindowVisible(hwnd);
            uint exStyle = unchecked((uint)NativeMethods.GetWindowLongW(hwnd, GWL_EXSTYLE));
            uint targetExStyle = (exStyle & ~WS_EX_APPWINDOW) | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
            bool styleChanged = targetExStyle != exStyle;
            bool offScreen = NativeMethods.GetWindowRect(hwnd, out NativeMethods.RECT rect) &&
                             rect.Left <= -30000 &&
                             rect.Top <= -30000;

            if (!wasVisible && !styleChanged && offScreen)
            {
                return true;
            }

            if (wasVisible)
            {
                NativeMethods.ShowWindow(hwnd, SW_HIDE);
            }

            if (styleChanged)
            {
                NativeMethods.SetWindowLongW(hwnd, GWL_EXSTYLE, unchecked((int)targetExStyle));
            }

            NativeMethods.SetWindowPos(
                hwnd,
                IntPtr.Zero,
                OffScreenCoord,
                OffScreenCoord,
                0,
                0,
                SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_HIDEWINDOW | SWP_FRAMECHANGED);

            modified++;
            return true;
        }, IntPtr.Zero);

        return modified;
    }

    public void Terminate(TimeSpan? wait = null)
    {
        if (_handle == IntPtr.Zero)
        {
            return;
        }

        bool ok = NativeMethods.TerminateProcess(_handle, 0);
        int err = Marshal.GetLastWin32Error();

        if (_thread != IntPtr.Zero)
        {
            NativeMethods.CloseHandle(_thread);
            _thread = IntPtr.Zero;
        }

        if (!ok && IsAlive())
        {
            throw new Win32Exception(err, $"TerminateProcess failed ({err}).");
        }

        uint waitMs = (uint)Math.Max(0, (wait ?? TimeSpan.FromSeconds(5)).TotalMilliseconds);
        if (NativeMethods.WaitForSingleObject(_handle, waitMs) != 0 && IsAlive())
        {
            throw new Win32Exception($"Process {Pid} did not exit within {waitMs}ms after TerminateProcess.");
        }
    }

    public IDisposable StrictReads()
    {
        _strictDepth.Value++;
        return new StrictScope(this);
    }

    private bool IsStrict => _strictDepth.Value > 0;

    public byte[] Read(uint address, int size)
    {
        if (size <= 0)
        {
            return [];
        }

        byte[] buffer = new byte[size];
        bool ok = NativeMethods.ReadProcessMemory(_handle, (nint)address, buffer, (nuint)size, out nuint got);
        if (IsStrict && (!ok || (int)got != size))
        {
            int err = Marshal.GetLastWin32Error();
            throw new MemoryReadException(
                $"Read of {size} bytes at 0x{address:X8} failed ({got} read, Win32 error {err}).");
        }

        if ((int)got == size)
        {
            return buffer;
        }

        byte[] trimmed = new byte[(int)got];
        if (got > 0)
        {
            Buffer.BlockCopy(buffer, 0, trimmed, 0, (int)got);
        }

        return trimmed;
    }

    public void Write(uint address, ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty)
        {
            return;
        }

        byte[] copy = data.ToArray();
        nuint size = (nuint)copy.Length;
        if (!NativeMethods.VirtualProtectEx(_handle, (nint)address, size, PAGE_READWRITE, out uint oldProtect))
        {
            int err = Marshal.GetLastWin32Error();
            throw new Win32Exception(err, $"VirtualProtectEx at 0x{address:X8} failed ({err}).");
        }

        bool ok = NativeMethods.WriteProcessMemory(_handle, (nint)address, copy, size, out nuint got);
        int writeErr = Marshal.GetLastWin32Error();
        bool restored = NativeMethods.VirtualProtectEx(_handle, (nint)address, size, oldProtect, out _);
        int restoreErr = Marshal.GetLastWin32Error();

        if (!ok || got != size)
        {
            throw new Win32Exception(writeErr, $"WriteProcessMemory at 0x{address:X8}: {got}/{size} written ({writeErr}).");
        }

        if ((oldProtect & 0xF0u) != 0 && !NativeMethods.FlushInstructionCache(_handle, (nint)address, size))
        {
            int flushErr = Marshal.GetLastWin32Error();
            throw new Win32Exception(flushErr, $"FlushInstructionCache at 0x{address:X8} failed ({flushErr}).");
        }

        if (!restored)
        {
            throw new Win32Exception(restoreErr, $"Restoring page protection at 0x{address:X8} failed ({restoreErr}).");
        }
    }

    /// <summary>
    /// Allocates read/write remote memory (never <c>PAGE_EXECUTE_READWRITE</c>); executable code pages
    /// are transitioned to <c>PAGE_EXECUTE_READ</c> via <see cref="Protect"/> or <see cref="WriteExecutablePage"/>.
    /// </summary>
    public uint Alloc(int size)
    {
        nint ptr = NativeMethods.VirtualAllocEx(_handle, IntPtr.Zero, (nuint)size, MEM_COMMIT_RESERVE, PAGE_READWRITE);
        if (ptr == IntPtr.Zero)
        {
            int err = Marshal.GetLastWin32Error();
            throw new Win32Exception(err, $"VirtualAllocEx({size}) failed ({err}).");
        }

        return checked((uint)(ulong)ptr);
    }

    public uint Protect(uint address, int size, uint newProtect)
    {
        if (!NativeMethods.VirtualProtectEx(_handle, (nint)address, (nuint)size, newProtect, out uint oldProtect))
        {
            int err = Marshal.GetLastWin32Error();
            throw new Win32Exception(err, $"VirtualProtectEx(0x{address:X8}, 0x{size:X}, 0x{newProtect:X}) failed ({err}).");
        }

        return oldProtect;
    }

    public void FlushIcache(uint address, int size)
    {
        if (!NativeMethods.FlushInstructionCache(_handle, (nint)address, (nuint)size))
        {
            int err = Marshal.GetLastWin32Error();
            throw new Win32Exception(err, $"FlushInstructionCache(0x{address:X8}, 0x{size:X}) failed ({err}).");
        }
    }

    /// <summary>
    /// Strict W^X update of a dedicated executable code page: flips to <see cref="PAGE_READWRITE"/>,
    /// writes <paramref name="code"/>, flushes the instruction cache, and seals as <see cref="PAGE_EXECUTE_READ"/>.
    /// </summary>
    public void WriteExecutablePage(uint pageAddress, int pageSize, ReadOnlySpan<byte> code)
    {
        if (code.Length > pageSize)
        {
            throw new ArgumentOutOfRangeException(nameof(code), $"Code size {code.Length} exceeds page size {pageSize}.");
        }

        Protect(pageAddress, pageSize, PAGE_READWRITE);
        byte[] copy = code.ToArray();
        nuint size = (nuint)copy.Length;
        bool ok = NativeMethods.WriteProcessMemory(_handle, (nint)pageAddress, copy, size, out nuint got);
        int writeErr = Marshal.GetLastWin32Error();

        FlushIcache(pageAddress, pageSize);
        Protect(pageAddress, pageSize, PAGE_EXECUTE_READ);

        if (!ok || got != size)
        {
            throw new Win32Exception(writeErr, $"WriteProcessMemory at 0x{pageAddress:X8}: {got}/{size} written ({writeErr}).");
        }
    }

    public byte ReadByte(uint address)
    {
        byte[] raw = Read(address, 1);
        return raw.Length == 1 ? raw[0] : (byte)0;
    }

    public uint ReadU32(uint address)
    {
        byte[] raw = Read(address, 4);
        return raw.Length == 4 ? BinaryPrimitives.ReadUInt32LittleEndian(raw) : 0u;
    }

    public int ReadI32(uint address)
    {
        byte[] raw = Read(address, 4);
        return raw.Length == 4 ? BinaryPrimitives.ReadInt32LittleEndian(raw) : 0;
    }

    public float ReadF32(uint address)
    {
        byte[] raw = Read(address, 4);
        return raw.Length == 4 ? BinaryPrimitives.ReadSingleLittleEndian(raw) : 0f;
    }

    public string ReadFString(uint address, int limit = 256)
    {
        byte[] head = Read(address, 8);
        if (head.Length < 8)
        {
            return string.Empty;
        }

        uint ptr = BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(0, 4));
        int num = BinaryPrimitives.ReadInt32LittleEndian(head.AsSpan(4, 4));
        if (ptr == 0 || num <= 0 || num > limit)
        {
            return string.Empty;
        }

        byte[] raw = Read(ptr, num * 2);
        return Encoding.Unicode.GetString(raw).TrimEnd('\0');
    }

    public uint[] ReadTArray(uint address, int limit = 4096)
    {
        byte[] head = Read(address, 8);
        if (head.Length < 8)
        {
            return [];
        }

        uint data = BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(0, 4));
        int num = BinaryPrimitives.ReadInt32LittleEndian(head.AsSpan(4, 4));
        if (IsStrict && (num < 0 || num > limit))
        {
            throw new MemoryReadException($"TArray at 0x{address:X8} has {num} elements (limit {limit}).");
        }

        if (data == 0 || num <= 0 || num > limit)
        {
            return [];
        }

        byte[] raw = Read(data, num * 4);
        int count = raw.Length / 4;
        uint[] result = new uint[count];
        for (int i = 0; i < count; i++)
        {
            result[i] = BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(i * 4, 4));
        }

        return result;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_thread != IntPtr.Zero)
        {
            NativeMethods.CloseHandle(_thread);
            _thread = IntPtr.Zero;
        }

        if (_handle != IntPtr.Zero)
        {
            NativeMethods.CloseHandle(_handle);
            _handle = IntPtr.Zero;
        }

        _strictDepth.Dispose();
    }

    private sealed class StrictScope : IDisposable
    {
        private readonly Win32Process _proc;
        private bool _disposed;

        public StrictScope(Win32Process proc) => _proc = proc;

        public void Dispose()
        {
            if (!_disposed)
            {
                _disposed = true;
                _proc._strictDepth.Value--;
            }
        }
    }

    private static class NativeMethods
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct STARTUPINFOW
        {
            public uint cb;
            public IntPtr lpReserved;
            public IntPtr lpDesktop;
            public IntPtr lpTitle;
            public uint dwX;
            public uint dwY;
            public uint dwXSize;
            public uint dwYSize;
            public uint dwXCountChars;
            public uint dwYCountChars;
            public uint dwFillAttribute;
            public uint dwFlags;
            public ushort wShowWindow;
            public ushort cbReserved2;
            public IntPtr lpReserved2;
            public IntPtr hStdInput;
            public IntPtr hStdOutput;
            public IntPtr hStdError;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct PROCESS_INFORMATION
        {
            public IntPtr hProcess;
            public IntPtr hThread;
            public uint dwProcessId;
            public uint dwThreadId;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct IO_COUNTERS
        {
            public ulong ReadOperationCount;
            public ulong WriteOperationCount;
            public ulong OtherOperationCount;
            public ulong ReadTransferCount;
            public ulong WriteTransferCount;
            public ulong OtherTransferCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct JOBOBJECT_BASIC_LIMIT_INFORMATION
        {
            public long PerProcessUserTimeLimit;
            public long PerJobUserTimeLimit;
            public uint LimitFlags;
            public nuint MinimumWorkingSetSize;
            public nuint MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public nuint Affinity;
            public uint PriorityClass;
            public uint SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        {
            public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
            public IO_COUNTERS IoInfo;
            public nuint ProcessMemoryLimit;
            public nuint JobMemoryLimit;
            public nuint PeakProcessMemoryUsed;
            public nuint PeakJobMemoryUsed;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr CreateJobObjectW(IntPtr lpJobAttributes, string? lpName);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetInformationJobObject(
            IntPtr hJob,
            int jobObjectInfoClass,
            ref JOBOBJECT_EXTENDED_LIMIT_INFORMATION lpJobObjectInfo,
            uint cbJobObjectInfoLength);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

        [DllImport("kernel32.dll", EntryPoint = "CreateProcessW", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool CreateProcessW(
            string? lpApplicationName,
            [In, Out] char[] lpCommandLine,
            IntPtr lpProcessAttributes,
            IntPtr lpThreadAttributes,
            [MarshalAs(UnmanagedType.Bool)] bool bInheritHandles,
            uint dwCreationFlags,
            IntPtr lpEnvironment,
            string? lpCurrentDirectory,
            ref STARTUPINFOW lpStartupInfo,
            out PROCESS_INFORMATION lpProcessInformation);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern uint ResumeThread(IntPtr hThread);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetExitCodeProcess(IntPtr hProcess, out uint lpExitCode);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool TerminateProcess(IntPtr hProcess, uint uExitCode);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool CloseHandle(IntPtr hObject);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool ReadProcessMemory(
            IntPtr hProcess,
            nint lpBaseAddress,
            [Out] byte[] lpBuffer,
            nuint nSize,
            out nuint lpNumberOfBytesRead);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool WriteProcessMemory(
            IntPtr hProcess,
            nint lpBaseAddress,
            [In] byte[] lpBuffer,
            nuint nSize,
            out nuint lpNumberOfBytesWritten);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool VirtualProtectEx(
            IntPtr hProcess,
            nint lpAddress,
            nuint dwSize,
            uint flNewProtect,
            out uint lpflOldProtect);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool FlushInstructionCache(IntPtr hProcess, nint lpBaseAddress, nuint dwSize);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern nint VirtualAllocEx(
            IntPtr hProcess,
            IntPtr lpAddress,
            nuint dwSize,
            uint flAllocationType,
            uint flProtect);

        [StructLayout(LayoutKind.Sequential)]
        public struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll")]
        public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll", EntryPoint = "GetWindowLongW", SetLastError = true)]
        public static extern int GetWindowLongW(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll", EntryPoint = "SetWindowLongW", SetLastError = true)]
        public static extern int SetWindowLongW(IntPtr hWnd, int nIndex, int dwNewLong);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetWindowPos(
            IntPtr hWnd,
            IntPtr hWndInsertAfter,
            int X,
            int Y,
            int cx,
            int cy,
            uint uFlags);

        [DllImport("user32.dll", EntryPoint = "GetClassNameW", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern int GetClassNameW(IntPtr hWnd, [Out] char[] lpClassName, int nMaxCount);

        [DllImport("user32.dll", EntryPoint = "GetWindowTextW", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern int GetWindowTextW(IntPtr hWnd, [Out] char[] lpString, int nMaxCount);
    }
}
