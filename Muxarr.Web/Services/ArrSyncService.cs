using Microsoft.EntityFrameworkCore;
using Muxarr.Core.Api;
using Muxarr.Core.Config;
using Muxarr.Core.Utilities;
using Muxarr.Data;
using Muxarr.Data.Entities;
using Muxarr.Data.Extensions;
using Muxarr.Web.Services.Scheduler;

namespace Muxarr.Web.Services;

public class ArrSyncService(
    IServiceScopeFactory serviceScopeFactory,
    ILogger<ArrSyncService> logger,
    ArrApiClient arrApi) : ScheduledServiceBase(logger)
{
    private DateTime _lastSync;

    public override TimeSpan? Interval => TimeSpan.FromDays(1);

    protected override async Task ExecuteAsync(CancellationToken token)
    {
        using var scope = serviceScopeFactory.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        _lastSync = context.Configs.Get<DateTime?>("LastArrSync") ?? DateTime.MinValue;

        if (DateTime.UtcNow - _lastSync > TimeSpan.FromMinutes(5))
        {
            // Only a sync that read something holds off the next one, or the first scan after setup has no languages.
            if (await SyncArrs(context, token))
            {
                _lastSync = DateTime.UtcNow;
                context.Configs.Set(_lastSync, "LastArrSync");
                await context.SaveChangesAsync(token);
            }
        }
    }

    private async Task<bool> SyncArrs(AppDbContext context, CancellationToken token)
    {
        var integrations = await context.Integrations.ToListAsync(token);
        var mappings = context.Configs.GetOrDefault<PathMappingConfig>().Mappings;

        var anyRead = false;
        foreach (var integration in integrations)
        {
            if (string.IsNullOrWhiteSpace(integration.Url) || string.IsNullOrWhiteSpace(integration.ApiKey))
            {
                continue;
            }

            try
            {
                if (integration.Type == IntegrationType.Radarr)
                {
                    var (result, complete) = await arrApi.SyncMovies(integration);
                    if (result.Count > 0)
                    {
                        logger.LogInformation("Synced {Count} movie(s) from {Name}", result.Count, integration.Name);
                    }

                    await SyncMedia(context, result.Select(x => new MediaInfo
                    {
                        ExternalId = x.Id,
                        IntegrationId = integration.Id,
                        IsMovie = true,
                        OriginalLanguage = x.OriginalLanguage?.Name ?? string.Empty,
                        Path = PathMapper.Resolve(x.MovieFile.Path, mappings),
                        Title = x.Title
                    }), integration.Id, complete, token);
                    anyRead |= complete || result.Count > 0;
                }
                else
                {
                    var (result, complete) = await arrApi.SyncSeries(integration);
                    if (result.Count > 0)
                    {
                        logger.LogInformation("Synced {Count} series from {Name}", result.Count, integration.Name);
                    }

                    await SyncMedia(context, result.Select(x => new MediaInfo
                    {
                        ExternalId = x.Id,
                        IntegrationId = integration.Id,
                        IsMovie = false,
                        OriginalLanguage = x.OriginalLanguage?.Name ?? string.Empty,
                        Path = PathMapper.Resolve(x.Path, mappings),
                        Title = x.Title
                    }), integration.Id, complete, token);
                    anyRead |= complete || result.Count > 0;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Failed to sync {Name}, skipping", integration.Name);
                context.ChangeTracker.Clear();
            }
        }

        return anyRead;
    }

    private static async Task SyncMedia(AppDbContext context, IEnumerable<MediaInfo> newMedia, int externalServiceId,
        bool complete, CancellationToken token)
    {
        var currentMedia = await context.MediaInfos.Where(x => x.IntegrationId == externalServiceId).ToListAsync(token);
        var newMediaDict = newMedia.ToDictionary(m => m.ExternalId);

        foreach (var media in currentMedia)
        {
            if (newMediaDict.TryGetValue(media.ExternalId, out var updatedMedia))
            {
                if (media.OriginalLanguage != updatedMedia.OriginalLanguage ||
                    media.Path != updatedMedia.Path)
                {
                    media.OriginalLanguage = updatedMedia.OriginalLanguage;
                    media.Path = updatedMedia.Path;
                }

                newMediaDict.Remove(media.ExternalId);
            }
            else if (complete)
            {
                context.MediaInfos.Remove(media);
            }
        }

        context.MediaInfos.AddRange(newMediaDict.Values);

        await context.SaveChangesAsync(token);
        context.ChangeTracker.Clear();
    }
}
