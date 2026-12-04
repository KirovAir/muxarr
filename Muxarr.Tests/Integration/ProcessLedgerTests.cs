using System.Diagnostics;
using Muxarr.Core.FFmpeg;
using Muxarr.Core.Utilities;

namespace Muxarr.Tests.Integration;

[TestClass]
[TestCategory("Integration")]
public class ProcessLedgerTests
{
    // -re paces it in real time, so it is still there five minutes from now unless something stops it.
    private const string Idle = "-nostdin -v error -re -f lavfi -i anullsrc -t 300 -f null -";

    // An ffmpeg this run did not start: one left by an earlier run, or someone else's.
    private static Process StartElsewhere()
    {
        return Process.Start(new ProcessStartInfo("ffmpeg", Idle) { UseShellExecute = false })!;
    }

    private static string LedgerFile(Process process, TimeSpan startOffset)
    {
        var file = Path.Combine(Path.GetTempPath(), $"muxarr-test-{Guid.NewGuid():N}.pids");
        var started = process.StartTime.ToUniversalTime() + startOffset;
        File.WriteAllText(file, $"{process.Id}|{started.Ticks}|{process.ProcessName}\n");
        return file;
    }

    [TestMethod]
    public async Task Cancel_StopsTheProcessItWasGivenTo()
    {
        using var cancel = new CancellationTokenSource();
        var ours = ProcessExecutor.ExecuteProcessAsync("ffmpeg", Idle, TimeSpan.FromMinutes(5), cancel: cancel.Token);
        await Task.Delay(500);

        await cancel.CancelAsync();

        Assert.AreSame(ours, await Task.WhenAny(ours, Task.Delay(5000)), "one cancel has to be enough");
        Assert.IsFalse((await ours).Success);
    }

    [TestMethod]
    public void Recover_StopsWhatAnEarlierRunLeftBehind()
    {
        using var orphan = StartElsewhere();
        try
        {
            var file = LedgerFile(orphan, TimeSpan.Zero);

            ProcessLedger.Recover(file, FFmpeg.FfmpegExecutable);

            Assert.IsTrue(orphan.WaitForExit(5000), "a process from the ledger of an earlier run must be stopped");
            Assert.IsFalse(File.Exists(file) && File.ReadAllText(file).Contains($"{orphan.Id}|"), "and is off the list");
        }
        finally
        {
            if (!orphan.HasExited)
            {
                orphan.Kill();
            }
        }
    }

    [TestMethod]
    public void Recover_LeavesAProcessThatOnlySharesTheId()
    {
        using var reused = StartElsewhere();
        try
        {
            ProcessLedger.Recover(LedgerFile(reused, TimeSpan.FromMinutes(-10)), FFmpeg.FfmpegExecutable);

            Assert.IsFalse(reused.WaitForExit(1000), "same id and name but another start time is someone else's process");
        }
        finally
        {
            reused.Kill();
        }
    }
}
