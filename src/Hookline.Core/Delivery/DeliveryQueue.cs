using Dapper;
using Hookline.Core.Security;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Hookline.Core.Delivery;

public sealed class ClaimedDelivery
{
    public Guid Id { get; init; }
    public Guid EventId { get; init; }
    public Guid EndpointId { get; init; }
    public Guid TenantId { get; init; }
    public Guid LeaseToken { get; init; }
    public int AttemptCount { get; init; }
    public DateTime CreatedAt { get; init; }
    public string Body { get; init; } = "";
    public string Type { get; init; } = "";
    public string? TraceParent { get; init; }
    public string Url { get; set; } = "";
    /// <summary>Empty if no secret can be decrypted. Such a delivery fails, because nobody can sign it.</summary>
    public IReadOnlyList<string> Secrets { get; set; } = [];
}

public sealed record AttemptResult(DateTime StartedAt, int DurationMs, int? StatusCode, string? Error, string? ResponseBody)
{
    public bool Success => Error is null;

    /// <summary>
    /// The endpoint works, but it does not accept this event. The retries of one bad event must not pause the endpoint
    /// for the good ones.
    /// </summary>
    public bool RejectsEvent => StatusCode is 400 or 413 or 422;
}

/// <summary>The queue in PostgreSQL. See docs/design.md for the reasons.</summary>
public sealed class DeliveryQueue(NpgsqlDataSource db, SecretProtector protector, IOptions<HooklineOptions> options)
{
    /// <summary>
    /// Takes up to <paramref name="batch"/> due deliveries and gives each a lease. <paramref name="running"/> has the
    /// deliveries of each tenant that the worker sends now.
    /// </summary>
    public async Task<IReadOnlyList<ClaimedDelivery>> ClaimAsync(int batch, IReadOnlyDictionary<Guid, int> running, CancellationToken ct)
    {
        var full = running.Where(r => FairShare.IsFull(batch, r.Value)).Select(r => r.Key).ToArray();
        await using var connection = await db.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);

        // Step 1: lock the endpoints that have work. Other workers skip them, so no two workers count the free
        // places of one endpoint at the same time. NO KEY UPDATE does not block the insert of new deliveries.
        // The count here only keeps full endpoints out of the 100; the count that decides is in step 2.
        // "(select true … limit 1)" and not "exists": see "The queries do not trust the statistics" in the design.
        var endpoints = (await connection.QueryAsync<EndpointRow>(new CommandDefinition("""
            select e.id, e.tenant_id, e.url, case when e.circuit_open_until is null then e.max_concurrency else 1 end as capacity
            from endpoints e
            where e.enabled and e.tenant_id <> all(@full)
              and (e.circuit_open_until is null or e.circuit_open_until <= now())
              and (select true from deliveries d
                   where d.endpoint_id = e.id and d.status = 'pending' and d.next_attempt_at <= now() limit 1)
              and (select count(*) from deliveries d
                   where d.endpoint_id = e.id and d.lease_token is not null and d.next_attempt_at > now())
                  < case when e.circuit_open_until is null then e.max_concurrency else 1 end
            order by random()
            limit 100
            for no key update of e skip locked
            """, new { full }, tx, cancellationToken: ct))).ToDictionary(e => e.Id);
        if (endpoints.Count == 0) return [];

