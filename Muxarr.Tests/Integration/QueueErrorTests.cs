using Microsoft.EntityFrameworkCore;
using Muxarr.Core.Models;
using Muxarr.Data.Entities;
using Muxarr.Data.Extensions;
using Muxarr.Web.Services;

namespace Muxarr.Tests.Integration;

/// <summary>
/// An error outside the remux used to leave the conversion in the queue, where every run
/// picked it again and nothing behind it was converted.
/// </summary>
[TestClass]
public class QueueErrorTests : IntegrationTestBase
{
    [TestMethod]
    public async Task ErrorOutsideTheRemux_FailsThatConversion_AndTheQueueGoesOn()
    {
        var first = await QueueRename("first.mkv");
        var second = await QueueRename("second.mkv");
        var failedEvents = 0;
        void OnChanged(ConverterProgressEvent e)
        {
            if (e.Conversion.Id != first.Id)
            {
                return;
            }

            if (e.Conversion.State == ConversionState.Processing)
            {
                throw new IOException("the disk went away");
            }

            failedEvents += e.Conversion.State == ConversionState.Failed ? 1 : 0;
        }

        Fixture.Converter.ConverterStateChanged += OnChanged;
        try
        {
            await Fixture.Converter.RunAsync(CancellationToken.None);
            await WaitForTheQueue();
        }
        finally
        {
            Fixture.Converter.ConverterStateChanged -= OnChanged;
        }

        var failed = await Fixture.AssertStateAsync(first.Id, ConversionState.Failed);
        StringAssert.Contains(failed.LogText(), "the disk went away");
        Assert.AreEqual(1, failed.LogEntries.Count(l => l.Message.StartsWith("Tracks are optimal")), "saved lines must not double");
        Assert.AreEqual(1, failedEvents, "notifications hear about it once");
        await Fixture.AssertStateAsync(second.Id, ConversionState.Completed);
    }

    [TestMethod]
    public async Task UnreadableSubtitleFile_DoesNotGetInTheWay()
    {
        if (OperatingSystem.IsWindows() || Environment.UserName == "root")
        {
            Assert.Inconclusive("Needs Unix permissions that apply");
            return;
        }

        var conversion = await QueueRename("movie.mkv");
        var srt = Path.Combine(TempDir, "movie.en.srt");
        await File.WriteAllTextAsync(srt, "1\n00:00:01,000 --> 00:00:02,000\nHi\n");
        File.SetUnixFileMode(srt, UnixFileMode.None);

        await Fixture.Converter.RunAsync(CancellationToken.None);

        await Fixture.AssertStateAsync(conversion.Id, ConversionState.Completed);
        Assert.AreEqual("unreadable", (await Sidecar()).Problem);

        // Fixing the permissions changes neither size nor time, it must still be noticed.
        File.SetUnixFileMode(srt, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        await Fixture.ScanAndPersist(Path.Combine(TempDir, "movie.mkv"), await Fixture.SeedProfile("again"));
        Assert.IsNull((await Sidecar()).Problem);
    }

    private Task<SubtitleFile> Sidecar()
    {
        return Fixture.WithDbContext(async ctx => (await ctx.MediaFiles.SingleAsync()).SubtitleFiles.Single());
    }

    private async Task<MediaConversion> QueueRename(string name)
    {
        var file = await Fixture.ScanAndPersist(CopyFixture("test_complex.mkv", name), await Fixture.SeedProfile(name));
        var tracks = file.Snapshot.Tracks.ToSnapshots();
        tracks.Single(t => t.Index == 1).Name = "Renamed";
        return await Fixture.SeedConversion(file, file.BuildTargetFromCustom(tracks), true);
    }

    // Each run handles one conversion and starts the next on its own.
    private async Task WaitForTheQueue()
    {
        for (var i = 0; i < 100; i++)
        {
            if (!await Fixture.WithDbContext(ctx => ctx.MediaConversions.AnyAsync(c =>
                    c.State == ConversionState.New || c.State == ConversionState.Processing)))
            {
                return;
            }

            await Task.Delay(100);
        }
    }
}
