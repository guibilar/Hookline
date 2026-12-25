using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using Dapper;
using Hookline.Core;
using Hookline.Core.Delivery;
using Hookline.Core.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Hookline.Tests;

public class DeliveryTests
{
    [Fact]
    public async Task One_event_reaches_two_endpoints_with_valid_signatures()
    {
        await using var system = await TestSystem.StartAsync();
        await using var first = await TestReceiver.StartAsync();
        await using var second = await TestReceiver.StartAsync();
        var tenant = await system.CreateTenantAsync();
        var (_, firstSecret) = await tenant.AddEndpointAsync(first.Url);
        var (_, secondSecret) = await tenant.AddEndpointAsync(second.Url);
        await system.StartWorkerAsync();

        var id = await tenant.SendEventAsync(payload: new { name = "Zoë" });
        await Wait.ForAsync(() => first.Requests.Count == 1 && second.Requests.Count == 1, () => "The event did not arrive.");

        foreach (var (receiver, secret) in new[] { (first, firstSecret), (second, secondSecret) })
        {
            var r = receiver.Requests.Single();
            Assert.Equal(id.ToString(), r.Id);
            Assert.True(WebhookSignature.Verify(secret, r.Id, r.Timestamp, r.Signature, r.Body, DateTimeOffset.UtcNow));
            Assert.Contains("\"type\":\"order.paid\"", r.Body);
            Assert.DoesNotContain("traceparent", r.HeaderNames, StringComparer.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task A_failed_delivery_is_tried_again_with_the_same_id_and_body()
    {
        await using var system = await TestSystem.StartAsync();
        await using var receiver = await TestReceiver.StartAsync();
        receiver.Handler = (_, http) => { http.Response.StatusCode = receiver.Requests.Count < 3 ? 500 : 200; return Task.CompletedTask; };
        var tenant = await system.CreateTenantAsync();
        await tenant.AddEndpointAsync(receiver.Url);
        await system.StartWorkerAsync();

        var id = await tenant.SendEventAsync();
        var delivery = await tenant.WaitForStatusAsync(id, "succeeded");

        Assert.Equal(3, delivery.GetProperty("attemptCount").GetInt32());
        Assert.Single(receiver.Requests.Select(r => (r.Id, r.Body)).Distinct());
        var attempts = (await tenant.GetAsync($"/v1/events/{id}")).GetProperty("attempts").EnumerateArray();
        Assert.Equal([500, 500, 200], attempts.Select(a => a.GetProperty("statusCode").GetInt32()));
    }

    [Fact]
    public async Task A_delivery_dies_after_the_last_attempt_and_a_replay_sends_it_again()
    {
        await using var system = await TestSystem.StartAsync();
        await using var receiver = await TestReceiver.StartAsync(500);
        var tenant = await system.CreateTenantAsync();
        var (endpoint, _) = await tenant.AddEndpointAsync(receiver.Url);
        await system.StartWorkerAsync();

        var ids = new[] { await tenant.SendEventAsync(), await tenant.SendEventAsync() };
        foreach (var id in ids) await tenant.WaitForStatusAsync(id, "dead");
        Assert.Equal(6, receiver.Requests.Count);
        Assert.Equal(2, (await tenant.GetAsync("/v1/endpoints"))[0].GetProperty("deadCount").GetInt32());

        receiver.Handler = (_, _) => Task.CompletedTask;
        var one = (await tenant.DeliveryAsync(ids[0])).GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.Accepted, (await tenant.Client.PostAsync($"/v1/deliveries/{one}/replay", null)).StatusCode);
        await tenant.WaitForStatusAsync(ids[0], "succeeded");

        // The range replay takes only the dead one.
        var range = await TestTenant.ReadAsync(await tenant.Client.PostAsJsonAsync($"/v1/endpoints/{endpoint}/replay",
            new { from = DateTime.UtcNow.AddHours(-1), to = DateTime.UtcNow.AddHours(1) }));
        Assert.Equal(1, range.GetProperty("count").GetInt32());
        await tenant.WaitForStatusAsync(ids[1], "succeeded");
    }

    [Fact]
    public async Task After_a_rotation_both_secrets_are_valid_and_without_overlap_only_the_new_one()
    {
        await using var system = await TestSystem.StartAsync();
        await using var receiver = await TestReceiver.StartAsync();
        var tenant = await system.CreateTenantAsync();
        var (endpoint, old) = await tenant.AddEndpointAsync(receiver.Url);
        await system.StartWorkerAsync();

        async Task<(string Secret, Received Request)> RotateAndSendAsync(double hours)
        {
            var secret = (await TestTenant.ReadAsync(await tenant.Client.PostAsJsonAsync(
                $"/v1/endpoints/{endpoint}/rotate-secret", new { overlapHours = hours }))).GetProperty("secret").GetString()!;
            var id = await tenant.SendEventAsync();
            await tenant.WaitForStatusAsync(id, "succeeded");
            return (secret, receiver.Requests.Single(r => r.Id == id.ToString()));
        }
        static bool Valid(string secret, Received r) =>
            WebhookSignature.Verify(secret, r.Id, r.Timestamp, r.Signature, r.Body, DateTimeOffset.UtcNow);

        var second = await RotateAndSendAsync(1);
        Assert.True(Valid(old, second.Request) && Valid(second.Secret, second.Request));
        // A second rotation in the overlap time does not stop the first secret.
        var third = await RotateAndSendAsync(1);
        Assert.True(Valid(old, third.Request) && Valid(second.Secret, third.Request) && Valid(third.Secret, third.Request));
        var last = await RotateAndSendAsync(0);
        Assert.True(Valid(last.Secret, last.Request));
        Assert.False(Valid(old, last.Request) || Valid(second.Secret, last.Request) || Valid(third.Secret, last.Request));
    }

    [Fact]
    public async Task A_redirect_is_not_followed()
    {
        await using var system = await TestSystem.StartAsync();
        await using var target = await TestReceiver.StartAsync();
        await using var receiver = await TestReceiver.StartAsync();
        receiver.Handler = (_, http) => { http.Response.Redirect(target.Url, permanent: false); http.Response.StatusCode = 307; return Task.CompletedTask; };
        var tenant = await system.CreateTenantAsync();
        await tenant.AddEndpointAsync(receiver.Url);
        await system.StartWorkerAsync();

        var delivery = await tenant.WaitForStatusAsync(await tenant.SendEventAsync(), "dead");
        Assert.Equal(307, delivery.GetProperty("lastStatusCode").GetInt32());
        Assert.Empty(target.Requests);
    }

    [Fact]
    public async Task A_name_that_changes_to_a_private_address_is_blocked()
    {
        await using var system = await TestSystem.StartAsync();
        await using var receiver = await TestReceiver.StartAsync();
        var port = new Uri(receiver.Url).Port;
        var tenant = await system.CreateTenantAsync();
        // The name passes the check of the API. Later, the DNS answers with a private address.
        await tenant.AddEndpointAsync($"http://rebind.example:{port}/hook");
        await system.StartWorkerAsync(new FixedResolver(IPAddress.Loopback));

        var delivery = await tenant.WaitForStatusAsync(await tenant.SendEventAsync(), "dead");
        Assert.Equal("blocked_address", delivery.GetProperty("lastError").GetString());
        Assert.Empty(receiver.Requests);
    }

    [Fact]
    public async Task A_result_after_the_lease_does_not_change_the_delivery()
    {
        await using var system = await TestSystem.StartAsync();
        var tenant = await system.CreateTenantAsync();
        await tenant.AddEndpointAsync("http://example.com/");
        var id = await tenant.SendEventAsync();
        // No worker runs here. The test is both workers.
        using var host = Hookline.Worker.WorkerProgram.Build([], b =>
            Microsoft.Extensions.Configuration.MemoryConfigurationBuilderExtensions.AddInMemoryCollection(b.Configuration, system.Settings));
        var queue = host.Services.GetRequiredService<DeliveryQueue>();

        var slow = Assert.Single(await queue.ClaimAsync(10, new Dictionary<Guid, int>(), default));
        Assert.Empty(await queue.ClaimAsync(10, new Dictionary<Guid, int>(), default));
        await using (var db = await system.Db.OpenConnectionAsync())
            await db.ExecuteAsync("update deliveries set next_attempt_at = now() - interval '1 second'");
        var next = Assert.Single(await queue.ClaimAsync(10, new Dictionary<Guid, int>(), default));

        var failure = new AttemptResult(DateTime.UtcNow, 1, 500, "http_status", null);
        Assert.Equal("succeeded", await queue.CompleteAsync(next, new AttemptResult(DateTime.UtcNow, 1, 200, null, null), default));
        Assert.Null(await queue.CompleteAsync(slow, failure, default));
        Assert.Equal("succeeded", (await tenant.DeliveryAsync(id)).GetProperty("status").GetString());
    }

    [Fact]
    public async Task One_trace_has_the_intake_and_every_attempt()
    {
        var spans = new ConcurrentQueue<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = s => s.Name is Telemetry.Name or "Microsoft.AspNetCore",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = spans.Enqueue,
        };
        ActivitySource.AddActivityListener(listener);
        await using var system = await TestSystem.StartAsync();
        await using var receiver = await TestReceiver.StartAsync(500);
        var tenant = await system.CreateTenantAsync();
        await tenant.AddEndpointAsync(receiver.Url);
        await system.StartWorkerAsync();

        var id = await tenant.SendEventAsync();
        await tenant.WaitForStatusAsync(id, "dead");

        var trace = (await tenant.GetAsync($"/v1/events/{id}")).GetProperty("traceId").GetString();
        await Wait.ForAsync(() => spans.Count(s => s.TraceId.ToString() == trace && s.OperationName == "webhook.deliver") == 3,
            () => "The trace does not have three attempts.");
        Assert.Contains(spans, s => s.TraceId.ToString() == trace && s.Kind == ActivityKind.Server);
    }

    [Fact]
    public async Task Old_events_are_deleted_but_pending_work_is_kept()
    {
        await using var system = await TestSystem.StartAsync();
        var tenant = await system.CreateTenantAsync();
        await tenant.AddEndpointAsync("http://example.com/");
        var (done, pending, recent) = (await tenant.SendEventAsync(), await tenant.SendEventAsync(), await tenant.SendEventAsync());
        await using var db = await system.Db.OpenConnectionAsync();
        await db.ExecuteAsync("""
            update deliveries set status = 'succeeded', completed_at = now() where event_id <> @pending;
            update events set created_at = now() - interval '31 days' where id <> @recent;
            """, new { pending, recent });

        using var host = Hookline.Worker.WorkerProgram.Build([], b =>
            Microsoft.Extensions.Configuration.MemoryConfigurationBuilderExtensions.AddInMemoryCollection(b.Configuration, system.Settings));
        Assert.Equal(1, await host.Services.GetRequiredService<DeliveryQueue>().DeleteExpiredAsync(100, default));
        Assert.Equal(HttpStatusCode.NotFound, (await tenant.Client.GetAsync($"/v1/events/{done}")).StatusCode);
        await tenant.DeliveryAsync(pending);
        await tenant.DeliveryAsync(recent);
    }

    [Fact]
    public async Task Old_events_of_a_disabled_endpoint_are_deleted()
    {
        await using var system = await TestSystem.StartAsync();
        var tenant = await system.CreateTenantAsync();
        var (disabled, _) = await tenant.AddEndpointAsync("http://example.com/", ["a"]);
        await tenant.AddEndpointAsync("http://example.com/", ["b"]);
        var (first, second) = (await tenant.SendEventAsync("a"), await tenant.SendEventAsync("b"));
        await TestTenant.ReadAsync(await tenant.Client.PatchAsJsonAsync($"/v1/endpoints/{disabled}", new { enabled = false }));
        await using var db = await system.Db.OpenConnectionAsync();
        await db.ExecuteAsync("update events set created_at = now() - interval '31 days'");

        using var host = Hookline.Worker.WorkerProgram.Build([], b =>
            Microsoft.Extensions.Configuration.MemoryConfigurationBuilderExtensions.AddInMemoryCollection(b.Configuration, system.Settings));
        Assert.Equal(1, await host.Services.GetRequiredService<DeliveryQueue>().DeleteExpiredAsync(100, default));
        Assert.Equal(HttpStatusCode.NotFound, (await tenant.Client.GetAsync($"/v1/events/{first}")).StatusCode);
        await tenant.DeliveryAsync(second);
    }

    [Fact]
    public async Task The_queue_age_is_only_for_work_that_a_worker_can_take()
    {
        await using var system = await TestSystem.StartAsync();
        var tenant = await system.CreateTenantAsync();
        await tenant.AddEndpointAsync("http://example.com/");
        await tenant.SendEventAsync();
        using var host = Hookline.Worker.WorkerProgram.Build([], b =>
            Microsoft.Extensions.Configuration.MemoryConfigurationBuilderExtensions.AddInMemoryCollection(b.Configuration, system.Settings));
        var queue = host.Services.GetRequiredService<DeliveryQueue>();
        await using var db = await system.Db.OpenConnectionAsync();
        async Task<bool> IsOldAsync(string endpoint)
        {
            await db.ExecuteAsync("update deliveries set next_attempt_at = now() - interval '1 hour'; update endpoints set " + endpoint);
            var (pending, oldest) = await queue.MeasureAsync(default);
            Assert.Equal(1, pending);
            return oldest > 3000;
        }

        Assert.True(await IsOldAsync("enabled = true"));
        Assert.False(await IsOldAsync("enabled = false"));
        Assert.False(await IsOldAsync("enabled = true, circuit_open_until = now() + interval '1 minute'"));
        Assert.True(await IsOldAsync("circuit_open_until = now() - interval '1 minute'"));
    }

    [Fact]
    public async Task A_large_backlog_is_fast_also_when_the_statistics_are_old()
    {
        await using var system = await TestSystem.StartAsync();
        var tenant = await system.CreateTenantAsync();
        var (endpoint, _) = await tenant.AddEndpointAsync("http://example.com/", maxConcurrency: 100);
        for (var i = 0; i < 20; i++) await tenant.AddEndpointAsync("http://example.com/idle", ["other"]);
        await using var db = await system.Db.OpenConnectionAsync();
        // The statistics say that nothing is pending. Then a replay puts all deliveries in the queue.
        await db.ExecuteAsync("""
            alter table deliveries set (autovacuum_enabled = false);
            insert into events (id, tenant_id, type, body, request_hash, created_at)
            select gen_random_uuid(), tenant_id, 'a', '{}', '', now() - interval '40 days' from endpoints, generate_series(1, 150000) where id = @endpoint;
            insert into deliveries (id, tenant_id, event_id, endpoint_id, status, completed_at)
            select gen_random_uuid(), tenant_id, id, @endpoint, 'dead', now() from events;
            """, new { endpoint });
        await db.ExecuteAsync("vacuum analyze");
        await db.ExecuteAsync("""
            update deliveries set status = 'pending', next_attempt_at = now(), completed_at = null;
            insert into events (id, tenant_id, type, body, request_hash, created_at)
            select gen_random_uuid(), tenant_id, 'a', '{}', '', now() - interval '50 days' from endpoints, generate_series(1, 1000) where id = @endpoint;
            """, new { endpoint });
        using var host = Hookline.Worker.WorkerProgram.Build([], b =>
            Microsoft.Extensions.Configuration.MemoryConfigurationBuilderExtensions.AddInMemoryCollection(b.Configuration, system.Settings));
        var queue = host.Services.GetRequiredService<DeliveryQueue>();

        var clock = Stopwatch.StartNew();
        Assert.Equal(100, (await queue.ClaimAsync(200, new Dictionary<Guid, int>(), default)).Count);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(1), $"The claim took {clock.Elapsed}.");
        clock.Restart();
        Assert.Equal(1000, await queue.DeleteExpiredAsync(1000, default));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(1), $"The cleanup took {clock.Elapsed}.");
    }

    [Theory]
    [InlineData("Host=x", 30)]
    [InlineData("Host=x;Maximum Pool Size=100", 100)]
    [InlineData("Host=x;MaxPoolSize=7", 7)]
    public void The_connection_string_can_change_the_limit_of_connections(string connectionString, int limit)
    {
        using var host = Hookline.Worker.WorkerProgram.Build([], b =>
            Microsoft.Extensions.Configuration.MemoryConfigurationBuilderExtensions.AddInMemoryCollection(b.Configuration, new Dictionary<string, string?>
            {
                ["Hookline:ConnectionString"] = connectionString, ["Hookline:MasterKey"] = Convert.ToBase64String(new byte[32]),
            }));
        var used = host.Services.GetRequiredService<Npgsql.NpgsqlDataSource>().ConnectionString;
        Assert.Equal(limit, new Npgsql.NpgsqlConnectionStringBuilder(used).MaxPoolSize);
    }

    [Fact]
    public async Task A_long_answer_is_cut_between_two_characters()
    {
        await using var system = await TestSystem.StartAsync();
        await using var receiver = await TestReceiver.StartAsync();
        receiver.Handler = (_, http) => http.Response.WriteAsync("xx" + new string('€', 1000));
        var tenant = await system.CreateTenantAsync();
        await tenant.AddEndpointAsync(receiver.Url);
        await system.StartWorkerAsync();

        var id = await tenant.SendEventAsync();
        await tenant.WaitForStatusAsync(id, "succeeded");
        var body = (await tenant.GetAsync($"/v1/events/{id}")).GetProperty("attempts")[0].GetProperty("responseBody").GetString();
        // 2 + 340 * 3 = 1022 of the 1024 bytes.
        Assert.Equal("xx" + new string('€', 340), body);
    }

    private sealed class FixedResolver(IPAddress address) : IHostResolver
    {
        public Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct) => Task.FromResult(new[] { address });
    }
}

