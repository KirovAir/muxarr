using Microsoft.EntityFrameworkCore;
using Muxarr.Core.Config;
using Muxarr.Core.Language;
using Muxarr.Data;
using Muxarr.Data.Entities;
using Muxarr.Data.Extensions;
using Muxarr.Web.Services;

namespace Muxarr.Tests;

[TestClass]
public class DiagnosticsServiceTests
{
    private string _dbPath = null!;
    private DbContextOptions<AppDbContext> _options = null!;

    [TestInitialize]
    public async Task Setup()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"muxarr_test_{Guid.NewGuid():N}.db");
        _options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite($"Data Source={_dbPath}").Options;
        await using var context = new AppDbContext(_options);
        await context.Database.EnsureCreatedAsync();
    }

    [TestCleanup]
    public async Task Cleanup()
    {
        await using var context = new AppDbContext(_options);
        await context.Database.EnsureDeletedAsync();
    }

    // The file is posted in public. Every secret here has "hush" in it, in each place it can turn up.
    [TestMethod]
    public async Task Report_HasNoSecrets()
    {
        await using (var context = new AppDbContext(_options))
        {
            const string command = "curl -u me:hush1 'http://plex:32400/refresh?X-Plex-Token=hush2'";
            context.Configs.Set(new AuthConfig { Username = "me", PasswordHash = "hush3-hash" }, AuthConfig.Key);
            context.Configs.Set(new WebhookConfig { ApiKey = "hush4-webhook", MuxarrUrl = "http://me:hush5@muxarr:8183" });
            context.Configs.Set(new ProcessingConfig { PostProcessingEnabled = true, PostProcessingCommand = command });
            context.Configs.Set(new List<NotificationConfig>
            {
                new() { Name = "Gotify", Provider = "Gotify", Settings = new() { ["Token"] = "hush6-gotify", ["Topic"] = "Settings" } }
            });
            context.Integrations.Add(new Muxarr.Data.Entities.Integration { Name = "Radarr", Type = IntegrationType.Radarr, Url = "http://me:hush7@nas/radarr", ApiKey = " hush8-radarr " });
            context.Integrations.Add(new Muxarr.Data.Entities.Integration { Name = "Sonarr", Type = IntegrationType.Sonarr, Url = "http://me:p@hush14@tv:8989/?key=hush15" });
            context.Profiles.Add(new Profile { Name = "Films" });
            context.MediaConversions.Add(new MediaConversion
            {
                Name = "Film", State = ConversionState.Failed,
                LogEntries = [Line($"Running post-processing: {command}"), Line("Post-processing output: one\nhush9"), Line("mkvmerge said no")]
            });
            foreach (var message in new[]
                     {
                         $"Running post-processing: {command}", "Post-processing error: hush10",
                         "POST https://api.telegram.org/bot123:hush11/sendMessage failed", "Calling https://discord.com/api/webhooks/1/hush12",
                         "Key hush8-radarr refused, hush4-webhook as well",
                         "Request to http://me:hush7@nas/radarr/api/v3/movie returned 503", "Calling http://nas/radarr-hush13/x",
                         "GET http://tv:8989/api?apikey=hush16 timed out", "GET http://me:don't-hush18@tv:8989/api", "GET http://media:hush19@tv:8989/api", "GET http://me:hu/sh20@gone:80/api",
                         "GET http://tv:8989?owner=O'Neil&token=hush21", "GET http://tv:8989?login=me@home&token=hush22",
                         $"[2026-04-01 14.32.11.123] Started\n[2026-04-01 14.32.12.123] Running post-processing: {command}", "Old key 0123456789abcdef0123456789abcdef refused"
                     })
            {
                context.LogEntries.Add(new LogEntry { Timestamp = DateTime.UtcNow, Level = "INF", Source = "Test", Message = message });
            }

            context.LogEntries.Add(new LogEntry
            {
                Timestamp = DateTime.UtcNow, Level = "WRN", Source = "NotificationService", Message = "Notification 'Old' (Webhook) failed for Film",
                Exception = "System.Net.Http.HttpRequestException: HTTP 404: Cannot POST /hooks/hush17\n   at Muxarr"
            });
            await context.SaveChangesAsync();
        }

        var report = await Report();

        Assert.IsFalse(report.Contains("hush"), report);
        Assert.IsFalse(report.Contains("0123456789abcdef"), report);
        StringAssert.Contains(report, "HTTP 404");
        Assert.IsFalse(report.Contains("sh20"), report);
        StringAssert.Contains(report, "\"AudioSettings\"", "a topic is an ordinary word, not something to black out everywhere");
        StringAssert.Contains(report, "mkvmerge said no");
        StringAssert.Contains(report, "Request to http://nas/radarr/api/v3/movie returned 503");
        StringAssert.Contains(report, "POST https://api.telegram.org/[redacted] failed");
    }

    [TestMethod]
    [DataRow("http://nas:8989/sonarr/", "http://nas:8989/sonarr")]
    [DataRow("http://me:hush@nas:8989", "http://nas:8989")]
    [DataRow("http://me:hu/sh@nas:8989", "[not a valid address]")]
    [DataRow("http://me:80/hush@nas:8989", "[not a valid address]")]
    [DataRow("http://me:hu<s\"h@nas:8989", null)]
    [DataRow("me:hush@nas:8989", "[not a valid address]")]
    [DataRow("returned", "[not a valid address]")]
    [DataRow("https://nas/sonarr?owner=O'Neil&token=hush", "https://nas/sonarr")]
    [DataRow("https://nas?login=me@home&token=hush", "[not a valid address]")]
    [DataRow("http://hush:1234#Winter@nas:8989", "[not a valid address]")]
    public async Task Report_ShowsAnAddressWithoutItsLogin(string url, string? expected)
    {
        await using (var context = new AppDbContext(_options))
        {
            context.Configs.Set(new WebhookConfig { MuxarrUrl = url });
            context.Integrations.Add(new Muxarr.Data.Entities.Integration { Name = "Sonarr", Type = IntegrationType.Sonarr, Url = url });
            context.LogEntries.Add(new LogEntry { Timestamp = DateTime.UtcNow, Level = "WRN", Source = "Test", Message = $"Request to \"{url.TrimEnd('/').Replace("\"", "\\\"")}/api/v3/series\" returned Forbidden" });
            await context.SaveChangesAsync();
        }

        var report = await Report();

        Assert.IsFalse(report.Contains("hush") || report.Contains("h@"), report);
        StringAssert.Contains(report, "returned Forbidden");
        if (expected != null)
        {
            StringAssert.Contains(report, $"\"Url\": \"{expected}\"");
            StringAssert.Contains(report, $"\"MuxarrUrl\": \"{expected}\"");
        }
    }

    [TestMethod]
    [DataRow("https://media.example/muxarr", "1", "https://media.example/muxarr")]
    [DataRow("me:hush@muxarr:8183", "1", "[not a valid address]")]
    [DataRow("http://me:x\"hush@muxarr:8183", "1", "http://muxarr:8183")]
    public async Task Report_TreatsTheMuxarrAddressLikeTheOthers(string url, string apiKey, string expected)
    {
        await using (var context = new AppDbContext(_options))
        {
            context.Configs.Set(new WebhookConfig { MuxarrUrl = url });
            context.Integrations.Add(new Muxarr.Data.Entities.Integration { Name = "Sonarr", Type = IntegrationType.Sonarr, Url = "http://tv:8989", ApiKey = apiKey });
            context.LogEntries.Add(new LogEntry { Timestamp = DateTime.UtcNow, Level = "WRN", Source = "Test", Message = $"attemptedValue: {url.Replace("\"", "\\\\\"")}/api/webhook, exited with code 1." });
            await context.SaveChangesAsync();
        }

        var report = await Report();

        Assert.IsFalse(report.Contains("hush"), report);
        StringAssert.Contains(report, $"\"MuxarrUrl\": \"{expected}\"");
        StringAssert.Contains(report, "exited with code 1.", "a short key is no reason to black out every 1");
    }

    [TestMethod]
    public async Task Report_HasTheFailureBehindALongQueue()
    {
        await using (var context = new AppDbContext(_options))
        {
            context.MediaConversions.Add(new MediaConversion { Name = "Failed film", State = ConversionState.Failed, LogEntries = [Line("no space left")] });
            await context.SaveChangesAsync();
            context.MediaConversions.AddRange(Enumerable.Range(0, 60).Select(i => new MediaConversion { Name = $"Waiting {i}" }));
            await context.SaveChangesAsync();
        }

        StringAssert.Contains(await Report(), "no space left");
    }

    [TestMethod]
    public async Task Report_HasTheWholeProfile()
    {
        await using (var context = new AppDbContext(_options))
        {
            context.Profiles.Add(new Profile
            {
                Name = "Films & series", Directories = ["/data/films"],
                SubtitleSettings = new TrackSettings { Enabled = true, AllowedLanguages = [new LanguagePreference(IsoLanguage.Find("Dutch")) { MaxTracks = 1 }], Location = SubtitleLocation.InsideFile }
            });
            await context.SaveChangesAsync();
        }

        var report = await Report();

        StringAssert.Contains(report, "\"Name\": \"Films & series\"");
        StringAssert.Contains(report, "\"/data/films\"");
        StringAssert.Contains(report, "\"Language\": \"Dutch\"");
        StringAssert.Contains(report, "\"Location\": \"InsideFile\"");
    }

    private Task<string> Report()
    {
        return new DiagnosticsService(new TestDbContextFactory(_options)).BuildReportAsync();
    }

    private static ConversionLogEntry Line(string message)
    {
        return new ConversionLogEntry { Timestamp = DateTime.UtcNow, Message = message };
    }

    private class TestDbContextFactory(DbContextOptions<AppDbContext> options) : IDbContextFactory<AppDbContext>
    {
        public AppDbContext CreateDbContext()
        {
            return new AppDbContext(options);
        }
    }
}
