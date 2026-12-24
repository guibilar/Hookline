#!/usr/bin/env bash
# Fills the local system: one tenant, three endpoints (healthy, unstable, broken) and some events.
# Usage: docker compose up -d --build && scripts/demo.sh
set -euo pipefail
api=${HOOKLINE_API:-http://localhost:5080}

until curl -sf "$api/health" >/dev/null; do sleep 1; done
field() { sed -E "s/.*\"$1\":\"([^\"]+)\".*/\1/"; }

key=$(curl -sSf "$api/admin/tenants" -H "X-Admin-Key: ${HOOKLINE_ADMIN_KEY:-local-admin}" \
  -H 'Content-Type: application/json' -d '{"name":"demo"}' | field apiKey)
post() { curl -sSf "$api/v1/$1" -H "Authorization: Bearer $key" -H 'Content-Type: application/json' -d "$2" "${@:3}" >/dev/null; }

post endpoints '{"url":"http://receiver:8080/hook","description":"Order service","eventTypes":["*"]}'
post endpoints '{"url":"http://receiver:8080/hook?fail=0.5","description":"Email service, fails half of the time","eventTypes":["order.paid"]}'
post endpoints '{"url":"http://receiver:8080/hook?fail=1","description":"Old accounting system, always fails","eventTypes":["order.refunded"]}'

for i in $(seq 1 "${1:-20}"); do
  type=order.paid; [ $((i % 4)) -eq 0 ] && type=order.refunded
  post events "{\"type\":\"$type\",\"payload\":{\"orderId\":$i,\"amount\":$((i * 5))}}" -H "Idempotency-Key: demo-$i"
done

echo "Dashboard: $api"
echo "API key:   $key"
echo "Traces:    http://localhost:18888"
