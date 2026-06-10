# webhook-relay — project guide for Claude

Reliable webhook delivery service (Stripe/Svix-style), built as a backend reliability-engineering portfolio project. Producers `POST` events; the service delivers them to subscriber HTTP endpoints with **at-least-once** guarantees, HMAC signing, retries with backoff, dead-lettering, and per-endpoint rate limiting. Runs 100% locally (Docker Compose + .NET), $0 cloud spend.

## Read these first
- `README.md` — full system design: delivery guarantees, data model (DDL), v2 architecture, decision log.
- `docs/ROADMAP.md` — the 9-phase build plan and the **source of truth for "what's next"**. Each phase is a runnable vertical slice with a checklist and a "Done when".
- `docs/architecture-v2.excalidraw` — current topology + delivery state machine (v1 kept for the evolution story).

## Stack
- **.NET 10**, ASP.NET Core Minimal API.
- **EF Core 10 code-first** on **PostgreSQL 16** (Npgsql provider). snake_case columns via `EFCore.NamingConventions`.
- Later phases add: **RabbitMQ** (raw `RabbitMQ.Client`), **Redis**, Postgres **read replicas**, **nginx** LB, **OpenTelemetry** → LGTM stack.

## Project layout
- `src/WebhookRelay.Core` — domain entities (pure POCOs, **no EF/infra dependency**) + enums.
- `src/WebhookRelay.Infrastructure` — `WebhookRelayDbContext`, model config (`OnModelCreating`), migrations, `AddInfrastructure()` DI extension, design-time factory.
- `src/WebhookRelay.Api` — Minimal API host, DI wiring, health checks.
- Worker/Relay projects are added in P2/P5.

**Dependency rule:** `Api → Infrastructure → Core`; `Core` depends on nothing. Keep persistence concerns out of `Core` (persistence ignorance).

## Common commands
```bash
docker compose up -d --wait        # bring up infra (P0: Postgres only)
dotnet build
# migrations
dotnet ef migrations add <Name> --project src/WebhookRelay.Infrastructure --startup-project src/WebhookRelay.Api
dotnet ef database update         --project src/WebhookRelay.Infrastructure --startup-project src/WebhookRelay.Api
# run
dotnet run --project src/WebhookRelay.Api   # GET /healthz (liveness), GET /readyz (readiness, checks Postgres)
```

## Settled decisions — don't relitigate (full rationale in README decision log)
- **EF Core code-first.** The few hot queries EF can't model (`FOR UPDATE SKIP LOCKED` claim) use raw SQL via `FromSqlInterpolated` / `ExecuteSqlRawAsync`.
- **At-least-once** delivery; consumers dedup by `X-Event-Id`. **No** exactly-once, **no** ordering guarantee.
- **Transactional outbox** for broker publishing (not CDC). **Raw `RabbitMQ.Client`** (not MassTransit). **TTL + DLX** retry tier queues.
- `DeliveryStatus` stored as text (psql-readable); creation timestamps default to `now()` in the DB; **partial indexes** for the hot paths (idempotency, due deliveries, unpublished outbox).
- **Build order:** complete the single-node "v1" (P0–P4) before introducing the broker/scale "v2" (P5–P8).

## Conventions
- Conventional Commits (`feat:`, `fix:`, `docs:`, `chore:`).
- Tests prove the guarantees: unit (pure `Core` logic) + integration via Testcontainers (real PG/RabbitMQ/Redis). See README "Testing strategy".
- Secrets stay out of source: local dev uses the connection string in `appsettings.json`; anything real uses user-secrets / env vars.
