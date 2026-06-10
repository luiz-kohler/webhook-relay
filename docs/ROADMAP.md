# webhook-relay — Implementation Roadmap

How to build this without drowning. Nine phases, each a **vertical slice** that leaves you with software you can run and demo. Do them in order; don't skip ahead.

## How this is cut (and why)

**Principle 1 — vertical slices, not horizontal layers.** Each phase delivers a thin *end-to-end* capability (request → DB → effect you can observe), not "all the data layer." You always have a runnable system; integration risk is spread across phases instead of detonating at the end.

**Principle 2 — walking skeleton first.** Phase 0 gets the thinnest possible path working (app boots, talks to Postgres, answers a health check) before any feature. Everything after hangs on that skeleton.

**Principle 3 — build the simple core, then graduate it.** Phases 1–4 build a *complete, correct, single-node* webhook service using Postgres as the queue (the "v1" in the design docs). Phases 5–8 then introduce RabbitMQ, Redis, replicas, and scale-out (the "v2"). You reuse most of the delivery code when you migrate — the signing, POSTing, failure classification, and attempt logging don't change; only *how work is claimed and scheduled* does. This path makes you **feel** the dual-write problem firsthand instead of taking it on faith.
  - *Alternative considered:* jump straight to RabbitMQ+outbox in phase 2. Rejected for learning — you'd be wiring a broker before you understand what it's replacing. (If you ever rebuild this for speed, that's the path. Not now.)

**Principle 4 — instrument before you distribute.** Observability (phase 4) lands *before* the broker/scaling work, because you'll need traces and queue-depth metrics to debug everything after it. Flying blind into a distributed system is how you lose a weekend.

**Principle 5 — bring up infrastructure incrementally.** Don't `docker compose up` the whole stack on day one. Each phase adds only the containers it needs (use compose *profiles*). Postgres in P0; RabbitMQ in P5; Redis in P6; replicas + nginx in P7. A 6-container compose you don't understand yet is a debugging tax.

## How to use this file

- **One phase at a time.** Open the phase, do the checklist, hit the "Done when," then stop and demo it to yourself.
- **Each phase ends with a checkpoint:** a git commit/tag + a thing you can *show*. These double as portfolio talking points ("here's the commit where retries started working").
- **After each phase, make the flashcards** for that phase's concept (your Obsidian/SR layer) while it's fresh.
- Check the boxes as you go. This file is the single source of truth for "what's next"; it expands the Milestones list in the README.

**Effort estimates** are in *focused sessions* (~2–4h each), rough — they exist to flag the heavy phases (5 and 7), not to schedule you.

---

## Phase 0 — Walking skeleton  ·  ~1–2 sessions
**Goal:** the app boots, connects to Postgres, and answers `GET /healthz`. Nothing else.
**Concept:** *walking skeleton* — the thinnest slice that exercises every layer end-to-end, so the scary integration (does my app actually reach the DB?) is solved first.

- [ ] Solution + projects: `Api`, `Core` (pure domain, no I/O — entities live here), `Infrastructure` (EF Core code-first + Npgsql, DbContext + migrations). Worker/Relay projects get added in P2/P5.
- [ ] `docker-compose.yml` with **Postgres 16 only**.
- [ ] EF Core **code-first** migrations: model the entities, `dotnet ef migrations add InitialCreate`, apply with `dotnet ef database update`. You still *see* the generated DDL in the migration file — and get a model snapshot + rollback for free. (A design-time `IDesignTimeDbContextFactory` lets the tooling build migrations without booting the API host.)
- [ ] `GET /healthz` (liveness) and `GET /readyz` (can it reach Postgres?).
- [ ] `appsettings` + connection string wired through DI.

**Done when:** `docker compose up -d` then `dotnet run`, and `curl /readyz` returns 200 only when Postgres is up.
**Checkpoint:** tag `p0-skeleton`.

---

## Phase 1 — Ingestion: idempotency + transactional fan-out  ·  ~2–3 sessions
**Goal:** `POST /v1/events` validates, dedups, and writes the event + one delivery row per matching endpoint — atomically. No delivery happens yet.
**Concept:** *idempotency* (same key twice = one effect) and *transactional fan-out* (event + N deliveries commit together, all-or-nothing).

- [ ] Schema: `tenants`, `endpoints`, `events`, `deliveries` (status starts `pending`/`queued`).
- [ ] `POST /v1/endpoints` (returns the signing secret **once**), `GET /v1/endpoints`.
- [ ] `POST /v1/events`: validate, then in **one transaction** insert the event and the fan-out delivery rows.
- [ ] Idempotency: `UNIQUE(tenant_id, idempotency_key)`; on conflict return the existing event id, don't re-fan-out.
- [ ] Event-type matching (`order.*` globs → which endpoints get a row).
- [ ] API-key auth middleware (static per-tenant key is fine).

**Done when:** posting the same `Idempotency-Key` twice yields **one** event and **N** delivery rows (verify in psql); a new key fans out fresh rows.
**Concept resource:** [Svix — Idempotency & Deduplication](https://www.svix.com/resources/webhook-university/reliability/idempotency-and-deduplication/).
**Checkpoint:** tag `p1-ingest`.

---

## Phase 2 — Delivery core: claim, sign, POST  ·  ~3 sessions
**Goal:** a `BackgroundService` picks up pending deliveries and actually delivers them to a real endpoint, signed. **First time it works end-to-end.**
**Concept:** *atomic claim* (`FOR UPDATE SKIP LOCKED`) so two workers never grab the same row, and *HMAC signing* so receivers can trust the payload.

- [ ] `samples/ChaosReceiver`: a subscriber that verifies the HMAC signature and dedups by `X-Event-Id`. Add `?fail=` / `?delay=` knobs now — you'll need them in P3.
- [ ] Worker loop: claim a batch with `SELECT … FOR UPDATE SKIP LOCKED` → `UPDATE … RETURNING`. (EF owns the model, so run this one hot query as raw SQL via `FromSqlInterpolated` / `ExecuteSqlRawAsync` — EF doesn't model `SKIP LOCKED`.)
- [ ] HMAC-SHA256 over `"{timestamp}.{rawBody}"`; attach `X-Event-Id`, `X-Timestamp`, `X-Signature`.
- [ ] `HttpClient` via `IHttpClientFactory` (avoid socket exhaustion), 10s timeout.
- [ ] 2xx → `succeeded`. (Failure handling is the *next* phase — keep this one happy-path.)
- [ ] Constant-time signature compare in the receiver (`CryptographicOperations.FixedTimeEquals`).

**Done when:** post an event → ChaosReceiver receives it, signature verifies, delivery flips to `succeeded`.
**Concept resource:** [PG Casts — SKIP LOCKED](https://www.pgcasts.com/episodes/the-skip-locked-feature-in-postgres-9-5).
**Checkpoint:** tag `p2-delivery` — **demo: a webhook delivered and verified.**

---

## Phase 3 — Failure handling: retry, backoff, DLQ  ·  ~3 sessions
**Goal:** failures retry with exponential backoff + jitter, give up into a dead-letter state after a cap, and can be replayed. After this you have a *complete, correct single-node service* (this is "v1 done").
**Concept:** *backoff + jitter* (spread retries to avoid a thundering herd), *poison-message handling* (a permanently-failing message must not block or crash anything), *visibility timeout* (a claim is a lease that expires).

- [ ] `delivery_attempts` append-only log (code, error, latency per try).
- [ ] Retry: on failure, `attempt_count++`, set `next_attempt_at = now + 30s·2^n ± jitter`; cap 8 → `dead`.
- [ ] Failure classification: timeout/5xx/429 → retry; 410 → dead + disable endpoint; never follow 3xx.
- [ ] **Janitor:** reset rows stuck in `delivering` past a timeout (recovers from a worker that died mid-flight).
- [ ] `try/catch` per delivery so one poison row can't crash the loop.
- [ ] `GET /v1/deliveries?status=dead` and `POST /v1/deliveries/{id}/replay`.

**Done when:** set ChaosReceiver to `fail=1.0`, watch a delivery retry on schedule then go `dead`; fix the receiver; replay it → `succeeded`. Kill the worker mid-`delivering` → janitor reclaims it.
**Concept resource:** [AWS — Exponential Backoff and Jitter](https://aws.amazon.com/blogs/architecture/exponential-backoff-and-jitter/).
**Checkpoint:** tag `p3-reliability` — **this is a shippable webhook service.** Good place to pause.

---

## Phase 4 — Observability baseline  ·  ~2 sessions
**Goal:** structured logs, traces, and metrics for the single-node service — *before* you add distributed complexity.
**Concept:** *correlation* (one id threads logs/traces across components) and *the three pillars* (logs, metrics, traces). Instrument now so the broker/scaling phases are debuggable.

- [ ] Serilog structured logging; every attempt logs `delivery_id`/`event_id`.
- [ ] OpenTelemetry traces: span for ingest, span for each delivery attempt.
- [ ] Metrics: queue depth (pending due now), delivery latency histogram, success/dead counters.
- [ ] Add the `grafana/otel-lgtm` all-in-one container to compose; point OTel at it.
- [ ] One Grafana dashboard: queue depth + p95 latency + dead count.

**Done when:** you can open Grafana and see a trace for one event and a live queue-depth graph.
**Note:** reuses the LGTM experience from your obs-microservices project — lean on that.
**Checkpoint:** tag `p4-observability`.

---

## Phase 5 — The broker migration: outbox + RabbitMQ  ·  ~4–5 sessions  ⚠️ heaviest phase
**Goal:** delivery work now flows through RabbitMQ. Ingest writes an **outbox** row in the same transaction; a **relay** publishes to RabbitMQ; the worker **consumes and acks** instead of polling. Retries become TTL+DLX queue tiers.
**Concept:** the *dual-write problem* (you can't atomically write a DB *and* publish to a broker) and its fix, the *transactional outbox*; *publisher confirms*; *consumer acks* as crash recovery; *dead-letter exchange* retry tiers.

- [ ] Add `outbox` table; ingest writes `event` + `deliveries` + `outbox` in one tx.
- [ ] **Outbox relay** (`BackgroundService`): claim unpublished rows (`SKIP LOCKED` survives here!), publish with **publisher confirms**, mark published. Retention job for old rows.
- [ ] RabbitMQ in compose (`rabbitmq:4-management`). Topology: `webhooks` exchange, `deliver` queue, `retry.30s…retry.64m` tiers (each `x-message-ttl` + DLX back to `deliver`), `parking-lot` DLQ.
- [ ] Refactor worker: consume `deliver` (prefetch=16, manual ack); on failure **republish to the retry tier then ack** (never `nack(requeue)` — that's a hot loop with no backoff).
- [ ] Redelivery safety: on a redelivered message, re-check delivery status first (idempotent consume).
- [ ] Retire `next_attempt_at` and the janitor — the broker owns scheduling and redelivery now.
- [ ] Propagate `traceparent` through AMQP headers so traces survive the async hop (span links).

**Done when:** kill the relay mid-batch and restart → nothing lost, no duplicates survive the consumer. In the RabbitMQ UI, watch a failed message hop `deliver → retry.30s → deliver`.
**Concept resources:** [microservices.io — Transactional Outbox](https://microservices.io/patterns/data/transactional-outbox.html) · [RabbitMQ — Dead Letter Exchanges](https://www.rabbitmq.com/docs/dlx) · [RabbitMQ delay+DLX walkthrough](https://medium.com/@kiennguyen88/rabbitmq-delay-retry-schedule-with-dead-letter-exchange-31fb25a440fc).
**Checkpoint:** tag `p5-broker` — **demo: the v1→v2 leap.**

---

## Phase 6 — Redis: distributed rate limiting + cache  ·  ~2–3 sessions
**Goal:** per-endpoint rate limiting that works correctly across *many* workers, plus an endpoint-config cache.
**Concept:** *atomic compute on shared state* (a token bucket as a Lua script — read-refill-take in one indivisible step, no check-then-act race), and *cache-aside*. The invariant: **Redis is for speed, never correctness** — flush it and the system gets slower, never wrong.

- [ ] Redis in compose (`redis:7`).
- [ ] Token bucket as a **Lua script** (atomic), one bucket per endpoint, capacity = `rate_per_sec`.
- [ ] No token → republish to a `defer.1s` queue **without** incrementing attempt count (politeness ≠ a failed attempt).
- [ ] Endpoint config **cache-aside** (TTL 30s); `PATCH`/rotate deletes the key.
- [ ] (Confirm the idempotency source of truth stays the Postgres unique index — Redis is only a fast-path.)

**Done when:** point a burst of events at an endpoint with `rate_per_sec=5`; observed delivery rate never exceeds 5/s, and excess is deferred (not failed).
**Concept resource:** Hussein Nasser on rate limiting/queues — [youtube.com/@hnasr](https://www.youtube.com/@hnasr).
**Checkpoint:** tag `p6-redis`.

---

## Phase 7 — Horizontal scale + read/write split  ·  ~3–4 sessions  ⚠️ heavy
**Goal:** run multiple API and worker instances behind a load balancer; route reads to Postgres replicas and writes to the primary.
**Concept:** *statelessness as the precondition for scaling* (no sticky sessions); *read/write splitting*; *replication lag* and *read-your-own-writes consistency*.

- [ ] Confirm API + worker are truly stateless (no in-memory state that two instances would disagree on).
- [ ] nginx in compose as LB; `docker compose up --scale api=3 --scale worker=4`.
- [ ] Postgres **read replicas** (×2) via streaming replication (manual `pg_basebackup` + `standby.signal` init).
- [ ] Two `NpgsqlDataSource`: `IWriteDb` → primary, `IReadDb` → replicas. Route GETs to read, writes to primary.
- [ ] Handle **read-your-own-writes**: GET-by-id of a just-written resource goes to primary (else a lagging replica 404s); dashboards/lists accept staleness.
- [ ] Add replication-lag to metrics (`pg_stat_replication`).

**Done when:** scaled to 4 workers, throughput rises ~linearly and zero double-deliveries occur; a POST-then-immediate-GET test never 404s.
**Concept resource:** *Designing Data-Intensive Applications*, Ch. 5 (replication & lag).
**Checkpoint:** tag `p7-scale`.

---

## Phase 8 — Hardening + load report  ·  ~2–3 sessions
**Goal:** close the security gaps and produce the numbers that make this a portfolio piece.
**Concept:** *SSRF* (a webhook sender is an SSRF machine by construction), *secret rotation with overlap*, *load testing as evidence*.

- [ ] **SSRF guard:** validate endpoint URLs at registration *and* send time — `https` only, resolve DNS, reject private/loopback/link-local ranges.
- [ ] Secret rotation: `rotate-secret` keeps the old key valid 24h; sign with both (`v1=new,v1=old`).
- [ ] Replay-window check + constant-time compare documented and tested in the receiver.
- [ ] k6 load test: 1k events/min, fan-out 3, 20% failure; capture single-worker vs scaled numbers.
- [ ] Write the results into the README (throughput, p95 ingest latency, time-to-drain).

**Done when:** the SSRF validator rejects `http://169.254.169.254/`, `http://0x7f000001/`, `[::1]`; the README has real load numbers.
**Concept resources:** [Svix — Security best practices](https://www.svix.com/resources/webhook-best-practices/security/) · [Svix — Retries](https://www.svix.com/resources/webhook-best-practices/retries/).
**Checkpoint:** tag `p8-hardened` — **the project is portfolio-ready.**

---

## Dependency map

```
P0 skeleton
 └─ P1 ingest ── P2 delivery ── P3 reliability ──┬─ P4 observability
                                                 │
            (complete single-node service = v1)  │
                                                 └─ P5 broker ── P6 redis ── P7 scale ── P8 harden
                                                       (the v2 build-out)
```

P0→P3 is a strict chain. P4 can come slightly before or after P5's start, but *do it before P5 finishes* — you'll want the traces. P6/P7 both depend on P5 but are independent of each other (could swap order). P8 last.

## Stretch (post-P8, pick by interest)
YARP instead of nginx · pub/sub cache invalidation · per-endpoint circuit breaker · quorum queues + RabbitMQ cluster · k3d + HPA on queue depth · ordered-delivery mode · React admin portal. (Full list in the README.)
