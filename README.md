# webhook-relay

A webhook delivery service (à la Stripe webhooks / Svix): producers POST events in, the service **reliably** delivers them to subscriber HTTP endpoints — signed, retried with backoff, dead-lettered, rate-limited — built to **scale horizontally**.

**Status:** design phase, v2.
- [docs/architecture-v2.excalidraw](docs/architecture-v2.excalidraw) — current design (RabbitMQ, Redis, replicas, LB)
- [docs/architecture-v1.excalidraw](docs/architecture-v1.excalidraw) — original DB-as-queue design, kept for the state machine + data model detail and for the evolution story

Open them at [excalidraw.com](https://excalidraw.com) (File → Open) or with the VS Code Excalidraw extension.

**Building it?** Follow [docs/ROADMAP.md](docs/ROADMAP.md) — the work split into 9 focused, runnable phases (the detailed version of the Milestones list below).

**Why this project:** portfolio piece demonstrating reliability engineering *and* scale-out architecture — at-least-once delivery, transactional outbox, broker-based retries, idempotency, HMAC signing, DLQ/replay, distributed rate limiting, read/write splitting. Runs 100% locally (Docker Compose + .NET), $0 cloud spend.

---

## Evolution: v1 → v2

v1 used Postgres as the queue (`FOR UPDATE SKIP LOCKED` polling). v2 introduces real infrastructure for scale. Knowing *what each piece replaced* is the interview gold:

| Concern | v1 (DB-as-queue) | v2 (scaled) |
|---|---|---|
| Work distribution | poll + `SKIP LOCKED` claim | RabbitMQ **competing consumers** (prefetch + manual ack) |
| Crash recovery | janitor resets stale `delivering` rows | broker **redelivers unacked** messages |
| Retry scheduling | `next_attempt_at` column | **TTL + DLX retry tier queues** |
| Rate limiting | in-process token bucket | **Redis token bucket** (Lua, shared across workers) |
| Database | one Postgres | **primary (writes) + streaming replicas (reads)** |
| API | single instance | **stateless ×N behind nginx/YARP** |
| New problem created | — | **dual-write** ⇒ solved with the **transactional outbox** |

That last row matters: moving the queue out of Postgres means a DB write and a broker publish are two separate operations — a crash between them loses or fabricates work. The outbox pattern restores atomicity: the "intent to publish" is committed *in the same transaction* as the event, and a relay moves it to RabbitMQ afterwards.

## Topology

```
                            ┌─ INGEST ────────────────────────────────────────────┐
producers ──► nginx LB ──► API ×N ──1 tx──► PG PRIMARY ◄──poll──  Outbox Relay ──publish──► RabbitMQ
                            (stateless)     events·deliveries·outbox  (SKIP LOCKED)         exchange: webhooks
                                                                                            ├─ deliver (main queue)
                            ┌─ DELIVER ──────────────────────────┐                          ├─ retry.30s … retry.64m
        Redis ◄──tokens──── Workers ×N ◄──consume/ack────────────┘                          └─ parking-lot (DLQ)
        ·token buckets      │   │ POST + HMAC
        ·endpoint cfg cache │   ▼
        ·idem fast-path     │  subscriber endpoints (2xx ⇒ ack; else republish to retry tier)
                            └──update status/attempts──► PG PRIMARY
                            ┌─ READ ─────────────────────────────┐
        PG PRIMARY ──streaming replication (async!)──► REPLICAS ×2 ──► Read/Admin API (GETs, dashboards)
                                                                       (replay writes go to PRIMARY)
```

## Components

| Component | Project | Responsibility |
|---|---|---|
| Ingestion API ×N | `src/WebhookRelay.Api` | Validate, dedup by idempotency key, write `event` + `deliveries` + `outbox` rows in **one transaction**, return `202`. Stateless — scale freely. |
| Outbox Relay | `src/WebhookRelay.Relay` | `BackgroundService`: claim unpublished outbox rows (`SKIP LOCKED` — it survives here!), publish to RabbitMQ with **publisher confirms**, mark published. |
| Delivery Workers ×N | `src/WebhookRelay.Worker` | Consume `deliver` queue (prefetch, manual ack), rate-limit via Redis, sign (HMAC), POST, record attempt, ack/republish to retry tier. |
| Read/Admin API | part of `Api` (separate routes) | GETs served by **replicas**; replay/rotate are writes → primary. |
| RabbitMQ | broker | `webhooks` exchange, `deliver` work queue, 8 retry tier queues, `parking-lot` DLQ. |
| Redis | shared state | Token buckets (Lua), endpoint config cache (cache-aside, TTL 30s), idempotency fast-path. |
| Postgres | primary + 2 replicas | System of record: events, deliveries, attempts, outbox. Streaming replication. |
| Chaos Receiver | `samples/ChaosReceiver` | Test subscriber: `?fail=0.3&delay=2000`. Verifies signatures, dedups by event id. |

## Guarantees — the delivery contract

| | We promise | We do NOT promise |
|---|---|---|
| Delivery | **At-least-once**: an accepted event is delivered until 2xx or the attempt cap. Holds across every hop: outbox relay may double-publish after a crash, broker may redeliver unacked messages — all absorbed by consumer dedup | Exactly-once (impossible over HTTP) |
| Ordering | — | **No ordering.** Retry tiers + competing consumers reorder freely. Consumers use timestamps/versions in payloads |
| Latency | Healthy endpoint ≈ sub-second once consumed | Real-time during subscriber outages |

### What subscribers receive

```
POST {endpoint.url}
Content-Type: application/json
X-Event-Id: 0190c558-…          ← consumer dedup key
X-Event-Type: order.created
X-Timestamp: 1765432100          ← unix seconds, signed
X-Signature: v1=hex(HMAC_SHA256(secret, "{timestamp}.{rawBody}"))
```

Rules for subscribers:
- Respond **2xx within 10s** = delivered. Anything else (incl. 3xx — we never follow redirects) = retry.
- Verify the signature over the **raw body bytes** before parsing JSON.
- Reject if `|now − X-Timestamp| > 5 min` → blocks **replay attacks**.
- Compare signatures in **constant time** — `CryptographicOperations.FixedTimeEquals`, never `==`.
- Track processed `X-Event-Id`s and skip repeats — the consumer half of at-least-once.

```csharp
var expected = $"{timestamp}.{rawBody}";
var mac = HMACSHA256.HashData(secret, Encoding.UTF8.GetBytes(expected));
var theirs = Convert.FromHexString(signatureHeader["v1=".Length..]);
var valid = CryptographicOperations.FixedTimeEquals(mac, theirs);
```

## HTTP API

| Route | Purpose |
|---|---|
| `POST /v1/events` | Ingest. `Idempotency-Key` header recommended. Returns `202 { eventId }`; replayed key → same `eventId`, no new fan-out. |
| `GET /v1/events/{id}` | Event + deliveries + statuses. *(replica)* |
| `POST /v1/endpoints` | Create subscription `{ url, eventTypes, ratePerSec }`. Returns signing secret **once** (`whsec_…`). |
| `GET /v1/endpoints` / `PATCH /v1/endpoints/{id}` | List / edit / enable / disable. *(GET → replica)* |
| `POST /v1/endpoints/{id}/rotate-secret` | New secret; old signs in parallel for 24h. |
| `GET /v1/deliveries?status=dead` | Inspect dead-letter set + attempts. *(replica)* |
| `POST /v1/deliveries/{id}/replay` | Re-enqueue a dead delivery. *(primary)* |

**Read-your-own-writes caveat:** `POST /v1/events` followed instantly by `GET /v1/events/{id}` may 404 on a lagging replica. Mitigation: GET-by-id of *just-written* resources goes to primary (simple route-level rule); list/dashboard queries accept staleness. This is the canonical replication-lag trade-off — document it, don't hide it.

## Data model (Postgres)

Unchanged from v1 except: `deliveries.next_attempt_at` is gone (the broker owns scheduling now) and the **outbox** arrives:

```sql
CREATE TYPE delivery_status AS ENUM ('queued','delivering','succeeded','dead');

-- v1 tables: tenants, endpoints, events, deliveries, delivery_attempts
-- (see architecture-v1 + migrations for full DDL; deliveries keeps
--  status / attempt_count / last_response_code as system of record & audit)

CREATE TABLE outbox (
  id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  delivery_id uuid NOT NULL REFERENCES deliveries(id),
  message jsonb NOT NULL,            -- the broker message, frozen at ingest
  created_at timestamptz NOT NULL DEFAULT now(),
  published_at timestamptz NULL
);
-- Partial index: relay's hot query only ever sees unpublished rows.
CREATE INDEX ix_outbox_unpublished ON outbox (id) WHERE published_at IS NULL;
```

Outbox hygiene: a retention job deletes published rows older than e.g. 7 days — outboxes grow forever if you forget this.

## RabbitMQ topology

```
exchange  webhooks            (direct)
queue     deliver             ← bound: rk=deliver        (the work queue)
queue     retry.30s … retry.64m   8 tiers, each declared with:
            x-message-ttl: <tier ms>
            x-dead-letter-exchange: webhooks
            x-dead-letter-routing-key: deliver
queue     parking-lot         ← bound: rk=dead           (DLQ, no TTL)
queue     defer.1s            same TTL+DLX trick, for rate-limit deferrals
```

How a retry works: worker fails a delivery → republishes the message to `retry.2m` (no consumer attached!) → message sits until TTL expires → RabbitMQ's **dead-letter exchange (DLX)** machinery re-routes it to `deliver` automatically. Retries cost zero polling.

**Why one queue per delay tier:** RabbitMQ only evaluates TTL **at the head of a queue**. Mixed per-message TTLs in one queue would make a 64m message block a 30s message behind it (head-of-line blocking). Uniform-TTL queues sidestep it. (Alternative: the `rabbitmq_delayed_message_exchange` community plugin gives arbitrary delays, but it's a plugin dependency with known clustering limitations — tiers are boring and bulletproof.)

Jitter note: v1's ±10% jitter came free in `next_attempt_at`. Fixed tiers quantize delays, which *reduces* the thundering-herd risk only partially (a burst that fails together still expires together). Acceptable here; if it ever mattered, randomize *which* tier (n vs n+1) at republish time.

### Message format

```json
{ "deliveryId": "…", "eventId": "…", "endpointId": "…",
  "eventType": "order.created", "attempt": 3, "payload": { … } }
```

- `payload` rides along (immutable, saves a DB read per attempt).
- **Endpoint url/secret do NOT ride along**: messages persist in the broker; a secret rotation or url change would deliver with stale config — and secrets sitting in queue storage is a leak surface. Workers resolve config at send time via Redis cache.
- `traceparent` is injected into AMQP headers (relay) and extracted (worker) via the OTel Propagator API — trace context survives the async hop.

## Worker algorithm

```
on message m (prefetch=16, manual ack):
  1. if m.redelivered → re-read delivery status; already succeeded? ack, done   (idempotency)
  2. token = redis EVAL bucket(endpointId)
     no token → republish to defer.1s WITHOUT attempt++  → ack                  (politeness ≠ penalty)
  3. cfg = redis cache-aside(endpointId) → miss: read replica-safe? NO — primary (must be fresh)
     endpoint disabled → mark delivery dead, ack
  4. sign timestamp.body (HMAC-SHA256, current + overlapping old secret)
  5. POST, 10s timeout → record delivery_attempt row (always)
  6. 2xx                → status=succeeded, ack
     attempt ≥ 8 or 410 → status=dead (410 also disables endpoint), publish parking-lot, ack
     else               → status=queued, republish retry.tier(attempt), ack
```

Two subtleties worth internalizing:

- **Republish-then-ack, never nack-requeue for retries.** `nack(requeue:true)` puts the message back at/near the queue head → instant redelivery → hot retry loop with no backoff. The republish *is* the retry; the ack just removes the old copy.
- **Crash safety:** die anywhere before the ack and the broker redelivers — that's the v1 janitor, for free, via the broker's delivery acknowledgement model. Step 1 makes redelivery harmless.

## Redis — speed and shared state, never correctness

| Use | Pattern | Why Redis |
|---|---|---|
| Rate limiting | Token bucket as a **Lua script** (read-refill-take in one atomic step — no check-then-act race) | Workers ×N must share one bucket per endpoint; in-process buckets would multiply the limit by N |
| Endpoint config | **Cache-aside** + TTL 30s; `PATCH`/rotation deletes the key | One lookup per delivery — hot path |
| Idempotency fast-path | `SET key NX EX 86400` before touching PG | Rejects bursts of duplicates cheaply |

The invariant: **Redis can be flushed at any moment and the system stays correct** — it gets slower, never wrong. The PG unique index on `(tenant_id, idempotency_key)` remains the source of truth; the cache only short-circuits the happy path. The moment a cache becomes load-bearing for correctness, it's a database with worse durability guarantees.

## Scaling story

- **API**: stateless (no sessions, no in-memory state) → nginx round-robin, `docker compose up --scale api=3`. Stateless-ness is *the* precondition for horizontal scaling; sticky sessions are a smell.
- **Workers**: `--scale worker=4` — competing consumers; the broker balances via prefetch. No coordination code at all.
- **Relay**: 1 instance is enough; ×N is safe because the outbox claim uses `SKIP LOCKED` (and a double-publish is absorbed by consumer dedup anyway).
- **Postgres**: writes stay on the primary (single-writer is a *feature* — no write conflicts); reads fan out to replicas. App-level routing: two `DbContext` configurations (a write context → primary, a read context → replicas) injected where appropriate. (Npgsql also has multi-host connection strings with target-session-attributes routing — worth evaluating, verify the current syntax before relying on it.)
- **Replication setup**: official `postgres:16` images — replica runs `pg_basebackup` from the primary + `standby.signal` via a small init script. (The bitnami image used to make this trivial with env vars, but Broadcom moved Bitnami images to a restricted catalog in 2025 — doing it manually is also better learning.)

## Security

- **Secrets:** 32 random bytes, `whsec_` prefix, shown once. Rotation keeps the old key signing for 24h — header carries `v1=new,v1=old`, subscribers match either.
- **SSRF guard:** endpoint URLs validated at registration *and* send time — `https` only, resolve DNS, reject private/loopback/link-local ranges. A webhook sender is an SSRF machine by construction: without this, a "subscriber" pointed at `http://169.254.169.254/` reads your cloud metadata. No redirects, ever.
- **Replay window + constant-time compare:** see subscriber contract.
- **Broker hygiene:** no secrets in messages; RabbitMQ + Redis live on an internal compose network, never published ports in "prod profile".

## Observability

- **Traces (OTel):** ingest span → relay publish span → worker consume span → subscriber POST span, linked across the async hops by propagating `traceparent` through AMQP headers. Async boundaries break parent-child nesting; **span links** are the idiomatic answer.
- **Metrics:** `deliver` queue depth + retry tier depths (the real backlog signal), delivery latency histogram (p50/p95/p99), success vs dead counters, token-bucket rejections, outbox unpublished count (relay lag!), replication lag (`pg_stat_replication`).
- **Logs:** structured (Serilog), every attempt correlated by `delivery_id`/`event_id`.
- **Stack:** the `grafana/otel-lgtm` all-in-one image locally (Grafana + Tempo + Loki + Prometheus) — reuses the LGTM experience from the obs-microservices project.

## Local dev

```bash
docker compose up -d   # pg-primary, pg-replica×2, rabbitmq:4-management, redis:7, nginx, otel-lgtm
dotnet run --project src/WebhookRelay.Api      # behind nginx :8080
dotnet run --project src/WebhookRelay.Relay
dotnet run --project src/WebhookRelay.Worker
dotnet run --project samples/ChaosReceiver     # :5005

# quickstart
curl -X POST :8080/v1/endpoints -H 'X-Api-Key: dev' \
  -d '{"url":"http://chaos:5005/hook?fail=0.5&delay=500","eventTypes":["order.*"]}'
curl -X POST :8080/v1/events -H 'X-Api-Key: dev' -H 'Idempotency-Key: demo-1' \
  -d '{"type":"order.created","payload":{"orderId":42}}'
# RabbitMQ management UI: localhost:15672 — watch messages hop deliver → retry.30s → deliver
# Grafana: localhost:3000 — trace of one event end to end
```

## Testing strategy

| Layer | What | Why |
|---|---|---|
| Unit (`Core`) | HMAC round-trip + tamper; tier selection; token bucket math; SSRF URL validator (the fun one: `http://0x7f000001/`, `[::1]`, decimal IPs) | pure, fast, exhaustive |
| Integration (Testcontainers: PG + RabbitMQ + Redis) | **outbox at-least-once:** kill relay between publish and mark-published → duplicate publish → consumer dedups; **competing consumers:** 2 workers, 100 messages, zero double-sends to subscriber; **retry tier:** TTLs configurable in ms so a full retry cycle runs in seconds; **idempotent ingest** | the reliability claims must be proven, not asserted |
| Load (k6) | 1k events/min, fan-out 3, ChaosReceiver 20% fail, `--scale worker=1` vs `=4` | produces the README numbers: throughput scales ~linearly with workers; p95 ingest latency stays flat |

## Milestones

> Detailed, checkbox-tracked breakdown lives in [docs/ROADMAP.md](docs/ROADMAP.md) (9 phases). This is the summary view.

- **M0** — scaffold, compose (pg primary+replica, rabbitmq, redis, nginx, lgtm), migrations. *Demo: replication visibly working in psql.*
- **M1** — ingest API + idempotency + transactional outbox + relay with confirms. *Demo: kill relay mid-batch, restart, nothing lost.*
- **M2** — worker happy path: consume, Redis cfg cache, HMAC, ack + ChaosReceiver. *Demo: end-to-end delivery with a trace in Grafana.*
- **M3** — retry tiers, parking-lot, replay endpoint, 410 auto-disable. *Demo: ChaosReceiver at fail=1.0, watch tiers fill, fix receiver, watch drain; replay a dead one.*
- **M4** — Redis token bucket (Lua), defer queue, SSRF guard, secret rotation overlap. *Demo: rate-limited endpoint never exceeds N/s under burst.*
- **M5** — read/write split + nginx + `--scale api=3 worker=4`. *Demo: k6 numbers single vs scaled; read-your-own-writes test.*
- **M6** — dashboards (queue depth, p95, dead count, replication lag) + k6 report in README.

## Decision log

| # | Decision | Over | Because |
|---|---|---|---|
| 1 | RabbitMQ + outbox *(supersedes v1 DB-as-queue)* | keep DB-queue | Independent scaling of ingest/delivery, broker-native retries & DLQ, backpressure; DB-queue ceiling ~1–5k msg/s. Cost: dual-write problem → outbox pattern (which is half the learning value) |
| 2 | Raw `RabbitMQ.Client` | MassTransit | The exchanges/acks/prefetch/DLX primitives *are* the syllabus; MassTransit hides exactly that. At work you'd likely pick MassTransit (note: v9 moves to commercial licensing; v8 stays OSS) — knowing what it abstracts is the senior edge |
| 3 | TTL+DLX tier queues | delayed-message plugin | Plugin = extra dependency with clustering caveats; tiers are core-feature-only and interview-explainable |
| 4 | Outbox relay polling | CDC (Debezium) | Debezium is the industrial answer but a huge operational bite for a portfolio; polling relay teaches the same invariant |
| 5 | Two `DbContext` configs (read→replicas, write→primary) | one context / driver multi-host magic | Explicit read vs write contexts make routing decisions visible and testable; consistency rules live in code review, not connection-string trivia |
| 6 | Streaming replication, async | sync replication | Sync = write latency coupled to replica health; webhook reads tolerate staleness. Trade-off documented at the API layer |
| 7 | nginx LB | YARP | One config file, battle-tested, zero code. YARP listed as stretch — being .NET it's the better *learning* detour |
| 8 | Redis cache-aside + TTL | write-through / pub-sub invalidation | 30s staleness on endpoint config is acceptable (disabled endpoint stops within 30s); pub/sub invalidation is a stretch |
| 9 | Sign `timestamp.body` | body only | Replay protection free with the timestamp inside the MAC |
| 10 | **EF Core code-first** | Dapper | Industry-standard for .NET teams (stronger portfolio signal) + migrations, change tracking, and a model snapshot for free. Cost: the few hot queries (the outbox / delivery claim) drop to raw SQL via `FromSqlInterpolated` — EF owns the other 95%. *(Reverses the original v1 Dapper pick.)* |

## Stretch goals

- YARP instead of nginx (.NET-native LB, programmable)
- Pub/sub cache invalidation (config changes propagate < 1s)
- Per-endpoint circuit breaker: N consecutive failures → auto-pause + notify
- Quorum queues + 3-node RabbitMQ cluster (HA story)
- k3d deployment with HPA on queue depth (ties into obs-microservices k3d experience)
- DNS-rebinding-safe HTTP handler (pin resolved IP)
- Ordered delivery mode (serial per endpoint) — great discussion of the throughput cost
- React admin portal (full-stack credit)