        // Step 2 is a new statement, so it sees all claims that were committed before the lock.
        // The order by turn gives each tenant a turn, and in it each endpoint: a long queue does not fill the batch.
        var ids = endpoints.Keys.ToArray();
        var shares = FairShare.Divide(batch, running, endpoints.Values.Select(e => e.TenantId));
        var claimed = (await connection.QueryAsync<ClaimedDelivery>(new CommandDefinition("""
            with capacity as (
                select t.id, t.tenant_id, t.share, t.capacity - (select count(*) from deliveries d
                                           where d.endpoint_id = t.id and d.lease_token is not null
                                             and d.next_attempt_at > now()) as free
                from unnest(@ids, @tenants, @shares, @capacities) as t (id, tenant_id, share, capacity)
            ),
            open as (
                select q.id, c.share, row_number() over (partition by c.tenant_id order by q.place) as turn
                from capacity c
                cross join lateral (
                    select due.id, row_number() over (order by due.next_attempt_at) as place
                    from (select d.id, d.next_attempt_at from deliveries d
                          where d.endpoint_id = c.id and d.status = 'pending' and d.next_attempt_at <= now()
                          order by d.next_attempt_at
                          limit @batch) due
                ) q
                where q.place <= c.free
            ),
            picked as (
                select id from open where turn <= share order by turn limit @batch
            )
            update deliveries d
            set expired_leases = d.expired_leases + (d.lease_token is not null)::int,
                lease_token = gen_random_uuid(), next_attempt_at = now() + make_interval(secs => @lease)
            from events ev
            -- A slow worker can complete the delivery at this moment, so the state is checked again. "completed_at is
            -- null" is the same as "pending", but it keeps the planner from a scan of all pending deliveries.
            where d.id = any(array(select id from picked)) and ev.id = d.event_id
              and d.completed_at is null and d.next_attempt_at <= now()
            returning d.id, d.event_id, d.endpoint_id, d.tenant_id, d.lease_token, d.attempt_count, d.created_at,
                      ev.body, ev.type, ev.trace_parent
            """,
            new
            {
                ids,
                tenants = ids.Select(id => endpoints[id].TenantId).ToArray(),
                shares = ids.Select(id => shares[endpoints[id].TenantId]).ToArray(),
                capacities = ids.Select(id => endpoints[id].Capacity).ToArray(),
                batch,
                lease = options.Value.Lease.TotalSeconds,
            }, tx, cancellationToken: ct))).AsList();

        var secrets = claimed.Count == 0 ? null : (await connection.QueryAsync<SecretRow>(new CommandDefinition("""
            select endpoint_id, ciphertext from endpoint_secrets
            where endpoint_id = any(@ids) and (expires_at is null or expires_at > now())
            order by created_at desc
            """, new { ids = claimed.Select(c => c.EndpointId).Distinct().ToArray() }, tx, cancellationToken: ct)))
            .ToLookup(s => s.EndpointId);
        await tx.CommitAsync(ct);
        if (secrets is null) return [];

