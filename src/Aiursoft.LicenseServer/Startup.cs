using Aiursoft.AiurProtocol;
using Aiursoft.CSTools.Tools;
using Aiursoft.Canon.TaskQueue;
using Aiursoft.Canon.BackgroundJobs;
using Aiursoft.Canon.ScheduledTasks;
using Aiursoft.DbTools.Switchable;
using Aiursoft.Scanner;
using Aiursoft.LicenseServer.Configuration;
using Aiursoft.WebTools.Abstractions.Models;
using Aiursoft.LicenseServer.InMemory;
using Aiursoft.LicenseServer.MySql;
using Aiursoft.LicenseServer.Services.Authentication;
using Aiursoft.LicenseServer.Services.BackgroundJobs;
using Aiursoft.LicenseServer.Services.Commerce;
using Aiursoft.LicenseServer.Services.Licensing;
using Aiursoft.LicenseServer.Services.Support;
using Aiursoft.LicenseServer.Sqlite;
using Aiursoft.UiStack.Layout;
using Aiursoft.UiStack.Navigation;
using Microsoft.AspNetCore.Mvc.Razor;
using Aiursoft.ClickhouseLoggerProvider;
using Newtonsoft.Json;
using Newtonsoft.Json.Serialization;
using System.Diagnostics.CodeAnalysis;

namespace Aiursoft.LicenseServer;

[ExcludeFromCodeCoverage]
public class Startup : IWebStartup
{
    public void ConfigureServices(IConfiguration configuration, IWebHostEnvironment environment, IServiceCollection services)
    {
        // AppSettings.
        services.Configure<AppSettings>(configuration.GetSection("AppSettings"));
        services.Configure<LicensePoolOptions>(configuration.GetSection(LicensePoolOptions.SectionName));

        // Relational database
        var (connectionString, dbType, allowCache) = configuration.GetDbSettings();
        services.AddSwitchableRelationalDatabase(
            dbType: EntryExtends.IsInUnitTests() ? "InMemory" : dbType,
            connectionString: connectionString,
            supportedDbs:
            [
                new MySqlSupportedDb(allowCache: allowCache, splitQuery: false),
                new SqliteSupportedDb(allowCache: allowCache, splitQuery: true),
                new InMemorySupportedDb()
            ]);

        services.AddLogging(builder =>
        {
            builder.AddClickhouse(options => configuration.GetSection("Logging:Clickhouse").Bind(options));
        });

        // Authentication and Authorization
        services.AddTemplateAuth(configuration);

        // Services
        services.AddMemoryCache();
        services.AddHttpClient();
        services.AddAiurProtocolClient();
        services.AddAssemblyDependencies(typeof(Startup).Assembly);
        services.AddScoped<IAlertCenterSettingsProvider, AlertCenterSettingsProvider>();
        services.AddScoped<ISupportAlertCenterClient, SupportAlertCenterClient>();
        services.AddScoped<IPaddleSettingsProvider, PaddleSettingsProvider>();
        services.AddScoped<IPaddleApiClient, PaddleApiClient>();
        services.AddScoped<ISmtpSettingsProvider, SmtpSettingsProvider>();
        services.AddScoped<ISmtpEmailTransport, SmtpEmailTransport>();
        services.AddSingleton<NavigationState<Startup>>();
        services.AddHostedService<LicensePoolStartupService>();

        // Background job infrastructure
        services.AddTaskQueueEngine();
        services.AddScheduledTaskEngine();

        // Background jobs
        services.RegisterBackgroundJob<DummyJob>();
        var orphanAvatarCleanupJob = services.RegisterBackgroundJob<OrphanAvatarCleanupJob>();
        var supportTicketEscalationJob = services.RegisterBackgroundJob<SupportTicketEscalationJob>();

        // Scheduled tasks (attach a schedule to any registered background job)
        services.RegisterScheduledTask(
            registration: orphanAvatarCleanupJob,
            period:     TimeSpan.FromHours(6),
            startDelay: TimeSpan.FromMinutes(5));
        services.RegisterScheduledTask(
            registration: supportTicketEscalationJob,
            period:     TimeSpan.FromMinutes(5),
            startDelay: TimeSpan.FromMinutes(1));

        // Controllers and localization
        services.AddControllersWithViews()
            .AddNewtonsoftJson(options =>
            {
                options.SerializerSettings.DateTimeZoneHandling = DateTimeZoneHandling.Utc;
                options.SerializerSettings.ContractResolver = new DefaultContractResolver();
            })
            .AddApplicationPart(typeof(Startup).Assembly)
            .AddApplicationPart(typeof(UiStackLayoutViewModel).Assembly)
            .AddViewLocalization(LanguageViewLocationExpanderFormat.Suffix)
            .AddDataAnnotationsLocalization();
    }

    public void Configure(WebApplication app)
    {
        app.UseExceptionHandler("/Error/Code500");
        app.UseStatusCodePagesWithReExecute("/Error/Code{0}");
        app.UseStaticFiles();
        app.UseRouting();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapDefaultControllerRoute();
    }
}
