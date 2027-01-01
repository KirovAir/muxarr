using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Muxarr.Core.Config;
using Muxarr.Core.Extensions;
using Muxarr.Core.Language;
using Muxarr.Core.Utilities;
using Muxarr.Data;
using Muxarr.Data.Entities;
using Muxarr.Data.Extensions;
using Muxarr.Web.Helpers;
using Muxarr.Web.Services.Notifications;

namespace Muxarr.Web.Services;

/// <summary>One text file to attach to an issue. It ends up in public, so passwords, keys and tokens stay out.</summary>
public partial class DiagnosticsService(IDbContextFactory<AppDbContext> contextFactory)
{
    private const int RecentConversions = 50;
    private const int RecentLogLines = 5000;
    private const int MaxMessageLength = 4000;
    private const string Redacted = "[redacted]";

    private static readonly JsonSerializerOptions Json = new(JsonHelper.Settings)
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new LanguageNameConverter() }
    };

    // The command and what it prints can hold anything, so nothing of it is exported.
    [GeneratedRegex("(Running post-processing|Post-processing (output|error|failed)): .*", RegexOptions.Singleline)]
    private static partial Regex PostProcessing { get; }

    [GeneratedRegex("""https?://[^\s"<>]+""", RegexOptions.IgnoreCase)]
    private static partial Regex Url { get; }

    // The keys of Sonarr, Radarr and Muxarr itself, also the ones that are no longer in the settings.
    [GeneratedRegex("(?<![0-9a-z])[0-9a-f]{32}(?![0-9a-z])", RegexOptions.IgnoreCase)]
    private static partial Regex ApiKey { get; }

    [GeneratedRegex(@"HTTP \d{3}")]
    private static partial Regex HttpStatus { get; }

    public async Task<string> BuildReportAsync(CancellationToken token = default)
    {
        await using var context = await contextFactory.CreateDbContextAsync(token);
        var integrations = await context.Integrations.AsNoTracking().OrderBy(i => i.Id).ToListAsync(token);
        var notifications = context.Configs.GetOrDefault<List<NotificationConfig>>();
        var webhook = context.Configs.GetOrDefault<WebhookConfig>();

        var keys = integrations.Select(i => i.ApiKey).Append(webhook.ApiKey).Select(k => k.Trim()).Where(k => k.Length >= 8).ToList();
        var urls = integrations.Select(i => i.Url).Append(webhook.MuxarrUrl).Select(u => u.Trim().TrimEnd('/')).Where(u => u.Length > 0).ToList();
        string Clean(string text) => Redact(text, keys, urls);

        var report = new StringBuilder();
        await WriteEnvironment(report, token);
        report.Append(Clean(await Settings(context, integrations, notifications, webhook, token)));
        await WriteConversions(report, context, Clean, token);
        await WriteLog(report, context, Clean, token);
        return report.ToString();
    }

    private static async Task WriteEnvironment(StringBuilder report, CancellationToken token)
    {
        report.AppendLine("Contains file names and folders from your library. Have a look before you post it.");
        report.AppendLine();
        report.AppendLine($"Muxarr {AppInfo.FullVersion}");
        report.AppendLine($"{RuntimeInformation.FrameworkDescription}, {RuntimeInformation.OSDescription}, {RuntimeInformation.ProcessArchitecture}");
        report.AppendLine($"PUID {Environment.GetEnvironmentVariable("PUID") ?? "-"}, PGID {Environment.GetEnvironmentVariable("PGID") ?? "-"}");
        report.AppendLine(await ToolVersion("mkvmerge", "--version", token));
        report.AppendLine(await ToolVersion("ffmpeg", "-version", token));
        report.AppendLine($"Times are in {TimeZoneInfo.Local.Id}, now {Time(DateTime.UtcNow)}");
    }

    private static async Task<string> Settings(AppDbContext context, List<Integration> integrations,
        List<NotificationConfig> notifications, WebhookConfig webhook, CancellationToken token)
    {
        var report = new StringBuilder();
        var processing = context.Configs.GetOrDefault<ProcessingConfig>();
        Section(report, "Settings");
        report.AppendLine(JsonSerializer.Serialize(new
        {
            Processing = new { processing.ScanIntervalMinutes, processing.ConversionTimeoutMinutes, processing.QueueScannedFiles, processing.PostProcessingEnabled },
            Webhook = new { webhook.DelaySeconds, webhook.AutoQueue, MuxarrUrl = ShownAddress(webhook.MuxarrUrl) },
            PathMappings = context.Configs.GetOrDefault<PathMappingConfig>().Mappings,
            Integrations = integrations.Select(i => new { i.Type, i.Name, Url = ShownAddress(i.Url) }),
            Notifications = notifications.Select(n => new { n.Provider, n.Enabled, n.Triggers })
        }, Json));

        Section(report, "Profiles");
        foreach (var profile in await context.Profiles.AsNoTracking().OrderBy(p => p.Id).ToListAsync(token))
        {
            var json = JsonSerializer.SerializeToNode(profile, Json)!.AsObject();
            json.Remove(nameof(Profile.MediaFiles));
            report.AppendLine(json.ToJsonString(Json));
        }

        return report.ToString();
    }

    private static async Task WriteConversions(StringBuilder report, AppDbContext context, Func<string, string> clean,
        CancellationToken token)
    {
        var conversions = await context.MediaConversions.AsNoTracking()
            .Where(c => c.State != ConversionState.New)
            .OrderByDescending(c => c.Id)
            .Take(RecentConversions)
            .Select(c => new { c.Id, c.Name, c.State, c.IsCustomConversion, c.CreatedDate, c.SizeBefore, c.SizeAfter })
            .ToListAsync(token);

        Section(report, $"Last {RecentConversions} conversions, newest first");
        foreach (var c in conversions)
        {
            report.AppendLine($"#{c.Id} {Time(c.CreatedDate)} {c.State}{(c.IsCustomConversion ? " (custom)" : "")} {c.Name}, {c.SizeBefore.DisplayFileSize()} to {c.SizeAfter.DisplayFileSize()}");
            if (c.State != ConversionState.Failed)
            {
                continue;
            }

            var lines = context.Set<ConversionLogEntry>().AsNoTracking().Where(l => l.MediaConversionId == c.Id).OrderBy(l => l.Id);
            await foreach (var line in lines.AsAsyncEnumerable().WithCancellation(token))
            {
                report.AppendLine($"    {Time(line.Timestamp)} {Clip(clean(line.Message))}");
            }
        }
    }

    private static async Task WriteLog(StringBuilder report, AppDbContext context, Func<string, string> clean,
        CancellationToken token)
    {
        Section(report, $"Last {RecentLogLines} log lines, newest first");
        var lines = context.LogEntries.AsNoTracking().OrderByDescending(l => l.Id).Take(RecentLogLines);
        await foreach (var line in lines.AsAsyncEnumerable().WithCancellation(token))
        {
            report.AppendLine($"{Time(line.Timestamp)} {line.Level} {line.Source}: {Clip(clean(line.Message))}");
            if (string.IsNullOrEmpty(line.Exception))
            {
                continue;
            }

            // The answer of a notification server can repeat the address it was called on, token included.
            report.AppendLine(line.Source == nameof(NotificationService)
                ? $"{HttpStatus.Match(line.Exception).Value} {Redacted}".TrimStart()
                : Clip(clean(line.Exception.TrimEnd())));
        }
    }

    private static string Redact(string text, List<string> keys, List<string> ownUrls)
    {
        text = PostProcessing.Replace(text, $"$1: {Redacted}");
        // As it was typed, a login can hold characters that end an address in a log line.
        foreach (var url in ownUrls.Where(u => u.Contains('@') || u.Contains('?')))
        {
            // The log writes a quote as \", and as \\" when it was in a JSON answer.
            foreach (var quote in (string[])["\"", "\\\"", "\\\\\""])
            {
                text = text.Replace(url.Replace("\"", quote), ShownAddress(url));
            }
        }

        // Notification addresses carry their token in the path, so only Sonarr, Radarr and Muxarr keep theirs.
        var keepPath = ownUrls.Select(Address).OfType<Uri>().Select(u => WithoutLogin(u) + "/").ToList();
        text = Url.Replace(text, m =>
        {
            var url = m.Value.TrimEnd('\'', ')', ',', '.', ';', ':');
            var shown = Redacted;
            if (Address(url) is { } address)
            {
                shown = WithoutLogin(address);
                if (address.AbsolutePath != "/" && !keepPath.Any(k => (shown + "/").StartsWith(k, StringComparison.OrdinalIgnoreCase)))
                {
                    shown = $"{address.Scheme}://{address.Authority}/{Redacted}";
                }
            }

            return shown + m.Value[url.Length..];
        });

        foreach (var key in keys)
        {
            text = text.Replace(key, Redacted);
        }

        return ApiKey.Replace(text, Redacted);
    }

    // An @ after the host is the end of a login with a /, ? or # in it.
    private static Uri? Address(string url)
    {
        return Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" && !$"{uri.PathAndQuery}{uri.Fragment}".Contains('@')
            ? uri
            : null;
    }

    private static string WithoutLogin(Uri address)
    {
        return $"{address.Scheme}://{address.Authority}{address.AbsolutePath.TrimEnd('/')}";
    }

    private static string ShownAddress(string url)
    {
        return string.IsNullOrWhiteSpace(url) ? "" : Address(url) is { } address ? WithoutLogin(address) : "[not a valid address]";
    }

    // ffmpeg puts its error at the end of a long output.
    private static string Clip(string text)
    {
        return text.Length <= MaxMessageLength
            ? text
            : $"{text[..(MaxMessageLength / 2)]}\n[...]\n{text[^(MaxMessageLength / 2)..]}";
    }

    private static async Task<string> ToolVersion(string tool, string argument, CancellationToken token)
    {
        try
        {
            var result = await ProcessExecutor.ExecuteProcessAsync(tool, argument, TimeSpan.FromSeconds(5), cancel: token);
            return result.Output?.Split('\n')[0].Trim() is { Length: > 0 } line ? line : $"{tool}: exit code {result.ExitCode}";
        }
        catch (Exception e)
        {
            return $"{tool}: {e.Message}";
        }
    }

    private static void Section(StringBuilder report, string title)
    {
        report.AppendLine().AppendLine($"== {title} ==");
    }

    private static string Time(DateTime utc)
    {
        return utc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
    }

    private class LanguageNameConverter : JsonConverter<IsoLanguage>
    {
        public override IsoLanguage Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            return IsoLanguage.Find(reader.GetString());
        }

        public override void Write(Utf8JsonWriter writer, IsoLanguage value, JsonSerializerOptions options)
        {
            writer.WriteStringValue(value.Name);
        }
    }
}
