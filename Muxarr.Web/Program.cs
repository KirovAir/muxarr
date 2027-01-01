using System.Text;
using Blazored.Modal;
using Blazored.Toast;
using Microsoft.AspNetCore.DataProtection;
using Muxarr.Core.Api;
using Muxarr.Core.Utilities;
using Muxarr.Data;
using Muxarr.Web.Authentication;
using Muxarr.Web.Components;
using Muxarr.Web.HealthChecks;
using Muxarr.Web.Logging;
using Muxarr.Web.Services;
using Muxarr.Web.Services.Notifications;
using Muxarr.Web.Services.Scheduler;

var builder = WebApplication.CreateBuilder(args);

builder.ConfigureLogging();

await builder.RunWithLoggingAsync(async b =>
{
    // Core framework
    b.Services.AddRazorComponents()
        .AddInteractiveServerComponents();
    b.Services.AddControllers().AddJsonOptions(opt => { JsonHelper.ConfigureJsonDotNetDefaults(opt.JsonSerializerOptions); });
    b.Services.AddHttpContextAccessor();
    b.Services.AddMemoryCache();

    // Data
    b.Services.AddDbContext<AppDbContext>();
    b.Services.AddDataProtection()
        .PersistKeysToDbContext<AppDbContext>();
    b.Services.AddHttpClient(ArrApiClient.HttpClientName, client => { client.Timeout = TimeSpan.FromSeconds(10); });

    // Authentication & rate limiting
    b.Services.AddMuxarrAuthentication();

    // Background services
    b.Services.AddSingleton<ArrApiClient>();
    b.Services.AddSingleton<ArrUpdateService>();
    b.Services.AddScheduledService<TimeAgoService>();
    b.Services.AddScheduledService<MediaConverterService>();
    b.Services.AddScheduledService<ArrSyncService>();
    b.Services.AddScheduledService<MediaScannerService>();
    b.Services.AddScheduledService<WebhookService>();
    b.Services.AddScheduledService<LogWriterService>();
    b.Services.AddHostedService<ScheduledServiceManager>();

    // Notifications
    b.Services.AddNotifications();

    // UI services
    b.Services.AddScoped<LibraryStatsService>();
    b.Services.AddScoped<TooltipService>();
    b.Services.AddSingleton<LibrarySelectionStore>();
    b.Services.AddScoped<BrowserService>();
    b.Services.AddScoped<DiagnosticsService>();
    b.Services.AddBlazoredModal();
    b.Services.AddBlazoredToast();

    // Health checks
    b.Services.AddCachedHealthChecks();

    var app = b.Build();

    // Migrate database before accepting requests
    using (var scope = app.Services.CreateScope())
    {
        var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var logger = scope.ServiceProvider.GetRequiredService<ILogger<AppDbContext>>();
        await context.Initialize(logger, app.Configuration.GetValue<bool>("Muxarr:Auth:Reset"));
    }

    // Subscribes to converter events in its constructor, so it has to exist before the first conversion.
    app.Services.GetRequiredService<NotificationService>();

    // HTTP pipeline
    if (!app.Environment.IsDevelopment())
    {
        app.UseExceptionHandler("/Error", true);
    }

    app.UseStaticFiles();
    app.MapStaticAssets();

    app.UseMuxarrAuthentication();
    app.UseAntiforgery();

    app.MapControllers();
    app.MapCachedHealthChecks();
    // No extension in the address: SetupAuthMiddleware lets those through without a login.
    app.MapGet("/logs/export", async (DiagnosticsService diagnostics, HttpContext http) =>
    {
        http.Response.Headers.CacheControl = "no-store";
        var report = await diagnostics.BuildReportAsync(http.RequestAborted);
        return Results.File(Encoding.UTF8.GetBytes(report), "text/plain; charset=utf-8", $"muxarr-{DateTime.UtcNow:yyyyMMdd-HHmm}.txt");
    });
    app.MapRazorComponents<App>()
        .AddInteractiveServerRenderMode();

    app.Run();
});
