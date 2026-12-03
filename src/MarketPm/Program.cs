using KurrentDB.Client;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Windlet.ProcessManagers.MarketPm;

internal static class Program
{
    private static async Task Main(string[] args)
    {
        Console.Title = "Windlet market-pm";
        var env = Environment.GetEnvironmentVariable("DOTNET_ENVIRONMENT") ?? Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT") ?? "Development";
        var configuration = new ConfigurationBuilder()
            .SetBasePath(AppContext.BaseDirectory)
            .AddJsonFile("appsettings.json", optional: true, reloadOnChange: false)
            .AddJsonFile($"appsettings.{env}.json", optional: true, reloadOnChange: false)
            .AddEnvironmentVariables()
            .Build();
        var settings = configuration.GetSection("ProcessManager").Get<MarketPmSettings>() ?? new MarketPmSettings();
        settings.EventStoreLink = configuration["EVENTSTORE_LINK"] ?? settings.EventStoreLink;
        settings.BusLink = configuration["BUS_LINK"] ?? settings.BusLink;
        if (settings.Problems() is { Count: > 0 } problems)
            throw new InvalidOperationException("market-pm cannot start: " + string.Join("; ", problems) + ".");
        KurrentDBClient store;
        try
        {
            store = KurrentMarketEvents.Connect(settings.EventStoreLink);
        }
        catch (Exception)
        {
            // Never the exception's text: it may quote the connection string, credentials included.
            throw new InvalidOperationException("market-pm cannot start: EVENTSTORE_LINK is not a KurrentDB connection string.");
        }
        if (!Uri.TryCreate(settings.BusLink, UriKind.Absolute, out var bus) || bus.Scheme is not ("amqp" or "amqps"))
            throw new InvalidOperationException("market-pm cannot start: BUS_LINK is not an amqp:// or amqps:// URL.");

        var builder = Host.CreateApplicationBuilder(args);
        builder.Logging.ClearProviders();
        builder.Logging.AddSimpleConsole(options =>
        {
            options.SingleLine = true;
            options.TimestampFormat = "yyyy-MM-dd HH:mm:ss ";
        });
        builder.Logging.AddShippedLogs();
        builder.Logging.AddFilter("Microsoft.*", LogLevel.Error);
        builder.Logging.AddFilter("System.Net.Http.*", LogLevel.Error);
        builder.Logging.AddFilter("Polly", LogLevel.Warning);

        builder.Services.AddSingleton(settings);
        builder.Services.AddSingleton(TimeProvider.System);
        var baas = builder.Services.AddHttpClient(PlatformApiClient.ClientName);
        if (!string.Equals(env, "Production", StringComparison.OrdinalIgnoreCase))
            baas.ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator
            });
        baas.AddStandardResilienceHandler(options => PlatformApiClient.Bound(options, settings));
        builder.Services.AddSingleton<PlatformApiClient>();
        builder.Services.AddSingleton(store);
        builder.Services.AddSingleton<IMarketEvents, KurrentMarketEvents>();
        builder.Services.AddSingleton<IReadings, RabbitMqReadings>();
        builder.Services.AddSingleton<IInvitationEvents, KurrentInvitationEvents>();
        builder.Services.AddSingleton<ISupportEmailEvents, KurrentSupportEmailEvents>();
        builder.Services.AddSingleton<IFundingEvents, KurrentFundingEvents>();
        builder.Services.AddSingleton<IExpiryEvents, KurrentExpiryEvents>();
        builder.Services.AddHostedService<MarketPmService>();
        builder.Services.AddHostedService<InvitationProcessManager>();
        builder.Services.AddHostedService<SupportEmailProcessManager>();
        builder.Services.AddHostedService<FundingProcessManager>();
        builder.Services.AddHostedService<ExpiryProcessManager>();

        using var host = builder.Build();
        await host.RunAsync();
    }
}
