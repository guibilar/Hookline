using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using Hookline.Core.Security;
using Hookline.Worker;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Testcontainers.PostgreSql;

namespace Hookline.Tests;

/// <summary>One PostgreSQL server for the run: HOOKLINE_TEST_DB if it is set, or a container.</summary>
public static class TestServer
{
    private static readonly Lazy<Task<string>> Server = new(async () =>
    {
        if (Environment.GetEnvironmentVariable("HOOKLINE_TEST_DB") is { Length: > 0 } configured) return configured;
        var container = new PostgreSqlBuilder("postgres:17-alpine").Build();
        await container.StartAsync();
        return container.GetConnectionString();
    });

    public static async Task<string> CreateDatabaseAsync()
    {
        var builder = new NpgsqlConnectionStringBuilder(await Server.Value);
        var name = "hookline_test_" + Guid.NewGuid().ToString("N");
        await using (var c = new NpgsqlConnection(builder.ConnectionString)) await c.ExecuteAsync($"create database {name}");
        builder.Database = name;
        builder.MaxPoolSize = 20;
        return builder.ConnectionString;
    }

    public static async Task DropDatabaseAsync(string connectionString)
    {
        var builder = new NpgsqlConnectionStringBuilder(connectionString);
        var name = builder.Database;
        await using var c = new NpgsqlConnection(await Server.Value);
        await c.ExecuteAsync($"drop database if exists {name} with (force)");
    }
}

public sealed record Received(string Id, string Timestamp, string Signature, string Body, IReadOnlyList<string> HeaderNames);

/// <summary>A local HTTP receiver. The handler decides the answer.</summary>
public sealed class TestReceiver : IAsyncDisposable
{
    private readonly WebApplication _app;
    public ConcurrentQueue<Received> Requests { get; } = new();
    public Func<Received, HttpContext, Task> Handler { get; set; } = (_, _) => Task.CompletedTask;
    public string Url => _app.Urls.Single() + "/hook";

    private TestReceiver()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        _app = builder.Build();
        _app.MapPost("/hook", async (HttpContext http) =>
        {
            using var reader = new StreamReader(http.Request.Body);
            var received = new Received(http.Request.Headers[WebhookSignature.IdHeader].ToString(),
                http.Request.Headers[WebhookSignature.TimestampHeader].ToString(),
                http.Request.Headers[WebhookSignature.SignatureHeader].ToString(), await reader.ReadToEndAsync(),
                http.Request.Headers.Keys.ToList());
            Requests.Enqueue(received);
            await Handler(received, http);
        });
    }

    public static async Task<TestReceiver> StartAsync(int? status = null)
    {
        var receiver = new TestReceiver();
        if (status is { } code) receiver.Handler = (_, http) => { http.Response.StatusCode = code; return Task.CompletedTask; };
        await receiver._app.StartAsync();
        return receiver;
    }

    public async ValueTask DisposeAsync()
    {
        using var now = new CancellationTokenSource(0);
        await _app.StopAsync(now.Token);
        await _app.DisposeAsync();
    }
}

/// <summary>An API and its workers on a database of their own.</summary>
public sealed class TestSystem : IAsyncDisposable
{
    public const string AdminKey = "test-admin-key";
    private readonly List<IHost> _workers = [];
    private readonly WebApplicationFactory<Hookline.Api.Program> _factory;
    public Dictionary<string, string?> Settings { get; }
    public NpgsqlDataSource Db { get; }

    private TestSystem(Dictionary<string, string?> settings)
    {
        Settings = settings;
        Db = NpgsqlDataSource.Create(settings["Hookline:ConnectionString"]!);
        _factory = new WebApplicationFactory<Hookline.Api.Program>().WithWebHostBuilder(b =>
        {
            foreach (var (key, value) in settings) b.UseSetting(key, value);
            b.ConfigureLogging(l => l.ClearProviders());
        });
    }

