using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Hookline.Core.Delivery;

/// <summary>Claims due deliveries and sends them in parallel.</summary>
public sealed class DeliveryWorker(DeliveryQueue queue, WebhookSender sender, IOptions<HooklineOptions> options,
    ILogger<DeliveryWorker> logger) : BackgroundService
{
    private readonly ConcurrentDictionary<Guid, (Guid TenantId, Task Task)> _running = new();
    private readonly SemaphoreSlim _wake = new(0, 1);

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        var o = options.Value;
        try
        {
            while (!stop.IsCancellationRequested)
            {
                var free = o.MaxParallel - _running.Count;
                var claimed = 0;
                if (free > 0)
                {
                    try
                    {
                        // The claim does not use the stop token: a stop after the commit loses the leases until they expire.
                        var deliveries = await queue.ClaimAsync(free,
                            _running.Values.CountBy(r => r.TenantId).ToDictionary(), CancellationToken.None);
                        claimed = deliveries.Count;
                        foreach (var delivery in deliveries) Start(delivery);
                    }
                    catch (Exception e)
                    {
                        logger.LogError(e, "The claim failed. The worker tries again.");
                        await Task.Delay(TimeSpan.FromSeconds(1), stop);
                    }
                }
                // A finished delivery wakes the loop, because it frees a place in the worker and at its endpoint.
                if (claimed == 0) await _wake.WaitAsync(o.PollInterval, stop);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }

        // A normal stop completes the requests in progress. After a crash, their leases expire.
        await Task.WhenAll(_running.Values.Select(r => r.Task));
    }

    private void Start(ClaimedDelivery delivery)
    {
        // The dictionary gets the task before the task can remove itself.
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _running[delivery.LeaseToken] = (delivery.TenantId, RunAsync());
        ready.SetResult();

        async Task RunAsync()
        {
            await ready.Task;
            try
            {
                await DeliverAsync(delivery);
            }
            catch (Exception e)
            {
                logger.LogError(e, "The result of delivery {DeliveryId} was not saved. Its lease will expire.", delivery.Id);
            }
            finally
            {
                _running.TryRemove(delivery.LeaseToken, out _);
                try { _wake.Release(); } catch (SemaphoreFullException) { }
            }
        }
    }

    private async Task DeliverAsync(ClaimedDelivery delivery)
    {
        // The parent is the request that sent the event: one trace shows the event from intake to its last attempt.
        ActivityContext.TryParse(delivery.TraceParent, null, isRemote: true, out var parent);
        using var activity = Telemetry.Source.StartActivity("webhook.deliver", ActivityKind.Client, parent);
        activity?.SetTag("hookline.event.id", delivery.EventId);
        activity?.SetTag("hookline.event.type", delivery.Type);
        activity?.SetTag("hookline.delivery.id", delivery.Id);
        activity?.SetTag("hookline.endpoint.id", delivery.EndpointId);
        activity?.SetTag("hookline.attempt", delivery.AttemptCount + 1);

        var result = await sender.SendAsync(delivery);
        if (result.Error == WebhookSender.UnreadableSecret)
            logger.LogError("The secret of endpoint {EndpointId} cannot be decrypted. Examine Hookline:MasterKey, or make a new secret.", delivery.EndpointId);
        var status = await queue.CompleteAsync(delivery, result, CancellationToken.None);

        activity?.SetTag("http.response.status_code", result.StatusCode);
        if (!result.Success) activity?.SetStatus(ActivityStatusCode.Error, result.Error);
        if (status is null)
        {
            Telemetry.LostLeases.Add(1);
            logger.LogWarning("Delivery {DeliveryId} lost its lease. Another worker has it.", delivery.Id);
            return;
        }
        activity?.SetTag("hookline.delivery.status", status);
        Telemetry.Attempts.Add(1, new KeyValuePair<string, object?>("outcome", result.Success ? "success" : "failure"));
        Telemetry.AttemptDuration.Record(result.DurationMs / 1000d);
        if (delivery.AttemptCount == 0)
            Telemetry.FirstAttemptDelay.Record(Math.Max(0, (result.StartedAt - delivery.CreatedAt).TotalSeconds));
        if (status == "dead")
            logger.LogWarning("Delivery {DeliveryId} is dead after {Attempts} attempts: {Error}", delivery.Id, delivery.AttemptCount + 1, result.Error);
    }
}

/// <summary>Measures the queue and deletes old events.</summary>
public sealed class MaintenanceWorker(DeliveryQueue queue, ILogger<MaintenanceWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
        do
        {
            try
            {
                var (pending, oldest) = await queue.MeasureAsync(stop);
                Telemetry.SetQueue(pending, oldest);
                while (await queue.DeleteExpiredAsync(1000, stop) == 1000) { }
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                logger.LogError(e, "The maintenance failed. It runs again later.");
            }
        }
        while (await WaitAsync(timer, stop));
    }

    private static async Task<bool> WaitAsync(PeriodicTimer timer, CancellationToken stop)
    {
        try { return await timer.WaitForNextTickAsync(stop); }
        catch (OperationCanceledException) { return false; }
    }
}
