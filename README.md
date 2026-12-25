# Hookline

A webhook delivery service. A producer sends one event to the API, and Hookline delivers it to every subscribed endpoint **at least once**, also when a worker or a receiver fails.

.NET 10 · PostgreSQL · Angular · OpenTelemetry

![The deliveries page](docs/images/deliveries.png)

## The proof

One command starts a real API and real worker processes, sends 500 events per second, and kills all workers with SIGKILL every 4 seconds while they send. Then it compares the events that the API accepted with the events that arrived.

```bash
docker compose up -d db
dotnet build -c Release
dotnet run -c Release --no-build --project tools/Hookline.LoadTest
```

The last run is in [docs/load-test.md](docs/load-test.md). The command fails if one event is lost, if the kills did not hit an open delivery, or if a slow endpoint delays the healthy ones.

## Run it

```bash
docker compose up -d --build
scripts/demo.sh
```

The script makes a tenant with three endpoints (healthy, unstable, broken), sends events, and prints the API key.

| | |
|---|---|
| Dashboard | http://localhost:5080 |
| OpenAPI document | http://localhost:5080/openapi/v1.json |
| Traces and metrics | http://localhost:18888 |

To see the recovery yourself: `docker compose kill worker`, send events, then `docker compose up -d worker`.

## What it does

- **Reliable intake.** The event and its deliveries commit in one transaction before the API answers `202`. An `Idempotency-Key` makes a repeated request safe, also in parallel.
- **Retries.** Exponential backoff with jitter. After the last attempt a delivery is `dead`, and you can replay one delivery or a time range.
- **Crash recovery.** A worker holds a delivery with a lease. If the worker dies, another one takes the delivery when the lease ends.
- **Isolation.** A parallel limit and a circuit breaker for each endpoint. The limit holds across all workers.
- **Signatures.** The [Standard Webhooks](https://www.standardwebhooks.com) format, so receivers can use the official libraries. Two secrets are valid during a rotation.
- **SSRF protection.** The address check is at connection time, so DNS rebinding does not pass it. Redirects are not followed.
- **One trace per event**, from the intake to the last attempt.

![One trace with the intake and the attempts](docs/images/trace.png)

The dashboard shows which endpoint has a problem, what waits for it, and each attempt of an event:

![The endpoints page](docs/images/endpoints.png)

![The event page](docs/images/event.png)

The reasons and the trade-offs are in [docs/design.md](docs/design.md).

## API

All `/v1` requests need `Authorization: Bearer <API key>`.

| Request | Purpose |
|---|---|
| `POST /admin/tenants` | Make a tenant and its API key (header `X-Admin-Key`) |
| `POST /v1/events` | Send an event: `{"type": "order.paid", "payload": {…}}` |
| `GET /v1/events/{id}` | The event with its deliveries and attempts |
| `GET`, `POST /v1/endpoints` | List or add endpoints. The secret is shown only once |
| `PATCH /v1/endpoints/{id}` | Change the URL, event types, limit, or `enabled` |
| `POST /v1/endpoints/{id}/rotate-secret` | Make a new secret: `{"overlapHours": 24}` |
| `POST /v1/endpoints/{id}/replay` | Replay the dead deliveries of a time range: `{"from": …, "to": …}` (`to` is optional) |
| `GET /v1/deliveries` | Filter with `status`, `endpointId`, `before`, `limit` |
| `POST /v1/deliveries/{id}/replay` | Replay one delivery |

[samples/Hookline.Receiver](samples/Hookline.Receiver/ReceiverProgram.cs) shows a receiver that verifies the signature and removes duplicates.

## Tests

```bash
dotnet run --project tests/Hookline.Tests
```

The tests start PostgreSQL in a container. To use a server that you have, set `HOOKLINE_TEST_DB` to a connection string of a user that can create databases.

The dashboard has Playwright tests. They use the real API, a worker, a receiver and a new database, not mocks:

```bash
docker compose up -d db
dotnet build -c Release
cd dashboard
npm ci && npm run build
npx playwright install chromium
npm run e2e
```

## Layout

```
src/Hookline.Core/        queue, worker, signatures, address check, SQL migrations
src/Hookline.Api/         HTTP API, and the host of the dashboard
src/Hookline.Worker/      worker process
dashboard/                Angular, with browser tests in e2e/
samples/Hookline.Receiver/
tests/Hookline.Tests/     unit tests, and tests with a real database, real HTTP and a real process kill
tools/Hookline.LoadTest/  the proof
```

For work on the dashboard: `docker compose up -d`, then `npm start` in `dashboard/`.

## License

[MIT](LICENSE)