        var plain = secrets.ToDictionary(g => g.Key, g => Decrypt(g.Key, g));
        foreach (var delivery in claimed)
        {
            delivery.Url = endpoints[delivery.EndpointId].Url;
            delivery.Secrets = plain.GetValueOrDefault(delivery.EndpointId, []);
        }
        return claimed;
    }

    /// <summary>
    /// The secrets that can be decrypted. A damaged one must not stop the other endpoints in the batch, and not the new
    /// secret that replaces it.
    /// </summary>
    private string[] Decrypt(Guid endpointId, IEnumerable<SecretRow> secrets)
    {
        var plain = new List<string>();
        foreach (var secret in secrets)
        {
            try { plain.Add(protector.Unprotect(endpointId, secret.Ciphertext)); }
            catch (Exception) { }
        }
        return [.. plain];
    }

    /// <summary>
    /// Saves the attempt and the next state. Returns null if the lease is lost: another worker has the delivery now,
    /// and its result counts.
    /// </summary>
    public async Task<string?> CompleteAsync(ClaimedDelivery delivery, AttemptResult result, CancellationToken ct)
    {
        var o = options.Value;
        var attempt = delivery.AttemptCount + 1;
        var status = result.Success ? "succeeded" : attempt >= o.MaxAttempts ? "dead" : "pending";
        var delay = status == "pending" ? Backoff.Delay(attempt, o.BackoffBase, o.BackoffMax, Random.Shared.NextDouble()) : TimeSpan.Zero;

        await using var connection = await db.OpenConnectionAsync(ct);
        // First the circuit, then the delivery: the delivery keeps its place at the endpoint until the circuit is up to
        // date, so no claim can come between the two. The answer of the endpoint counts also if the lease is lost.
        // Two transactions, so that a crash between them costs only one count of the circuit.
        // The result counts only for the URL that got the request: after a new URL, the old one can still fail.
        await connection.ExecuteAsync(new CommandDefinition(result.RejectsEvent
            // The answer to the test request of a paused endpoint shows that the endpoint works again.
            ? """
              update endpoints set consecutive_failures = 0, circuit_open_until = null
              where id = @EndpointId and url = @Url and circuit_open_until <= now()
              """
            : result.Success
            ? """
              update endpoints set consecutive_failures = 0, circuit_open_until = null
              where id = @EndpointId and url = @Url and (consecutive_failures > 0 or circuit_open_until is not null)
              """
            : """
              update endpoints
              set consecutive_failures = consecutive_failures + 1,
                  circuit_open_until = case when consecutive_failures + 1 >= @threshold
                                            then now() + make_interval(secs => @cooldown) end
              where id = @EndpointId and url = @Url
              """,
            new { delivery.EndpointId, delivery.Url, threshold = o.CircuitThreshold, cooldown = o.CircuitCooldown.TotalSeconds },
            cancellationToken: ct));

        var saved = await connection.ExecuteAsync(new CommandDefinition("""
            with done as (
                update deliveries
                set status = @status, attempt_count = @attempt, lease_token = null,
                    next_attempt_at = now() + make_interval(secs => @delay),
                    completed_at = case when @status = 'pending' then null else now() end
                where id = @Id and lease_token = @LeaseToken
                returning id
            )
            insert into delivery_attempts (id, delivery_id, started_at, duration_ms, status_code, error, response_body)
            select @attemptId, id, @StartedAt, @DurationMs, @StatusCode, @Error, @ResponseBody from done
            """,
            new
            {
                delivery.Id, delivery.LeaseToken, status, attempt, delay = delay.TotalSeconds, attemptId = Guid.CreateVersion7(),
                result.StartedAt, result.DurationMs, result.StatusCode, result.Error, result.ResponseBody,
            }, cancellationToken: ct));
        return saved == 0 ? null : status;
    }

    /// <summary>
    /// The age is only for work that a worker can take now. Work of a disabled or paused endpoint waits by design.
    /// </summary>
    public async Task<(long Pending, double OldestDueSeconds)> MeasureAsync(CancellationToken ct)
    {
        await using var connection = await db.OpenConnectionAsync(ct);
        return await connection.QuerySingleAsync<(long, double)>(new CommandDefinition("""
            select count(*), coalesce(extract(epoch from now() - min(d.next_attempt_at) filter (
                where d.next_attempt_at <= now() and e.enabled and (e.circuit_open_until is null or e.circuit_open_until <= now()))), 0)::float8
            from deliveries d join endpoints e on e.id = d.endpoint_id where d.status = 'pending'
            """, cancellationToken: ct));
    }

    /// <summary>Deletes one batch of old events with their deliveries and attempts. Pending work is kept, but not for ever
    /// if its endpoint is disabled.</summary>
    public async Task<int> DeleteExpiredAsync(int batch, CancellationToken ct)
    {
        await using var connection = await db.OpenConnectionAsync(ct);
        return await connection.ExecuteAsync(new CommandDefinition("""
            delete from events where id in (
                select e.id from events e
                where e.created_at < now() - make_interval(secs => @retention)
                  and (select true from deliveries d join endpoints ep on ep.id = d.endpoint_id
                       where d.event_id = e.id and d.completed_at is null and ep.enabled limit 1) is null
                order by e.created_at limit @batch
                for update skip locked)
            """, new { retention = options.Value.Retention.TotalSeconds, batch }, cancellationToken: ct));
    }

    private sealed class EndpointRow
    {
        public Guid Id { get; init; }
        public Guid TenantId { get; init; }
        public string Url { get; init; } = "";
        public int Capacity { get; init; }
    }

    private sealed class SecretRow
    {
        public Guid EndpointId { get; init; }
        public byte[] Ciphertext { get; init; } = [];
    }
}
