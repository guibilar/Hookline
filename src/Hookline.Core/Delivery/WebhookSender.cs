using System.Diagnostics;
using System.Globalization;
using System.Net.Sockets;
using System.Text;
using Hookline.Core.Security;
using Microsoft.Extensions.Options;

namespace Hookline.Core.Delivery;

/// <summary>Sends one signed request. It never throws for a problem of the receiver: the result has the error.</summary>
public sealed class WebhookSender : IDisposable
{
    public const string UnreadableSecret = "secret_unreadable";
    private const int MaxResponseBytes = 1024;
    private readonly HttpClient _client;
    private readonly TimeSpan _timeout;

    public WebhookSender(AddressGuard guard, IOptions<HooklineOptions> options)
    {
        _timeout = options.Value.RequestTimeout;
        _client = new HttpClient(new SocketsHttpHandler
        {
            // A redirect or a proxy can lead around the address check.
            AllowAutoRedirect = false,
            UseProxy = false,
            UseCookies = false,
            // The trace ids of this system are not for the receivers.
            ActivityHeadersPropagator = null,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            ConnectCallback = (context, ct) => guard.ConnectAsync(context.DnsEndPoint, ct),
        })
        { Timeout = Timeout.InfiniteTimeSpan };
    }

    public async Task<AttemptResult> SendAsync(ClaimedDelivery delivery)
    {
        var startedAt = DateTime.UtcNow;
        if (delivery.Secrets.Count == 0) return new AttemptResult(startedAt, 0, null, UnreadableSecret, null);
        var clock = Stopwatch.StartNew();
        int? statusCode = null;
        string? error = null, responseBody = null;
        // The timeout includes the response body, so a receiver cannot hold a place with a slow answer.
        using var timeout = new CancellationTokenSource(_timeout);
        try
        {
            var id = delivery.EventId.ToString();
            var timestamp = new DateTimeOffset(startedAt).ToUnixTimeSeconds();
            using var request = new HttpRequestMessage(HttpMethod.Post, delivery.Url);
            request.Content = new StringContent(delivery.Body, Encoding.UTF8, "application/json");
            request.Headers.TryAddWithoutValidation("user-agent", "Hookline/1.0");
            request.Headers.TryAddWithoutValidation(WebhookSignature.IdHeader, id);
            request.Headers.TryAddWithoutValidation(WebhookSignature.TimestampHeader, timestamp.ToString(CultureInfo.InvariantCulture));
            request.Headers.TryAddWithoutValidation(WebhookSignature.SignatureHeader,
                WebhookSignature.Sign(delivery.Secrets, id, timestamp, delivery.Body));

            using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            statusCode = (int)response.StatusCode;
            if (!response.IsSuccessStatusCode) error = "http_status";
            responseBody = await ReadStartAsync(response, timeout.Token);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            error = "timeout";
        }
        catch (Exception e)
        {
            error = Find<BlockedAddressException>(e) is not null ? "blocked_address"
                : Find<SocketException>(e) is { } socket ? $"connection: {socket.SocketErrorCode}"
                : e is HttpRequestException http ? $"http: {http.HttpRequestError}"
                : e.GetType().Name;
        }
        return new AttemptResult(startedAt, (int)clock.ElapsedMilliseconds, statusCode, error, responseBody);
    }

    private static async Task<string?> ReadStartAsync(HttpResponseMessage response, CancellationToken ct)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        var buffer = new byte[MaxResponseBytes];
        var length = await stream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, ct);
        if (length == 0) return null;
        // The limit can cut a character in two. Without a flush, the decoder leaves the first part of it out.
        var text = new char[length];
        var count = Encoding.UTF8.GetDecoder().GetChars(buffer, 0, length, text, 0, flush: length < buffer.Length);
        // PostgreSQL text cannot contain the character 0.
        return new string(text, 0, count).Replace("\0", "");
    }

    private static T? Find<T>(Exception? e) where T : Exception
    {
        for (; e is not null; e = e.InnerException)
            if (e is T found) return found;
        return null;
    }

    public void Dispose() => _client.Dispose();
}
