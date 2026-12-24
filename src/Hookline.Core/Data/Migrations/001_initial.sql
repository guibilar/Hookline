create table tenants (
    id          uuid primary key,
    name        text not null,
    created_at  timestamptz not null default now()
);

-- Only the SHA-256 hash of a key is stored. The prefix lets a person recognise the key.
create table api_keys (
    id          uuid primary key,
    tenant_id   uuid not null references tenants (id) on delete cascade,
    key_hash    bytea not null unique,
    prefix      text not null,
    created_at  timestamptz not null default now(),
    revoked_at  timestamptz
);

create table endpoints (
    id                   uuid primary key,
    tenant_id            uuid not null references tenants (id) on delete cascade,
    url                  text not null,
    description          text not null default '',
    enabled              boolean not null default true,
    max_concurrency      int not null check (max_concurrency between 1 and 1000),
    consecutive_failures int not null default 0,
    -- Not null: the circuit is open until this time, and half-open after it.
    circuit_open_until   timestamptz,
    created_at           timestamptz not null default now()
);
create index ix_endpoints_tenant on endpoints (tenant_id, id);

-- Secrets are encrypted (AES-GCM). Two can be valid at the same time while a tenant rotates them.
create table endpoint_secrets (
    id           uuid primary key,
    endpoint_id  uuid not null references endpoints (id) on delete cascade,
    ciphertext   bytea not null,
    created_at   timestamptz not null default now(),
    expires_at   timestamptz
);
create index ix_endpoint_secrets_endpoint on endpoint_secrets (endpoint_id);

-- The event type '*' matches every event.
create table subscriptions (
    endpoint_id  uuid not null references endpoints (id) on delete cascade,
    event_type   text not null,
    primary key (endpoint_id, event_type)
);

create table events (
    id               uuid primary key,
    tenant_id        uuid not null references tenants (id) on delete cascade,
    type             text not null,
    -- The exact text that receivers get. It is text and not jsonb: the signature covers the bytes.
    body             text not null,
    idempotency_key  text,
    request_hash     bytea not null,
    trace_parent     text,
    created_at       timestamptz not null default now(),
    unique (tenant_id, idempotency_key)
);
create index ix_events_created on events (created_at);

create table deliveries (
    id               uuid primary key,
    tenant_id        uuid not null references tenants (id) on delete cascade,
    event_id         uuid not null references events (id) on delete cascade,
    endpoint_id      uuid not null references endpoints (id) on delete cascade,
    status           text not null default 'pending' check (status in ('pending', 'succeeded', 'dead')),
    attempt_count    int not null default 0,
    -- When a worker can take the delivery. A claim moves it to the end of the lease.
    next_attempt_at  timestamptz not null default now(),
    -- Not null while a worker holds the delivery. Only the holder of the token can complete it.
    lease_token      uuid,
    -- How many times a worker took the delivery and did not complete it before the end of the lease.
    expired_leases   int not null default 0,
    created_at       timestamptz not null default now(),
    completed_at     timestamptz,
    unique (event_id, endpoint_id)
);
-- Partial indexes: finished deliveries do not slow the queue.
create index ix_deliveries_due on deliveries (endpoint_id, next_attempt_at) where status = 'pending';
create index ix_deliveries_leased on deliveries (endpoint_id) where lease_token is not null;
create index ix_deliveries_tenant on deliveries (tenant_id, created_at desc, id desc);

create table delivery_attempts (
    id             uuid primary key,
    delivery_id    uuid not null references deliveries (id) on delete cascade,
    started_at     timestamptz not null,
    duration_ms    int not null,
    status_code    int,
    error          text,
    response_body  text
);
create index ix_attempts_delivery on delivery_attempts (delivery_id, started_at);
