using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using Resurgence.Launcher;

namespace Resurgence.Tests.LauncherApp;

/// <summary>The hang record (docs/launcher.md#the-hang-record, #1836).</summary>
public sealed class HangWatchTests
{
    static TimeSpan S(double seconds) => TimeSpan.FromSeconds(seconds);

    [Fact]
    public void AWindowIsHungAfterThirtySecondsWithoutResponseAndAResponseStartsTheCountAgain()
    {
        var timer = new HangTimer(HangWatch.NotResponding);
        // Windows says "hung" 5 s after the last message: seen from second 100 on, the window has not responded since 95
        for (var s = 100; s <= 124; s++) Assert.False(timer.Look(true, S(s)));
        Assert.False(timer.Look(false, S(124.5))); // it answers after 29.5 s
        for (var s = 125; s < 150; s++) Assert.False(timer.Look(true, S(s)));
        Assert.True(timer.Look(true, S(150)));
        Assert.True(timer.Look(true, S(151))); // it stays so while it does not respond
        Assert.False(timer.Look(false, S(152)));
        Assert.False(timer.Look(true, S(153)));
    }

    // looks far apart (the PC slept) are not 30 s in a row
    [Fact]
    public void AGapBetweenTheLooksStartsTheCountAgain()
    {
        var timer = new HangTimer(HangWatch.NotResponding);
        Assert.False(timer.Look(true, S(100)));
        Assert.False(timer.Look(true, S(160)));
        for (var s = 161; s < 185; s++) Assert.False(timer.Look(true, S(s)));
        Assert.True(timer.Look(true, S(185)));
    }

    [Fact]
    public void AThreadAndAHelperLineHoldWhatTellsABusyLoopFromAWait()
    {
        Assert.Equal("Hung game thread 4321: state Wait, wait reason ExecutionDelay, CPU 12.500 s (0.031 s of it since it stopped responding), runs the window",
            HangWatch.Line(new HungThread(4321, System.Diagnostics.ThreadState.Wait, ThreadWaitReason.ExecutionDelay, S(12.5), S(0.031), true)));
        Assert.Equal("Hung game thread 8: state Running, CPU 31.000 s",
            HangWatch.Line(new HungThread(8, System.Diagnostics.ThreadState.Running, null, S(31), null, false)));
        Assert.Equal("Hung game helper 99: kind gpu-process, CPU 0.250 s, 14 threads", HangWatch.Line(new HungHelper(99, "gpu-process", S(0.25), 14)));
    }

