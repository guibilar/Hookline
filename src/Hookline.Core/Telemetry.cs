using System.Diagnostics;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace Hookline.Core;

public static class Telemetry
{
    public const string Name = "Hookline";
    public static readonly ActivitySource Source = new(Name);
    private static readonly Meter Meter = new(Name);

    public static readonly Counter<long> EventsAccepted = Meter.CreateCounter<long>("hookline.events.accepted");
    public static readonly Counter<long> Attempts = Meter.CreateCounter<long>("hookline.delivery.attempts");
    public static readonly Counter<long> LostLeases = Meter.CreateCounter<long>("hookline.delivery.lost_leases");
    public static readonly Histogram<double> AttemptDuration = Meter.CreateHistogram<double>("hookline.delivery.attempt.duration", "s");
    public static readonly Histogram<double> FirstAttemptDelay = Meter.CreateHistogram<double>("hookline.delivery.first_attempt.delay", "s");

    private static long _pending;
    private static double _oldestDueSeconds;

    static Telemetry()
    {
        Meter.CreateObservableGauge("hookline.queue.pending", () => Volatile.Read(ref _pending));
        Meter.CreateObservableGauge("hookline.queue.oldest_due", () => Volatile.Read(ref _oldestDueSeconds), "s");
    }

    public static void SetQueue(long pending, double oldestDueSeconds)
    {
        Volatile.Write(ref _pending, pending);
        Volatile.Write(ref _oldestDueSeconds, oldestDueSeconds);
    }

    /// <summary>Sends traces and metrics with OTLP, if <c>OTEL_EXPORTER_OTLP_ENDPOINT</c> is set.</summary>
    public static IServiceCollection AddHooklineTelemetry(this IServiceCollection services, string serviceName,
        Action<TracerProviderBuilder>? tracing = null)
    {
        var telemetry = services.AddOpenTelemetry()
            .ConfigureResource(r => r.AddService(serviceName))
            .WithTracing(t =>
            {
                t.AddSource(Name);
                tracing?.Invoke(t);
            })
            .WithMetrics(m => m.AddMeter(Name).AddRuntimeInstrumentation());
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("OTEL_EXPORTER_OTLP_ENDPOINT")))
            telemetry.UseOtlpExporter();
        return services;
    }
}
