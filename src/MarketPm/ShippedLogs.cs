using Microsoft.Extensions.Logging;
using OpenTelemetry.Exporter;
using OpenTelemetry.Logs;

namespace Windlet.ProcessManagers.MarketPm;

/// <summary>
/// The second sink: the console stays text for people, and this copy leaves structured for the log store. It switches
/// itself on only where the IaC sets OTEL_EXPORTER_OTLP_ENDPOINT (with OTEL_SERVICE_NAME and the platform as
/// service.namespace in OTEL_RESOURCE_ATTRIBUTES), so an image can ship ahead of its config and the testbed needs nothing.
/// A plain HttpClient, not the factory's: the factory's would log every export, and those lines would be shipped too.
/// </summary>
internal static class ShippedLogs
{
    public static void AddShippedLogs(this ILoggingBuilder logging)
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("OTEL_EXPORTER_OTLP_ENDPOINT")))
            return;

        logging.AddOpenTelemetry(options =>
        {
            options.IncludeScopes = true;
            options.IncludeFormattedMessage = true;
            options.AddOtlpExporter(exporter =>
            {
                exporter.Protocol = OtlpExportProtocol.HttpProtobuf;
                exporter.HttpClientFactory = () => new HttpClient();
            });
        });
    }
}
