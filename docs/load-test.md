# Load test report

2026-12-24 15:59 UTC, 4 CPU cores, 2 worker processes, 15 seconds for each scenario.
The API, the workers, PostgreSQL, the sender and the receiver share this one machine.

| Scenario | Accepted | Arrived | Lost | Duplicates | Bad signatures | Refused by API | Kills | Recovered | p50 ms | p95 ms | p99 ms |
|---|---|---|---|---|---|---|---|---|---|---|---|
| Steady, 500/s | 7500 | 7500 | 0 | 0 | 0 | 0 | 0 | 0 | 18 | 151 | 207 |
| All workers killed every 4 s, 2% errors, 500/s | 7500 | 7500 | 0 | 126 | 0 | 0 | 6 | 148 | 274 | 1144 | 8029 |
| Healthy endpoints alone, 100/s | 1500 | 1500 | 0 | 0 | 0 | 0 | 0 | 0 | 87 | 186 | 199 |
| Healthy endpoints beside one that times out, 100/s | 1500 | 1500 | 0 | 0 | 0 | 0 | 0 | 0 | 72 | 181 | 198 |

The times are from the intake of the event to the start of the first attempt. They are only for the healthy endpoints.
Recovered: deliveries that a killed worker held. A new worker sent them after the lease of 8 seconds. They set the p99 of that scenario.
A duplicate is correct after a kill: delivery is at least once, and receivers remove duplicates by the event ID.

Isolation: p95 changed from 186 ms to 181 ms (limit: +100 ms): pass.
Result: PASS