    public static async Task<TestSystem> StartAsync(params (string Key, string Value)[] overrides)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Hookline:ConnectionString"] = await TestServer.CreateDatabaseAsync(),
            ["Hookline:MasterKey"] = Convert.ToBase64String(new byte[32]),
            ["Hookline:AdminKey"] = AdminKey,
            ["Hookline:RequireHttps"] = "false",
            ["Hookline:AllowedPrivateHosts:0"] = "127.0.0.1",
            ["Hookline:PollInterval"] = "00:00:00.050",
            ["Hookline:RequestTimeout"] = "00:00:01",
            ["Hookline:Lease"] = "00:00:02",
            ["Hookline:BackoffBase"] = "00:00:00.050",
            ["Hookline:MaxAttempts"] = "3",
            ["Hookline:CircuitThreshold"] = "1000",
        };
        foreach (var (key, value) in overrides)
        {
            if (key == "ConnectionOptions") settings["Hookline:ConnectionString"] += ";" + value;
            else settings["Hookline:" + key] = value;
        }
        return new TestSystem(settings);
    }

    public async Task<TestTenant> CreateTenantAsync()
    {
        var client = _factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/admin/tenants") { Content = JsonContent.Create(new { name = "test" }) };
        request.Headers.Add("X-Admin-Key", AdminKey);
        var tenant = await TestTenant.ReadAsync(await client.SendAsync(request));
        client.DefaultRequestHeaders.Authorization = new("Bearer", tenant.GetProperty("apiKey").GetString());
        return new TestTenant(client);
    }

    public HttpClient AnonymousClient() => _factory.CreateClient();

    public async Task<IHost> StartWorkerAsync(IHostResolver? resolver = null)
    {
        var host = WorkerProgram.Build([], b =>
        {
            b.Logging.ClearProviders();
            b.Configuration.AddInMemoryCollection(Settings);
            if (resolver is not null) b.Services.AddSingleton(resolver);
        });
        _workers.Add(host);
        await host.StartAsync();
        return host;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var worker in _workers)
        {
            await worker.StopAsync();
            worker.Dispose();
        }
        await _factory.DisposeAsync();
        await Db.DisposeAsync();
        await TestServer.DropDatabaseAsync(Settings["Hookline:ConnectionString"]!);
    }
}

public sealed class TestTenant(HttpClient client)
{
    public HttpClient Client => client;

    public static async Task<JsonElement> ReadAsync(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode}: {text}");
        return JsonDocument.Parse(text).RootElement;
    }

    public async Task<(Guid Id, string Secret)> AddEndpointAsync(string url, string[]? eventTypes = null, int? maxConcurrency = null)
    {
        var json = await ReadAsync(await client.PostAsJsonAsync("/v1/endpoints", new { url, eventTypes, maxConcurrency }));
        return (json.GetProperty("endpoint").GetProperty("id").GetGuid(), json.GetProperty("secret").GetString()!);
    }

    public async Task<HttpResponseMessage> PostEventAsync(string type = "order.paid", object? payload = null, string? key = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/events") { Content = JsonContent.Create(new { type, payload = payload ?? new { amount = 5 } }) };
        if (key is not null) request.Headers.Add("Idempotency-Key", key);
        return await client.SendAsync(request);
    }

    public async Task<Guid> SendEventAsync(string type = "order.paid", object? payload = null, string? key = null) =>
        (await ReadAsync(await PostEventAsync(type, payload, key))).GetProperty("id").GetGuid();

    public async Task<JsonElement> GetAsync(string path) => await ReadAsync(await client.GetAsync(path));

    public async Task<JsonElement> DeliveryAsync(Guid eventId) =>
        (await GetAsync($"/v1/events/{eventId}")).GetProperty("deliveries").EnumerateArray().Single();

    public async Task<JsonElement> WaitForStatusAsync(Guid eventId, string status, int seconds = 15)
    {
        JsonElement last = default;
        await Wait.ForAsync(async () => (last = await DeliveryAsync(eventId)).GetProperty("status").GetString() == status,
            () => $"The delivery is not {status}: {last}", seconds);
        return last;
    }
}

public static class Wait
{
    public static async Task ForAsync(Func<Task<bool>> condition, Func<string> message, int seconds = 15)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (!await condition())
        {
            if (DateTime.UtcNow > deadline) Assert.Fail(message());
            await Task.Delay(25);
        }
    }

    public static Task ForAsync(Func<bool> condition, Func<string> message, int seconds = 15) =>
        ForAsync(() => Task.FromResult(condition()), message, seconds);
}
