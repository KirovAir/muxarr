using System.Net;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Muxarr.Core.Api;
using Muxarr.Core.Utilities;
using Muxarr.Data;
using Muxarr.Data.Entities;
using Muxarr.Data.Extensions;
using Muxarr.Web.Services;

namespace Muxarr.Tests;

/// <summary>
/// Sonarr or Radarr being down used to read as an empty library: every title and
/// original language was forgotten.
/// </summary>
[TestClass]
public class ArrSyncFailureTests
{
    private const string Movie = """[{"id":1,"title":"A","originalLanguage":{"id":8,"name":"Japanese"},"movieFile":{"path":"/m/a.mkv"}}]""";
    private const string Series = """[{"id":1,"title":"One","path":"/tv/one","originalLanguage":{"id":8,"name":"Japanese"}},{"id":2,"title":"Two","path":"/tv/two","originalLanguage":{"id":1,"name":"English"}}]""";

    private string _dbPath = null!;
    private ServiceProvider _provider = null!;

    [TestInitialize]
    public void Setup()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"muxarr_arrfail_{Guid.NewGuid():N}.db");
        var services = new ServiceCollection();
        services.AddDbContext<AppDbContext>(o => o.UseSqlite($"Data Source={_dbPath}"));
        _provider = services.BuildServiceProvider();
        using var scope = _provider.CreateScope();
        scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.EnsureCreated();
    }

    [TestCleanup]
    public void Cleanup()
    {
        using (var scope = _provider.CreateScope())
        {
            scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.EnsureDeleted();
        }

        _provider.Dispose();
    }

    [TestMethod]
    public async Task RadarrDown_KeepsWhatWasKnown_AndTriesAgainRightAway()
    {
        await AddIntegration(IntegrationType.Radarr);
        await Sync(_ => Movie);
        await ExpireThrottle();

        await Sync(_ => null);
        Assert.AreEqual(1, await Count());

        // No five minute wait after a failure, and a real empty library still clears the rows.
        await Sync(_ => "[]");
        Assert.AreEqual(0, await Count());
    }

    [TestMethod]
    public async Task OneSeriesFailing_KeepsItsEpisodes()
    {
        await AddIntegration(IntegrationType.Sonarr);
        string? Reply(string url, string one, string? two) => url.EndsWith("/series") ? Series : url.Contains("seriesId=1") ? one : two;

        await Sync(u => Reply(u, Episode(10, "/tv/one/1.mkv"), Episode(20, "/tv/two/1.mkv")));
        await ExpireThrottle();
        await Sync(u => Reply(u, Episode(11, "/tv/one/2.mkv"), null));

        CollectionAssert.AreEquivalent(new[] { "/tv/one/1.mkv", "/tv/one/2.mkv", "/tv/two/1.mkv" }, await Paths());

        await ExpireThrottle();
        await Sync(u => Reply(u, Episode(11, "/tv/one/2.mkv"), Episode(20, "/tv/two/1.mkv")));
        CollectionAssert.AreEquivalent(new[] { "/tv/one/2.mkv", "/tv/two/1.mkv" }, await Paths());
    }

    [TestMethod]
    public async Task SyncBeforeSetup_DoesNotHoldOffTheFirstRealOne()
    {
        await Sync(_ => Movie);
        await AddIntegration(IntegrationType.Radarr);
        await Sync(_ => Movie);

        Assert.AreEqual(1, await Count());
    }

    private static string Episode(int id, string path)
    {
        return $$$"""[{"id":{{{id}}},"seasonNumber":1,"episodeNumber":1,"hasFile":true,"episodeFile":{"path":"{{{path}}}"}}]""";
    }

    private async Task AddIntegration(IntegrationType type)
    {
        await Db(async c =>
        {
            c.Integrations.Add(new Muxarr.Data.Entities.Integration { Name = "Arr", Type = type, Url = "http://arr", ApiKey = "key" });
            return await c.SaveChangesAsync();
        });
    }

    private Task<int> Count()
    {
        return Db(c => c.MediaInfos.CountAsync());
    }

    private Task<List<string>> Paths()
    {
        return Db(c => c.MediaInfos.Select(x => x.Path).ToListAsync());
    }

    private Task ExpireThrottle()
    {
        return Db(async c =>
        {
            c.Configs.Set(DateTime.UtcNow.AddHours(-1), "LastArrSync");
            return await c.SaveChangesAsync();
        });
    }

    private async Task<T> Db<T>(Func<AppDbContext, Task<T>> fn)
    {
        using var scope = _provider.CreateScope();
        return await fn(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }

    // A null reply is an arr that is down.
    private Task Sync(Func<string, string?> reply)
    {
        var api = new ArrApiClient(NullLogger<ArrApiClient>.Instance, new StubArr(reply));
        return new ArrSyncService(_provider.GetRequiredService<IServiceScopeFactory>(), NullLogger<ArrSyncService>.Instance, api)
            .RunAsync(CancellationToken.None);
    }

    private sealed class StubArr(Func<string, string?> reply) : HttpMessageHandler, IHttpClientFactory
    {
        public HttpClient CreateClient(string name)
        {
            return new HttpClient(this, false);
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var body = reply(request.RequestUri!.ToString());
            return Task.FromResult(new HttpResponseMessage(body == null ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK)
            {
                Content = new StringContent(body ?? "", Encoding.UTF8, "application/json")
            });
        }
    }
}
