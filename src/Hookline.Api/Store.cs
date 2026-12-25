using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dapper;
using Hookline.Core.Security;
using Npgsql;

namespace Hookline.Api;

public sealed record EndpointInput(string? Url, string[]? EventTypes, string? Description, int? MaxConcurrency, bool? Enabled);
public sealed record NewTenant(Guid Id, string Name, string ApiKey);
public sealed record NewEndpoint(EndpointView Endpoint, string Secret);

public sealed class EndpointView
{
    public Guid Id { get; init; }
    public string Url { get; init; } = "";
    public string Description { get; init; } = "";
    public bool Enabled { get; init; }
    public int MaxConcurrency { get; init; }
    public string[] EventTypes { get; init; } = [];
    public int ConsecutiveFailures { get; init; }
    /// <summary>closed, open or half_open.</summary>
    public string Circuit { get; init; } = "";
    public DateTime? CircuitOpenUntil { get; init; }
    public long PendingCount { get; init; }
    public long DeadCount { get; init; }
    public DateTime CreatedAt { get; init; }
}

public sealed class DeliveryView
{
    public Guid Id { get; init; }
    public Guid EventId { get; init; }
    public string EventType { get; init; } = "";
    public Guid EndpointId { get; init; }
    public string Url { get; init; } = "";
    public string Status { get; init; } = "";
    public int AttemptCount { get; init; }
    /// <summary>How many times a worker stopped in the middle of the delivery.</summary>
    public int ExpiredLeases { get; init; }
    /// <summary>Only for a pending delivery.</summary>
    public DateTime? NextAttemptAt { get; init; }
    public DateTime CreatedAt { get; init; }
    public DateTime? CompletedAt { get; init; }
    public int? LastStatusCode { get; init; }
    public string? LastError { get; init; }
}

public sealed class AttemptView
{
    public Guid Id { get; init; }
    public Guid DeliveryId { get; init; }
    public DateTime StartedAt { get; init; }
    public int DurationMs { get; init; }
    public int? StatusCode { get; init; }
    public string? Error { get; init; }
    public string? ResponseBody { get; init; }
}

public sealed class EventRow
{
    public Guid Id { get; init; }
    public string Type { get; init; } = "";
    public string Body { get; init; } = "";
    public string? TraceParent { get; init; }
    public DateTime CreatedAt { get; init; }
}

public sealed record EventView(Guid Id, string Type, string Body, string? TraceId, DateTime CreatedAt,
    IReadOnlyList<DeliveryView> Deliveries, IReadOnlyList<AttemptView> Attempts);

public enum AcceptOutcome { Accepted, Duplicate, KeyConflict }

/// <summary>The reads and writes of the API. Each query of a tenant filters by its id.</summary>
public sealed class Store(NpgsqlDataSource db, SecretProtector protector)
{
    public async Task<NewTenant> CreateTenantAsync(string name)
    {
        var id = Guid.CreateVersion7();
        var key = "hk_" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        await using var c = await db.OpenConnectionAsync();
        await c.ExecuteAsync("""
            with t as (insert into tenants (id, name) values (@id, @name) returning id)
            insert into api_keys (id, tenant_id, key_hash, prefix) select @keyId, id, @hash, @prefix from t
            """, new { id, name, keyId = Guid.CreateVersion7(), hash = Hash(key), prefix = key[..9] });
        return new NewTenant(id, name, key);
    }

    public async Task<Guid?> FindTenantAsync(string apiKey)
    {
        await using var c = await db.OpenConnectionAsync();
        return await c.QuerySingleOrDefaultAsync<Guid?>(
            "select tenant_id from api_keys where key_hash = @hash and revoked_at is null", new { hash = Hash(apiKey) });
    }

    /// <summary>Saves the event and its deliveries in one transaction, so an accepted event always has its deliveries.</summary>
    public async Task<(AcceptOutcome Outcome, Guid Id)> AcceptEventAsync(Guid tenantId, string type, string payload,
        string? idempotencyKey, string? traceParent)
    {
        while (true)
        {
            // Null: the first event with this key was deleted after the insert found it. Now the key is free.
            if (await TryAcceptEventAsync(tenantId, type, payload, idempotencyKey, traceParent) is { } result) return result;
        }
    }

    private async Task<(AcceptOutcome Outcome, Guid Id)?> TryAcceptEventAsync(Guid tenantId, string type, string payload,
        string? idempotencyKey, string? traceParent)
    {
        var id = Guid.CreateVersion7();
        var body = $$"""{"type":{{JsonSerializer.Serialize(type)}},"timestamp":"{{DateTime.UtcNow:O}}","data":{{payload}}}""";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(type + "\n" + payload));