public class IsolationTests
{
    [Fact]
    public async Task An_endpoint_never_gets_more_parallel_requests_than_its_limit_with_two_workers()
    {
        await using var system = await TestSystem.StartAsync();
        await using var receiver = await TestReceiver.StartAsync();
        int now = 0, most = 0;
        receiver.Handler = async (_, _) =>
        {
            var current = Interlocked.Increment(ref now);
            InterlockedMax(ref most, current);
            await Task.Delay(20);
            Interlocked.Decrement(ref now);
        };
        var tenant = await system.CreateTenantAsync();
        await tenant.AddEndpointAsync(receiver.Url, maxConcurrency: 3);
        for (var i = 0; i < 60; i++) await tenant.SendEventAsync();
        await Task.WhenAll(system.StartWorkerAsync(), system.StartWorkerAsync());

        await Wait.ForAsync(() => receiver.Requests.Count >= 60, () => $"Only {receiver.Requests.Count} arrived.");
        Assert.Equal(60, receiver.Requests.Select(r => r.Id).Distinct().Count());
        Assert.InRange(most, 2, 3);
    }

    [Fact]
    public async Task A_slow_endpoint_does_not_delay_a_healthy_one()
    {
        await using var system = await TestSystem.StartAsync(("MaxParallel", "20"));
        await using var slow = await TestReceiver.StartAsync();
        await using var healthy = await TestReceiver.StartAsync();
        slow.Handler = (_, http) => Task.Delay(Timeout.Infinite, http.RequestAborted).ContinueWith(_ => { });
        var tenant = await system.CreateTenantAsync();
        await tenant.AddEndpointAsync(slow.Url, ["slow"], maxConcurrency: 5);
        await tenant.AddEndpointAsync(healthy.Url, ["healthy"]);
        for (var i = 0; i < 100; i++) await tenant.SendEventAsync("slow");
        await system.StartWorkerAsync();
        await Wait.ForAsync(() => slow.Requests.Count >= 5, () => "The slow endpoint got no requests.");

        // The queue holds 100 older deliveries, and each takes the full timeout of one second.
        var clock = Stopwatch.StartNew();
        for (var i = 0; i < 20; i++) await tenant.SendEventAsync("healthy");
        await Wait.ForAsync(() => healthy.Requests.Count == 20, () => "The healthy endpoint waits.", 5);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(3), $"It took {clock.Elapsed}.");
    }

    [Fact]
    public async Task A_tenant_with_many_slow_endpoints_does_not_delay_another_tenant()
    {
        await using var system = await TestSystem.StartAsync(("MaxParallel", "10"), ("RequestTimeout", "00:00:05"), ("Lease", "00:00:10"));
        await using var slow = await TestReceiver.StartAsync();
        await using var healthy = await TestReceiver.StartAsync();
        slow.Handler = (_, http) => Task.Delay(Timeout.Infinite, http.RequestAborted).ContinueWith(_ => { });
        var (first, second) = (await system.CreateTenantAsync(), await system.CreateTenantAsync());
        for (var i = 0; i < 5; i++) await first.AddEndpointAsync(slow.Url);
        await second.AddEndpointAsync(healthy.Url);
        for (var i = 0; i < 10; i++) await first.SendEventAsync();
        await system.StartWorkerAsync();
        await Wait.ForAsync(() => slow.Requests.Count >= 5, () => "The slow endpoints got no requests.");
        await Task.Delay(300);
        Assert.Equal(5, slow.Requests.Count);

        await second.SendEventAsync();
        await Wait.ForAsync(() => healthy.Requests.Count == 1, () => "The other tenant waits.", 2);
    }

    [Fact]
    public async Task A_secret_that_cannot_be_decrypted_fails_only_its_own_delivery()
    {
        await using var system = await TestSystem.StartAsync();
        await using var receiver = await TestReceiver.StartAsync();
        var (first, second) = (await system.CreateTenantAsync(), await system.CreateTenantAsync());
        var (broken, _) = await first.AddEndpointAsync(receiver.Url);
        await second.AddEndpointAsync(receiver.Url);
        await using (var db = await system.Db.OpenConnectionAsync())
            await db.ExecuteAsync("update endpoint_secrets set ciphertext = decode(repeat('00', 60), 'hex') where endpoint_id = @broken", new { broken });
        var (bad, good) = (await first.SendEventAsync(), await second.SendEventAsync());
        await system.StartWorkerAsync();

        await second.WaitForStatusAsync(good, "succeeded");
        Assert.Equal("secret_unreadable", (await first.WaitForStatusAsync(bad, "dead")).GetProperty("lastError").GetString());
        // Without a signature, nothing goes out.
        Assert.Equal(good.ToString(), Assert.Single(receiver.Requests).Id);

        // A new secret repairs the endpoint, also while the damaged one is still in its overlap time.
        var secret = (await TestTenant.ReadAsync(await first.Client.PostAsJsonAsync($"/v1/endpoints/{broken}/rotate-secret", new { })))
            .GetProperty("secret").GetString()!;
        var next = await first.SendEventAsync();
        await first.WaitForStatusAsync(next, "succeeded");
        var r = receiver.Requests.Single(r => r.Id == next.ToString());
        Assert.True(WebhookSignature.Verify(secret, r.Id, r.Timestamp, r.Signature, r.Body, DateTimeOffset.UtcNow));
    }

    [Theory]
    [InlineData(400, "closed")]
    [InlineData(413, "closed")]
    [InlineData(422, "closed")]
    [InlineData(404, "open")]
    public async Task An_event_that_the_endpoint_rejects_does_not_pause_the_endpoint(int status, string circuit)
    {
        await using var system = await TestSystem.StartAsync(("CircuitThreshold", "3"), ("CircuitCooldown", "00:01:00"));
        await using var receiver = await TestReceiver.StartAsync(status);
        var tenant = await system.CreateTenantAsync();
        await tenant.AddEndpointAsync(receiver.Url);
        await system.StartWorkerAsync();

        await tenant.WaitForStatusAsync(await tenant.SendEventAsync(), "dead");
        Assert.Equal(circuit, (await tenant.GetAsync("/v1/endpoints"))[0].GetProperty("circuit").GetString());
    }

    [Fact]
    public async Task A_failure_of_the_old_URL_does_not_pause_the_new_one()
    {
        await using var system = await TestSystem.StartAsync(("CircuitThreshold", "3"), ("CircuitCooldown", "00:01:00"), ("RequestTimeout", "00:00:05"), ("Lease", "00:00:10"));
        await using var old = await TestReceiver.StartAsync();
        await using var corrected = await TestReceiver.StartAsync();
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        old.Handler = async (_, http) => { await answer.Task; http.Response.StatusCode = 500; };
        var tenant = await system.CreateTenantAsync();
        var (endpoint, _) = await tenant.AddEndpointAsync(old.Url);
        var ids = new List<Guid>();
        for (var i = 0; i < 5; i++) ids.Add(await tenant.SendEventAsync());
        await system.StartWorkerAsync();
        await Wait.ForAsync(() => old.Requests.Count == 5, () => "The old URL got no requests.");

        await TestTenant.ReadAsync(await tenant.Client.PatchAsJsonAsync($"/v1/endpoints/{endpoint}", new { url = corrected.Url }));
        answer.SetResult();
        foreach (var id in ids) await tenant.WaitForStatusAsync(id, "succeeded");
        Assert.Equal(5, corrected.Requests.Count);
    }

    [Fact]
    public async Task A_paused_endpoint_that_rejects_the_test_event_works_again()
    {
        await using var system = await TestSystem.StartAsync(("CircuitThreshold", "2"), ("CircuitCooldown", "00:00:01"), ("MaxAttempts", "2"));
        await using var receiver = await TestReceiver.StartAsync(500);
        var tenant = await system.CreateTenantAsync();
        await tenant.AddEndpointAsync(receiver.Url);
        await system.StartWorkerAsync();
        await tenant.WaitForStatusAsync(await tenant.SendEventAsync(), "dead");
        Assert.Equal("open", (await tenant.GetAsync("/v1/endpoints"))[0].GetProperty("circuit").GetString());

        receiver.Handler = (_, http) => { http.Response.StatusCode = 422; return Task.CompletedTask; };
        await tenant.WaitForStatusAsync(await tenant.SendEventAsync(), "dead");
        var endpoint = (await tenant.GetAsync("/v1/endpoints"))[0];
        Assert.Equal(("closed", 0), (endpoint.GetProperty("circuit").GetString(), endpoint.GetProperty("consecutiveFailures").GetInt32()));
    }

    [Fact]
    public async Task The_circuit_opens_then_tests_with_one_request_and_closes()
    {
        await using var system = await TestSystem.StartAsync(("CircuitThreshold", "3"), ("CircuitCooldown", "00:00:01.5"), ("MaxAttempts", "20"));
        await using var receiver = await TestReceiver.StartAsync(500);
        var tenant = await system.CreateTenantAsync();
        await tenant.AddEndpointAsync(receiver.Url, maxConcurrency: 1);
        var ids = new List<Guid>();
        for (var i = 0; i < 5; i++) ids.Add(await tenant.SendEventAsync());
        await system.StartWorkerAsync();

        async Task<string?> CircuitAsync() => (await tenant.GetAsync("/v1/endpoints"))[0].GetProperty("circuit").GetString();
        await Wait.ForAsync(async () => await CircuitAsync() == "open", () => "The circuit did not open.");
        Assert.Equal(3, receiver.Requests.Count);
        await Task.Delay(700);
        Assert.Equal(3, receiver.Requests.Count);

        await Wait.ForAsync(() => receiver.Requests.Count == 4, () => "No test request came.");
        await Task.Delay(500);
        Assert.Equal(4, receiver.Requests.Count);

        receiver.Handler = (_, _) => Task.CompletedTask;
        foreach (var id in ids) await tenant.WaitForStatusAsync(id, "succeeded");
        Assert.Equal("closed", await CircuitAsync());
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int seen;
        while (value > (seen = Volatile.Read(ref target)) && Interlocked.CompareExchange(ref target, value, seen) != seen) { }
    }
}

