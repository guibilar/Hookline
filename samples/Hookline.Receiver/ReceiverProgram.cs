using System.Collections.Concurrent;
using Hookline.Core.Security;

namespace Hookline.Receiver;

/// <summary>
/// A sample receiver. It verifies the signature and removes duplicates by the event id.
/// Settings: <c>WEBHOOK_SECRET</c>. For demos: <c>/hook?fail=0.3</c> fails 30% of the requests, <c>/hook?delay=15000</c> is slow.
/// </summary>
public static class ReceiverProgram
{
    public static Task Main(string[] args) => Build(args).RunAsync();

    public static WebApplication Build(string[] args)
    {
        var app = WebApplication.CreateBuilder(args).Build();
        var seen = new ConcurrentDictionary<string, bool>();

        app.MapPost("/hook", async (HttpRequest request, IConfiguration configuration, ILogger<WebApplication> logger, double fail = 0, int delay = 0) =>
        {
            // Read the exact text: the signature covers the bytes, not the parsed JSON.
            using var reader = new StreamReader(request.Body);
            var body = await reader.ReadToEndAsync();
            var id = request.Headers[WebhookSignature.IdHeader].ToString();

            if (configuration["WEBHOOK_SECRET"] is { Length: > 0 } secret &&
                !WebhookSignature.Verify(secret, id, request.Headers[WebhookSignature.TimestampHeader],
                    request.Headers[WebhookSignature.SignatureHeader], body, DateTimeOffset.UtcNow))
                return Results.Unauthorized();

            if (delay > 0) await Task.Delay(delay, request.HttpContext.RequestAborted);
            if (Random.Shared.NextDouble() < fail) return Results.StatusCode(503);

            // Delivery is at least once, so the same event can arrive again. Only the first one has an effect.
            if (!seen.TryAdd(id, true)) return Results.Ok("duplicate");
            logger.LogInformation("Event {Id}: {Body}", id, body);
            return Results.Ok("ok");
        });
        return app;
    }
}