        await using var c = await db.OpenConnectionAsync();
        await using var tx = await c.BeginTransactionAsync();
        // A parallel request with the same key waits here until the first one commits.
        var inserted = await c.ExecuteAsync("""
            insert into events (id, tenant_id, type, body, idempotency_key, request_hash, trace_parent)
            values (@id, @tenantId, @type, @body, @idempotencyKey, @hash, @traceParent)
            on conflict (tenant_id, idempotency_key) do nothing
            """, new { id, tenantId, type, body, idempotencyKey, hash, traceParent }, tx);
        if (inserted == 0)
        {
            var first = await c.QuerySingleOrDefaultAsync<(Guid Id, byte[]? Hash)>(
                "select id, request_hash from events where tenant_id = @tenantId and idempotency_key = @idempotencyKey",
                new { tenantId, idempotencyKey }, tx);
            if (first.Hash is null) return null;
            return (first.Hash.AsSpan().SequenceEqual(hash) ? AcceptOutcome.Duplicate : AcceptOutcome.KeyConflict, first.Id);
        }
        await c.ExecuteAsync("""
            insert into deliveries (id, tenant_id, event_id, endpoint_id)
            select gen_random_uuid(), @tenantId, @id, e.id from endpoints e
            where e.tenant_id = @tenantId and e.enabled
              and exists (select 1 from subscriptions s where s.endpoint_id = e.id and s.event_type in (@type, '*'))
            """, new { tenantId, id, type }, tx);
        await tx.CommitAsync();
        return (AcceptOutcome.Accepted, id);
    }

    public async Task<IReadOnlyList<EndpointView>> ListEndpointsAsync(Guid tenantId, Guid? id = null)
    {
        await using var c = await db.OpenConnectionAsync();
        return (await c.QueryAsync<EndpointView>("""
            select e.id, e.url, e.description, e.enabled, e.max_concurrency, e.consecutive_failures, e.circuit_open_until, e.created_at,
                   case when e.circuit_open_until is null then 'closed'
                        when e.circuit_open_until > now() then 'open' else 'half_open' end as circuit,
                   array(select s.event_type from subscriptions s where s.endpoint_id = e.id order by 1) as event_types,
                   coalesce(n.pending, 0) as pending_count, coalesce(n.dead, 0) as dead_count
            from endpoints e
            left join (select endpoint_id, count(*) filter (where status = 'pending') as pending,
                              count(*) filter (where status = 'dead') as dead
                       from deliveries where tenant_id = @tenantId and status <> 'succeeded'
                       group by endpoint_id) n on n.endpoint_id = e.id
            where e.tenant_id = @tenantId and (@id::uuid is null or e.id = @id) order by e.id
            """, new { tenantId, id })).AsList();
    }

    public async Task<NewEndpoint> CreateEndpointAsync(Guid tenantId, EndpointInput input, int defaultConcurrency)
    {
        var id = Guid.CreateVersion7();
        var secret = WebhookSignature.NewSecret();
        await using (var c = await db.OpenConnectionAsync())
        await using (var tx = await c.BeginTransactionAsync())
        {
            await c.ExecuteAsync("""
                insert into endpoints (id, tenant_id, url, description, enabled, max_concurrency)
                values (@id, @tenantId, @url, @description, @enabled, @concurrency)
                """, new
            {
                id, tenantId, url = input.Url, description = input.Description ?? "", enabled = input.Enabled ?? true,
                concurrency = input.MaxConcurrency ?? defaultConcurrency,
            }, tx);
            await AddSecretAsync(c, tx, id, secret);
            await SetEventTypesAsync(c, tx, id, input.EventTypes ?? ["*"]);
            await tx.CommitAsync();
        }
        return new NewEndpoint((await ListEndpointsAsync(tenantId, id)).Single(), secret);
    }

    public async Task<EndpointView?> UpdateEndpointAsync(Guid tenantId, Guid id, EndpointInput input)
    {
        await using (var c = await db.OpenConnectionAsync())
        await using (var tx = await c.BeginTransactionAsync())
        {
            // A new URL starts with a closed circuit: the failures were of the old one.
            var updated = await c.ExecuteAsync("""
                update endpoints
                set consecutive_failures = case when coalesce(@url, url) <> url then 0 else consecutive_failures end,
                    circuit_open_until = case when coalesce(@url, url) <> url then null else circuit_open_until end,
                    url = coalesce(@url, url), description = coalesce(@description, description),
                    enabled = coalesce(@enabled, enabled), max_concurrency = coalesce(@concurrency, max_concurrency)
                where id = @id and tenant_id = @tenantId
                """, new { id, tenantId, url = input.Url, description = input.Description, enabled = input.Enabled, concurrency = input.MaxConcurrency }, tx);
            if (updated == 0) return null;
            if (input.EventTypes is not null) await SetEventTypesAsync(c, tx, id, input.EventTypes);
            await tx.CommitAsync();
        }
        return (await ListEndpointsAsync(tenantId, id)).Single();
    }

    /// <summary>Adds a new secret. The others stay valid for <paramref name="overlap"/> at most, so a second
    /// rotation does not stop a secret that a receiver still uses. Five can be valid at the same time.</summary>
    public async Task<string?> RotateSecretAsync(Guid tenantId, Guid endpointId, TimeSpan overlap)
    {
        await using var c = await db.OpenConnectionAsync();
        await using var tx = await c.BeginTransactionAsync();
        // The lock puts two rotations at the same time in order.
        var found = await c.QuerySingleOrDefaultAsync<Guid?>(
            "select id from endpoints where id = @endpointId and tenant_id = @tenantId for no key update", new { endpointId, tenantId }, tx);
        if (found is null) return null;
        await c.ExecuteAsync("""
            update endpoint_secrets set expires_at = least(expires_at, now() + make_interval(secs => @overlap)) where endpoint_id = @endpointId;
            delete from endpoint_secrets where endpoint_id = @endpointId
              and (expires_at <= now() or id not in (select id from endpoint_secrets where endpoint_id = @endpointId
                                                     order by created_at desc, id desc limit 4));
            """, new { endpointId, overlap = overlap.TotalSeconds }, tx);
        var secret = WebhookSignature.NewSecret();
        await AddSecretAsync(c, tx, endpointId, secret);
        await tx.CommitAsync();
        return secret;
    }

    public async Task<IReadOnlyList<DeliveryView>> ListDeliveriesAsync(Guid tenantId, string? status, Guid? endpointId, Guid? before, int limit)
    {
        await using var c = await db.OpenConnectionAsync();
        return (await c.QueryAsync<DeliveryView>(DeliverySelect + """
             where d.tenant_id = @tenantId
               and (@status::text is null or d.status = @status)
               and (@endpointId::uuid is null or d.endpoint_id = @endpointId)
               and (@before::uuid is null or (d.created_at, d.id) < (select b.created_at, b.id from deliveries b where b.id = @before and b.tenant_id = @tenantId))
             order by d.created_at desc, d.id desc limit @limit
            """, new { tenantId, status, endpointId, before, limit })).AsList();
    }

    public async Task<EventView?> GetEventAsync(Guid tenantId, Guid id)
    {
        await using var c = await db.OpenConnectionAsync();
        var e = await c.QuerySingleOrDefaultAsync<EventRow>(
            "select id, type, body, trace_parent, created_at from events where id = @id and tenant_id = @tenantId", new { id, tenantId });
        if (e is null) return null;
        var deliveries = (await c.QueryAsync<DeliveryView>(DeliverySelect + " where d.event_id = @id order by ep.id", new { id })).AsList();
        var attempts = (await c.QueryAsync<AttemptView>("""
            select a.id, a.delivery_id, a.started_at, a.duration_ms, a.status_code, a.error, a.response_body
            from delivery_attempts a join deliveries d on d.id = a.delivery_id
            where d.event_id = @id order by a.started_at
            """, new { id })).AsList();
        return new EventView(e.Id, e.Type, e.Body, e.TraceParent?.Split('-') is [_, var trace, ..] ? trace : null, e.CreatedAt, deliveries, attempts);
    }

    /// <summary>Puts finished deliveries back in the queue with all their attempts. Returns the number of deliveries.</summary>
    public async Task<int> ReplayAsync(Guid tenantId, Guid? deliveryId, Guid? endpointId, DateTime? from, DateTime? to, string[] statuses)
    {
        await using var c = await db.OpenConnectionAsync();
        return await c.ExecuteAsync("""
            update deliveries set status = 'pending', attempt_count = 0, next_attempt_at = now(), completed_at = null
            where tenant_id = @tenantId and status = any(@statuses) and status <> 'pending'
              and (@deliveryId::uuid is null or id = @deliveryId)
              and (@endpointId::uuid is null or endpoint_id = @endpointId)
              and (@from::timestamptz is null or created_at >= @from)
              and (@to::timestamptz is null or created_at < @to)
            """, new { tenantId, deliveryId, endpointId, from, to, statuses });
    }

    public async Task<bool> DeliveryExistsAsync(Guid tenantId, Guid id)
    {
        await using var c = await db.OpenConnectionAsync();
        return await c.ExecuteScalarAsync<bool>("select exists (select 1 from deliveries where id = @id and tenant_id = @tenantId)", new { id, tenantId });
    }

    private const string DeliverySelect = """
        select d.id, d.event_id, ev.type as event_type, d.endpoint_id, ep.url, d.status, d.attempt_count, d.expired_leases,
               case when d.status = 'pending' then d.next_attempt_at end as next_attempt_at,
               d.created_at, d.completed_at, last.status_code as last_status_code, last.error as last_error
        from deliveries d
        join events ev on ev.id = d.event_id
        join endpoints ep on ep.id = d.endpoint_id
        left join lateral (select a.status_code, a.error from delivery_attempts a
                           where a.delivery_id = d.id order by a.started_at desc limit 1) last on true
        """;

    private Task AddSecretAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid endpointId, string secret) => c.ExecuteAsync(
        "insert into endpoint_secrets (id, endpoint_id, ciphertext) values (@id, @endpointId, @ciphertext)",
        new { id = Guid.CreateVersion7(), endpointId, ciphertext = protector.Protect(endpointId, secret) }, tx);

    private static Task SetEventTypesAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid endpointId, string[] types) => c.ExecuteAsync("""
        delete from subscriptions where endpoint_id = @endpointId;
        insert into subscriptions (endpoint_id, event_type) select @endpointId, t from unnest(@types) as t group by t;
        """, new { endpointId, types }, tx);

    private static byte[] Hash(string value) => SHA256.HashData(Encoding.UTF8.GetBytes(value));
}
