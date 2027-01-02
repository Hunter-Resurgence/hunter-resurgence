using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Extensions.Logging;

namespace Resurgence.Launcher;

/// <summary>The game started suspended, as the launcher reads and writes it to load hr_core (<see cref="HrCore"/>): the seam a test replaces with a byte array.</summary>
public interface ISuspendedGame
{
    /// <summary>Where the exe is loaded; 0 when not known.</summary>
    uint Image { get; }
    /// <summary>The bytes, or null when they cannot all be read.</summary>
    byte[]? Read(uint address, int count);
    /// <summary>Writes over any protection, code included (put back afterwards, the instruction cache flushed); false when it fails.</summary>
    bool Write(uint address, byte[] bytes);
    /// <summary>A new page of at least <paramref name="size"/> bytes: execute-read (code the launcher writes with <see cref="Write"/>, which puts the protection back) or, when not <paramref name="executable"/>, read-write data that cannot run; 0 when none.</summary>
    uint Allocate(int size, bool executable = true);
    /// <summary>Lets the game run; false when it fails.</summary>
    bool Resume();
    /// <summary>The game's exit code once it has ended; null while it runs.</summary>
    int? ExitCode { get; }
    /// <summary>Ends the game without letting it run (a game that is not resumed is never left suspended: hr_core refused the start or did not answer, a failed resume or an exception).</summary>
    void Kill();
}

/// <summary>A game process created suspended (<c>CreateProcess</c>), with the same exe, arguments, folder and environment as <see cref="Process.Start(ProcessStartInfo)"/> would use.</summary>
sealed class SuspendedProcess : ISuspendedGame
{
    readonly nint process, thread;
    readonly uint pid;

    SuspendedProcess(ProcessInformation p)
    {
        (process, thread, pid) = (p.Process, p.Thread, p.ProcessId);
        // the 32-bit PEB's ImageBaseAddress: set by Windows when it maps the exe, before the first instruction runs
        if (NtQueryInformationProcess(process, Wow64Information, out var peb, nint.Size, 0) == 0 && peb != 0 && ReadAt(peb + 8, 4) is { } b) Image = BitConverter.ToUInt32(b);
    }

    public uint Image { get; }

    /// <summary>Null when Windows does not start it: its error is logged and kept in <see cref="GameProcess.StartError"/>.</summary>
    public static SuspendedProcess? Create(ProcessStartInfo info, ILogger? log = null)
    {
        var env = new StringBuilder();
        foreach (var (k, v) in info.Environment.OrderBy(e => e.Key, StringComparer.OrdinalIgnoreCase)) env.Append(k).Append('=').Append(v).Append('\0');
        var si = new StartupInfo { Size = Marshal.SizeOf<StartupInfo>() };
        if (CreateProcessW(info.FileName, new StringBuilder($"\"{info.FileName}\" {info.Arguments}"), 0, 0, false, Suspended | UnicodeEnvironment, env.Append('\0').ToString(),
            string.IsNullOrEmpty(info.WorkingDirectory) ? null : info.WorkingDirectory, ref si, out var p)) return new(p);
        GameProcess.NoteStartError(Marshal.GetLastWin32Error(), "CreateProcess", log);
        return null;
    }

    public byte[]? Read(uint address, int count) => ReadAt((nint)address, count);

    byte[]? ReadAt(nint address, int count)
    {
        var b = new byte[count];
        return ReadProcessMemory(process, address, b, count, out var n) && n == count ? b : null;
    }

    public bool Write(uint address, byte[] bytes)
    {
        if (!VirtualProtectEx(process, (nint)address, bytes.Length, ReadWrite, out var old)) return false;
        var ok = WriteProcessMemory(process, (nint)address, bytes, bytes.Length, out var n) && n == bytes.Length;
        VirtualProtectEx(process, (nint)address, bytes.Length, old, out _);
        if (ok) FlushInstructionCache(process, (nint)address, bytes.Length);
        return ok;
    }

    public uint Allocate(int size, bool executable = true)
    {
        var a = VirtualAllocEx(process, 0, size, Commit | Reserve, executable ? ExecuteRead : ReadWrite);
        // the game is 32-bit: a page it cannot address is no use (the lowest free one is taken, so this does not happen in practice)
        if ((ulong)a + (ulong)size <= uint.MaxValue) return (uint)a;
        if (a != 0) VirtualFreeEx(process, a, 0, Release);
        return 0;
    }

    public bool Resume() => ResumeThread(thread) != uint.MaxValue;

    public int? ExitCode => GetExitCodeProcess(process, out var c) && c != StillActive ? unchecked((int)c) : null;

    /// <summary>The running game, which owns the process handle from now on; its memory stays readable (<see cref="GameProcess.Read"/>, read-only) until it is disposed.</summary>
    public GameProcess Started()
    {
        CloseHandle(thread);
        var (h, id) = (process, pid);
        return new(() => ExitCode is null && GameProcess.HasVisibleWindow(id), () => ExitCode, () => CloseHandle(h)) { Id = (int)id, Handle = h, Memory = () => GameMemory.Read(h), Image = Image, Read = Read, Times = () => GameProcess.TimesOf(h) };
    }

    /// <summary>Ends a game that could not be resumed.</summary>
    public void Kill()
    {
        TerminateProcess(process, 1);
        WaitForSingleObject(process, 5000); // gone before a next start looks for a running game
        CloseHandle(thread);
        CloseHandle(process);
    }

    const uint Suspended = 4, UnicodeEnvironment = 1024, Commit = 4096, Reserve = 8192, Release = 32768, ExecuteRead = 32, ReadWrite = 4, StillActive = 259;
    const int Wow64Information = 26;

    [StructLayout(LayoutKind.Sequential)]
    struct StartupInfo
    {
        public int Size;
        public nint Reserved, Desktop, Title;
        public int X, Y, XSize, YSize, XChars, YChars, Fill, Flags;
        public short Show, Reserved2Size;
        public nint Reserved2, StdIn, StdOut, StdErr;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct ProcessInformation
    {
        public nint Process, Thread;
        public uint ProcessId, ThreadId;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CreateProcessW(string app, StringBuilder commandLine, nint processAttributes, nint threadAttributes, bool inherit, uint flags, string environment, string? directory, ref StartupInfo startup, out ProcessInformation info);
    [DllImport("ntdll.dll")] static extern int NtQueryInformationProcess(nint process, int kind, out nint value, int size, nint returned);
    [DllImport("kernel32.dll")] static extern bool ReadProcessMemory(nint process, nint address, byte[] buffer, int size, out nint read);
    [DllImport("kernel32.dll")] static extern bool WriteProcessMemory(nint process, nint address, byte[] buffer, int size, out nint written);
    [DllImport("kernel32.dll")] static extern bool VirtualProtectEx(nint process, nint address, nint size, uint protect, out uint old);
    [DllImport("kernel32.dll")] static extern nint VirtualAllocEx(nint process, nint address, nint size, uint type, uint protect);
    [DllImport("kernel32.dll")] static extern bool VirtualFreeEx(nint process, nint address, nint size, uint type);
    [DllImport("kernel32.dll")] static extern bool FlushInstructionCache(nint process, nint address, nint size);
    [DllImport("kernel32.dll")] static extern uint ResumeThread(nint thread);
    [DllImport("kernel32.dll")] static extern bool TerminateProcess(nint process, uint code);
    [DllImport("kernel32.dll")] static extern uint WaitForSingleObject(nint handle, uint milliseconds);
    [DllImport("kernel32.dll")] static extern bool GetExitCodeProcess(nint process, out uint code);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(nint handle);
}
