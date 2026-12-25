using System.Net;
using System.Net.Http.Json;
using Dapper;

namespace Hookline.Tests;

public class ApiTests
{
    [Fact]
    public async Task Requests_without_a_valid_key_are_refused()
    {
        await using var system = await TestSystem.StartAsync();
        var client = system.AnonymousClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/v1/endpoints")).StatusCode);
        client.DefaultRequestHeaders.Authorization = new("Bearer", "hk_wrong");
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/v1/endpoints")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync("/admin/tenants", new { name = "x" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health")).StatusCode);
    }

    [Fact]
    public async Task The_same_idempotency_key_makes_one_event_also_in_parallel()
    {
        await using var system = await TestSystem.StartAsync();
        var tenant = await system.CreateTenantAsync();
        await tenant.AddEndpointAsync("http://example.com/");

        var ids = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => tenant.SendEventAsync(key: "order-1")));

        Assert.Single(ids.Distinct());
        await using var db = await system.Db.OpenConnectionAsync();
        Assert.Equal(1, await db.ExecuteScalarAsync<int>("select count(*) from events"));
        Assert.Equal(1, await db.ExecuteScalarAsync<int>("select count(*) from deliveries"));
        Assert.Equal(HttpStatusCode.Conflict, (await tenant.PostEventAsync(payload: new { amount = 6 }, key: "order-1")).StatusCode);

        // The key belongs to one tenant. Another tenant can use the same text.
        var other = await system.CreateTenantAsync();
        Assert.NotEqual(ids[0], await other.SendEventAsync(key: "order-1"));
    }

    [Fact]
    public async Task An_event_goes_only_to_enabled_endpoints_with_its_type()
    {
        await using var system = await TestSystem.StartAsync();
        var tenant = await system.CreateTenantAsync();
        var (typed, _) = await tenant.AddEndpointAsync("http://example.com/typed", ["order.paid"]);
        var (all, _) = await tenant.AddEndpointAsync("http://example.com/all", ["*", "order.paid"]);
        await tenant.AddEndpointAsync("http://example.com/other", ["order.sent"]);
        var (off, _) = await tenant.AddEndpointAsync("http://example.com/off");
        await tenant.Client.PatchAsJsonAsync($"/v1/endpoints/{off}", new { enabled = false });

        var id = await tenant.SendEventAsync("order.paid");

        var targets = (await tenant.GetAsync($"/v1/events/{id}")).GetProperty("deliveries").EnumerateArray()
            .Select(d => d.GetProperty("endpointId").GetGuid());
        Assert.Equal(new[] { typed, all }.Order(), targets.Order());
    }

    [Fact]
    public async Task A_tenant_cannot_reach_the_data_of_another_tenant()
    {
        await using var system = await TestSystem.StartAsync();
        var owner = await system.CreateTenantAsync();
        var (endpoint, _) = await owner.AddEndpointAsync("http://example.com/");
        var eventId = await owner.SendEventAsync();
        var delivery = (await owner.DeliveryAsync(eventId)).GetProperty("id").GetGuid();

        var other = (await system.CreateTenantAsync());
        var range = new { from = DateTime.UtcNow.AddHours(-1), to = DateTime.UtcNow.AddHours(1) };
        HttpResponseMessage[] responses =
        [
            await other.Client.GetAsync($"/v1/events/{eventId}"),
            await other.Client.PatchAsJsonAsync($"/v1/endpoints/{endpoint}", new { url = "http://evil.example/" }),
            await other.Client.PostAsJsonAsync($"/v1/endpoints/{endpoint}/rotate-secret", new { }),
            await other.Client.PostAsJsonAsync($"/v1/endpoints/{endpoint}/replay", range),
            await other.Client.PostAsync($"/v1/deliveries/{delivery}/replay", null),
        ];
        Assert.All(responses, r => Assert.Equal(HttpStatusCode.NotFound, r.StatusCode));
        Assert.Empty((await other.GetAsync("/v1/endpoints")).EnumerateArray());
        Assert.Empty((await other.GetAsync("/v1/deliveries")).EnumerateArray());
    }

    [Fact]
    public async Task Bad_input_is_refused()
    {
        await using var system = await TestSystem.StartAsync();
        var client = (await system.CreateTenantAsync()).Client;
        (string Path, object Body)[] bad =
        [
            ("/v1/events", new { type = "bad type", payload = 1 }),
            ("/v1/events", new { type = "ok" }),
            ("/v1/endpoints", new { }),
            ("/v1/endpoints", new { url = "http://10.0.0.1/" }),
            ("/v1/endpoints", new { url = "http://example.com/", maxConcurrency = 0 }),
            ("/v1/endpoints", new { url = "http://example.com/\0" }),
            ("/v1/endpoints", new { url = "http://example.com/" + new string('a', 2000) }),
            ("/v1/endpoints", new { url = "http://example.com/", description = "a\0" }),
            ("/v1/endpoints", new { url = "http://example.com/", description = new string('a', 201) }),
            ("/v1/endpoints", new { url = "http://example.com/", eventTypes = Array.Empty<string>() }),
        ];
        foreach (var (path, body) in bad)
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(path, body)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/v1/deliveries?status=x")).StatusCode);
    }

    [Fact]
    public async Task Bytes_that_are_not_UTF8_and_bad_tenant_names_are_refused()
    {
        await using var system = await TestSystem.StartAsync();
        var client = (await system.CreateTenantAsync()).Client;
        var body = new ByteArrayContent([.. "{\"type\":\"a\",\"payload\":\""u8, 0xff, 0xfe, .. "\"}"u8]);
        body.Headers.ContentType = new("application/json");
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsync("/v1/events", body)).StatusCode);

        foreach (var name in new[] { "", "a\0", new string('a', 201) })
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/admin/tenants") { Content = JsonContent.Create(new { name }) };
            request.Headers.Add("X-Admin-Key", TestSystem.AdminKey);
            Assert.Equal(HttpStatusCode.BadRequest, (await client.SendAsync(request)).StatusCode);
        }
    }

    [Fact]
    public async Task Spaces_around_a_URL_are_removed()
    {
        await using var system = await TestSystem.StartAsync();
        var tenant = await system.CreateTenantAsync();
        var (id, _) = await tenant.AddEndpointAsync("  http://example.com/a ");
        Assert.Equal("http://example.com/a", (await tenant.GetAsync("/v1/endpoints"))[0].GetProperty("url").GetString());
        var changed = await TestTenant.ReadAsync(await tenant.Client.PatchAsJsonAsync($"/v1/endpoints/{id}", new { url = " http://example.com/b" }));
        Assert.Equal("http://example.com/b", changed.GetProperty("url").GetString());
    }

    [Fact]
    public async Task Answers_have_security_headers()
    {
        await using var system = await TestSystem.StartAsync();
        var tenant = await system.CreateTenantAsync();
        var answer = await tenant.Client.GetAsync("/v1/endpoints");
        Assert.Contains("frame-ancestors 'none'", answer.Headers.GetValues("Content-Security-Policy").Single());
        Assert.Equal("nosniff", answer.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.True(answer.Headers.CacheControl!.NoStore);
    }

    [Fact]
    public async Task Without_a_free_connection_the_API_answers_503()
    {
        await using var system = await TestSystem.StartAsync(("ConnectionOptions", "Maximum Pool Size=1;Timeout=1"));
        var tenant = await system.CreateTenantAsync();
        await using var db = await system.Db.OpenConnectionAsync();
        await using var tx = await db.BeginTransactionAsync();
        await db.ExecuteAsync("lock table events", transaction: tx);
        // The first request waits for the lock and holds the only connection of the API.
        var first = tenant.PostEventAsync();
        await Wait.ForAsync(async () => await db.ExecuteScalarAsync<bool>("select exists (select 1 from pg_locks where not granted)", transaction: tx), () => "No request waits.");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await tenant.PostEventAsync()).StatusCode);
        await tx.RollbackAsync();
        Assert.Equal(HttpStatusCode.Accepted, (await first).StatusCode);
    }

    [Fact]
    public async Task A_key_whose_event_is_deleted_at_the_same_moment_is_accepted()
    {
        await using var system = await TestSystem.StartAsync();
        var tenant = await system.CreateTenantAsync();
        await using var db = await system.Db.OpenConnectionAsync();
        using var end = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var requests = Enumerable.Range(0, 8).Select(async _ =>
        {
            while (!end.IsCancellationRequested) Assert.Equal(HttpStatusCode.Accepted, (await tenant.PostEventAsync(key: "same")).StatusCode);
        }).ToList();
        while (!end.IsCancellationRequested) await db.ExecuteAsync("delete from events");
        await Task.WhenAll(requests);
    }

    [Fact]
    public async Task A_replay_needs_a_start_but_no_end()
    {
        await using var system = await TestSystem.StartAsync();
        var tenant = await system.CreateTenantAsync();
        var (id, _) = await tenant.AddEndpointAsync("http://example.com/");
        await tenant.SendEventAsync();
        await using var db = await system.Db.OpenConnectionAsync();
        await db.ExecuteAsync("update deliveries set status = 'dead', completed_at = now()");
        var path = $"/v1/endpoints/{id}/replay";
        Assert.Equal(HttpStatusCode.BadRequest, (await tenant.Client.PostAsJsonAsync(path, new { })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await tenant.Client.PostAsJsonAsync(path, new { from = "2020-01-02T00:00:00Z", to = "2020-01-01T00:00:00Z" })).StatusCode);
        var replay = await TestTenant.ReadAsync(await tenant.Client.PostAsJsonAsync(path, new { from = "2020-01-01T00:00:00Z" }));
        Assert.Equal(1, replay.GetProperty("count").GetInt32());
    }

    [Fact]
    public async Task Health_shows_that_the_database_is_missing()
    {
        await using var system = await TestSystem.StartAsync();
        var client = system.AnonymousClient();
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health")).StatusCode);
        await TestServer.DropDatabaseAsync(system.Settings["Hookline:ConnectionString"]!);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.GetAsync("/health")).StatusCode);
    }

    [Fact]
    public async Task Deliveries_come_in_pages_without_a_gap()
    {
        await using var system = await TestSystem.StartAsync();
        var tenant = await system.CreateTenantAsync();
        await tenant.AddEndpointAsync("http://example.com/");
        for (var i = 0; i < 5; i++) await tenant.SendEventAsync();

        var seen = new List<string>();
        for (var before = ""; ;)
        {
            var page = (await tenant.GetAsync($"/v1/deliveries?limit=2{before}")).EnumerateArray().Select(d => d.GetProperty("id").GetString()!).ToList();
            if (page.Count == 0) break;
            seen.AddRange(page);
            before = "&before=" + page[^1];
        }
        Assert.Equal(5, seen.Distinct().Count());
        Assert.Equal(5, seen.Count);
    }
}