    // a 32-bit process as the game is, with a window: it takes its messages for 3 s and then sleeps without taking any, as a game stuck in a loop does
    /// <summary>The process refuses whoever opens it later: only the handle of its start still reads it.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AProcessWhoseWindowStopsRespondingGetsItsThreadsInTheLogAndOneDump(bool fromStartHandle)
    {
        var shell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.SystemX86), "WindowsPowerShell", "v1.0", "powershell.exe");
        // Start-Sleep waits for messages too (Windows calls such a thread idle, not hung): the last sleep is the system's own
        const string Script = """
            $k = Add-Type -MemberDefinition '[DllImport("kernel32.dll")] public static extern void Sleep(int ms);' -Name K -PassThru
            Add-Type -AssemblyName System.Windows.Forms; $form = New-Object System.Windows.Forms.Form; $form.Show()
            for ($i = 0; $i -lt 30; $i++) { [System.Windows.Forms.Application]::DoEvents(); Start-Sleep -Milliseconds 100 }
            $k::Sleep(120000)
            """;
        var info = new ProcessStartInfo(shell) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var argument in new[] { "-NoProfile", "-EncodedCommand", Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(Script)) }) info.ArgumentList.Add(argument);
        using var dir = new TempDir("hang-watch-");
        var log = new LogLines();
        using var process = Process.Start(info)!;
        try
        {
            var game = new GameProcess(() => true, () => null) { Id = process.Id, Handle = fromStartHandle ? process.Handle : 0 };
            var nobody = new RawSecurityDescriptor("D:"); // an empty list of who may open it
            var bytes = new byte[nobody.BinaryLength];
            nobody.GetBinaryForm(bytes, 0);
            Assert.True(SetKernelObjectSecurity(process.Handle, DaclSecurityInformation, bytes));
            if (!fromStartHandle)
            {
                using var opened = HangWatch.HandleFor(0, process.Id, null);
                Assert.SkipUnless(opened is null, "this account may open any process (an administrator with the debug privilege), so the denial cannot be had here");
            }

            var watch = HangWatch.Start(game, "powershell.exe", dir.Path, Path.Combine(AppContext.BaseDirectory, "hr_dump.exe"), S(6), log);
            await watch.WaitAsync(S(150), TestContext.Current.CancellationToken);
            Assert.False(process.HasExited); // observed, not ended
        }
        finally { process.Kill(); }

        if (!fromStartHandle)
        {
            Assert.StartsWith("The game's window is not watched for hangs: ", Assert.Single(log.Seen), StringComparison.Ordinal);
            Assert.Empty(HangWatch.Dumps(dir.Path));
            return;
        }

        Assert.Equal($"The game's window has not responded for 6 s (process {process.Id}): what it is doing follows", log.Seen[0]);
        var threads = log.Seen.Where(l => l.StartsWith("Hung game thread ", StringComparison.Ordinal)).ToList();
        Assert.All(threads, l => Assert.Matches(@"^Hung game thread \d+: state \w+(, wait reason \w+)?, CPU \d+\.\d{3} s", l));
        Assert.Contains("wait reason", Assert.Single(threads, l => l.EndsWith(", runs the window", StringComparison.Ordinal)));
        Assert.Contains(log.Seen, l => l.StartsWith("Dump of the hung game written: ", StringComparison.Ordinal));

        var (path, pid) = Assert.Single(HangWatch.Dumps(dir.Path));
        Assert.Equal(process.Id, pid);
        var dump = File.ReadAllBytes(path);
        Assert.Equal("MDMP"u8.ToArray(), dump[..4]);
        // the dump of a 32-bit process by a 32-bit writer: x86, and it lists the game's threads, each with its stack
        int Stream(uint kind) => Enumerable.Range(0, BitConverter.ToInt32(dump, 8)).Select(i => BitConverter.ToInt32(dump, 12) + i * 12)
            .Where(entry => BitConverter.ToUInt32(dump, entry) == kind).Select(entry => BitConverter.ToInt32(dump, entry + 8)).Single();
        Assert.Equal(0, BitConverter.ToUInt16(dump, Stream(7))); // SystemInfoStream: PROCESSOR_ARCHITECTURE_INTEL
        var (list, count) = (Stream(3), BitConverter.ToInt32(dump, Stream(3)));
        var stacks = Enumerable.Range(0, count).Select(i => (Id: BitConverter.ToInt32(dump, list + 4 + i * 48), Bytes: BitConverter.ToInt32(dump, list + 4 + i * 48 + 32))).ToList();
        var window = int.Parse(threads.Single(l => l.EndsWith(", runs the window", StringComparison.Ordinal)).Split(' ')[3].TrimEnd(':'), System.Globalization.CultureInfo.InvariantCulture);
        Assert.True(stacks.Single(s => s.Id == window).Bytes > 0);
    }

    [Fact]
    public async Task AProcessThatExitsBeforeItHangsLongEnoughLeavesNoRecord()
    {
        var info = new ProcessStartInfo("cmd.exe", "/c exit") { UseShellExecute = false, CreateNoWindow = true };
        using var dir = new TempDir("hang-watch-");
        var log = new LogLines();
        using var process = Process.Start(info)!;
        using var handle = HangWatch.HandleFor(process.Handle, process.Id, log)!;
        await HangWatch.RunAsync(process, handle, "cmd.exe", dir.Path, "no-writer.exe", S(1), log).WaitAsync(S(30), TestContext.Current.CancellationToken);
        Assert.Empty(log.Seen);
        Assert.Empty(HangWatch.Dumps(dir.Path));
    }

    const int DaclSecurityInformation = 4;

    [DllImport("advapi32.dll", SetLastError = true)] static extern bool SetKernelObjectSecurity(nint handle, int information, byte[] descriptor);

    [Fact]
    public void ANewGameDeletesTheEarlierGamesRecordAndNothingElse()
    {
        using var dir = new TempDir("hang-watch-");
        foreach (var name in new[] { "hang-11.dmp", "hang-12.part", "launcher.log", "hang.txt" }) Files.Touch(Path.Combine(dir.Path, name));
        HangWatch.Clear(dir.Path, null);
        Assert.Equal(["hang.txt", "launcher.log"], Directory.GetFiles(dir.Path).Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData(6L << 30, true, "Dump of the hung game written: 3 bytes in 7 ms")] // 2.5 times 2 GB and 1 GB more
    [InlineData((6L << 30) - 1, false, "No dump of the hung game: too little free memory (6143 MB free to commit, 6144 MB needed)")]
    [InlineData(null, false, "No dump of the hung game: Windows does not say how much memory is free")]
    public async Task ADumpIsTakenOnlyWithEnoughMemoryLeftForIt(long? freeCommit, bool taken, string said)
    {
        using var dir = new TempDir("hang");
        var log = new LogLines();
        var writer = Path.Combine(dir.Path, "writer.cmd");
        File.WriteAllText(writer, "@echo x>\"%~2\"\r\n@echo 7\r\n");
        await HangWatch.DumpIfRoomAsync(freeCommit, 2L << 30, 1, dir.Path, writer, log);
        Assert.Equal([said], log.Seen);
        Assert.Equal(taken, HangWatch.Dumps(dir.Path).Any());
    }

    [Fact]
    public async Task AWriterThatIsNotDoneInItsTimeIsEnded()
    {
        using var dir = new TempDir("hang");
        var log = new LogLines();
        var writer = Path.Combine(dir.Path, "writer.cmd");
        File.WriteAllText(writer, "@ping -n 60 127.0.0.1 >nul\r\n@echo x>\"%~2\"\r\n");
        await HangWatch.DumpAsync(1, dir.Path, writer, log, within: S(1)).WaitAsync(S(30), TestContext.Current.CancellationToken);
        Assert.Equal(["No dump of the hung game: its writer was not done after 1 s and was ended"], log.Seen);
        Assert.Empty(HangWatch.Dumps(dir.Path));
    }

    [Fact]
    public async Task WhatTheGameNotedAboutARefusedReadIsInTheLogAfterTheDump()
    {
        using var dir = new TempDir("hang");
        var log = new LogLines();
        var writer = Path.Combine(dir.Path, "writer.cmd");
        File.WriteAllText(writer, "@echo x>\"%~2\"\r\n@echo 7\r\n@if %1==2 echo ReadFileEx Failed: Error=0x57 (87), File=pc3.arc, Offset=1, Size=2\r\n");
        await HangWatch.DumpAsync(1, dir.Path, writer, log);
        await HangWatch.DumpAsync(2, dir.Path, writer, log);
        Assert.Equal(
            ["Dump of the hung game written: 3 bytes in 7 ms", "Dump of the hung game written: 3 bytes in 7 ms", "Windows refused the hung game a file: ReadFileEx Failed: Error=0x57 (87), File=pc3.arc, Offset=1, Size=2"],
            log.Seen);
    }
}
