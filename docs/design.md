# Design

```
Producer → API → PostgreSQL (events, deliveries) ⇄ Workers → Endpoints
```

## Decisions

### PostgreSQL is the queue
The event and its deliveries commit together. With a separate broker, a crash between the two writes loses events or needs an outbox. The cost is a throughput limit: each delivery needs several writes in one database.

### At least once, not exactly once
A worker can die after the receiver did its work and before the result is saved. Nobody can know which of the two happened, so Hookline sends the event again. The `webhook-id` and the body are the same in each attempt, and the receiver removes duplicates by the ID.

### A claim locks endpoints, not deliveries
The usual pattern is `FOR UPDATE SKIP LOCKED` on the job rows. Here, it cannot hold a parallel limit for each endpoint: two workers can count the free places at the same time, and both fill them. So a claim:

1. locks the endpoints that have due work (`FOR NO KEY UPDATE SKIP LOCKED`), then
2. in a **new statement**, counts their open deliveries and takes only the free places.

Step 2 must be a new statement. In `READ COMMITTED`, a statement sees the data from its own start, so a single statement can miss a claim that committed just before the lock. The batch takes one delivery of each endpoint in turn, so a long queue does not fill it.

### The queries do not trust the statistics
PostgreSQL selects a query plan from statistics that can be minutes old. After a replay of 300,000 deliveries, they still say that nothing is pending. A plan that scans "the few pending rows" then takes seconds for each claim. So the claim and the cleanup find each delivery by its ID, or by its endpoint or event, and leave the planner no other index.

### Tenants share a worker
An endpoint limit is not enough: a tenant with many slow endpoints can fill all places of a worker. So a tenant can hold only as many places as stay free. One tenant gets half of a worker, two get a third each, and a tenant that sends its first event finds room. The cost is that one tenant alone cannot use a full worker.

### Leases with a token
A claim moves `next_attempt_at` to the end of the lease and sets a new `lease_token`. The HTTP request is outside the transaction. The result is saved only if the token is still the same, so a slow worker cannot overwrite the result of the worker that replaced it. The lease must be at least two times the request timeout; the settings are refused if it is not.

### The address check is in the socket connection
A check when the endpoint is saved is not enough, because the DNS answer can change later. `SocketsHttpHandler.ConnectCallback` resolves the name, checks **all** addresses, and connects to those same addresses. Redirects and proxies are off, because both lead around the check.

### The circuit breaker is in the database
All workers share it. After 5 failures in a row the endpoint gets no requests for 30 seconds. Then one request tests it. Deliveries that wait for an open circuit do not use up their attempts.

The answers 400, 413 and 422 do not count. They mean that the endpoint works but does not accept this event, and the retries of one bad event must not pause the endpoint for the good ones. As the answer to the test request, they close the circuit.

A result counts only if the endpoint still has the URL that got the request. Without this rule, open requests to a wrong URL pause the corrected one.

## Known limits

- **A killed worker keeps its places until the lease ends.** At an endpoint with a low parallel limit, this slows the queue for up to one lease (30 seconds by default). The load test showed this clearly with a limit of 20. A heartbeat with a short lease can improve it.
- **No event order.** Retries and parallel requests change it. The body has a `timestamp`.
- **An attempt that a crash stopped is not in the attempt list.** The delivery counts it in `expiredLeases`.
- **Up to 200 ms of delay** when a worker is idle, because it polls.
- **A disabled endpoint gets no new events.** Its deliveries that are already in the queue wait until it is enabled, or until the retention time (30 days) ends.
- **The admin API has one shared key**, and there is no user sign-in.
