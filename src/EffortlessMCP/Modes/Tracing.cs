using EffortlessMCP.Features.Observability.Contracts;
using EffortlessMCP.Features.Security.Contracts;
using OpenTelemetry;
using OpenTelemetry.Exporter;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace EffortlessMCP.Modes;

/// <summary>Sends traces and metrics to a collector that the operator named. A bounded queue is dropped when the collector is away.</summary>
public static class Tracing
{
    public static void Add(IServiceCollection services, Uri endpoint)
    {
        var guard = new EgressGuard(new(false, [$"{endpoint.Host}:{endpoint.Port}"], endpoint.Scheme == "http" ? [endpoint.GetLeftPart(UriPartial.Authority)] : []));
        void Exporter(OtlpExporterOptions e, string path) { e.Protocol = OtlpExportProtocol.HttpProtobuf; e.Endpoint = new Uri(endpoint, path); e.TimeoutMilliseconds = 5000; e.HttpClientFactory = () => guard.CreateClient(TimeSpan.FromSeconds(3)); }
        services.AddOpenTelemetry().ConfigureResource(r => r.AddService(Telemetry.Name, serviceVersion: Product.Version))
            .WithTracing(t => t.AddSource(Telemetry.Name).AddOtlpExporter(e => { Exporter(e, "/v1/traces"); e.ExportProcessorType = ExportProcessorType.Batch; e.BatchExportProcessorOptions.MaxQueueSize = 2048; }))
            .WithMetrics(m => m.AddMeter(Telemetry.Name).AddOtlpExporter(e => Exporter(e, "/v1/metrics")));
    }
}