public class CrashTests
{
    // The build folder of the worker itself: the test folder does not have all its DLLs.
    private static readonly string WorkerDll = Path.Combine(AppContext.BaseDirectory
        .Replace(Path.Combine("tests", "Hookline.Tests"), Path.Combine("src", "Hookline.Worker")), "Hookline.Worker.dll");

    [Fact]
    public async Task An_event_arrives_after_its_worker_is_killed_in_the_middle_of_the_delivery()
    {
        await using var system = await TestSystem.StartAsync();
        await using var receiver = await TestReceiver.StartAsync();
        var firstArrived = new TaskCompletionSource();
        receiver.Handler = async (_, http) =>
        {
            if (receiver.Requests.Count > 1) return;
            firstArrived.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, http.RequestAborted); } catch (OperationCanceledException) { }
        };
        var tenant = await system.CreateTenantAsync();
        await tenant.AddEndpointAsync(receiver.Url);
        var id = await tenant.SendEventAsync();

        // A real process, so that the kill is a real one: no cleanup code runs.
        var start = new ProcessStartInfo("dotnet", [WorkerDll])
        { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var (key, value) in system.Settings) start.Environment[key.Replace(":", "__")] = value;
        // A long timeout: the request is still open when the kill comes.
        start.Environment["Hookline__RequestTimeout"] = "00:00:20";
        start.Environment["Hookline__Lease"] = "00:00:40";
        using (var worker = Process.Start(start)!)
        {
            worker.OutputDataReceived += (_, _) => { };
            worker.BeginOutputReadLine();
            worker.BeginErrorReadLine();
            await firstArrived.Task.WaitAsync(TimeSpan.FromSeconds(20));
            worker.Kill();
            await worker.WaitForExitAsync();
        }
        Assert.Equal("pending", (await tenant.DeliveryAsync(id)).GetProperty("status").GetString());

        await system.StartWorkerAsync();
        await Task.Delay(300);
        Assert.Single(receiver.Requests); // The lease still protects the delivery.

        // Do not wait 40 seconds: end the lease now.
        await using (var db = await system.Db.OpenConnectionAsync())
            await db.ExecuteAsync("update deliveries set next_attempt_at = now()");
        var delivery = await tenant.WaitForStatusAsync(id, "succeeded");
        Assert.Equal(1, delivery.GetProperty("expiredLeases").GetInt32());
        Assert.Equal(2, receiver.Requests.Count);
        Assert.Single(receiver.Requests.Select(r => r.Id).Distinct());
    }
}
