# Resilient Microservices (.NET 8)

An SRE-oriented reference for building **resilient ASP.NET Core Web APIs**: three small services that
demonstrate how to *degrade gracefully* instead of failing when a dependency misbehaves, and how to make
that behaviour observable, testable and deployable.

```
            ┌────────────────────────────  X-Api-Key, X-Correlation-Id, W3C traceparent ─────────────────────────┐
 client ──► │ OrderService ──(read, resilient HttpClient + fallback)──► CustomerService  (+ chaos fault injection)│
            │      │                                                                                              │
            │      └──(write, in-process outbox, idempotent POST, retry)──► NotificationService (Idempotency-Key)  │
            └────────────────────────────────────────────────────────────────────────────────────────────────────┘
 every service:  /health/live  /health/ready  /metrics   ·  JSON logs  ·  OTLP traces  ·  problem+json errors
```

## Quick start

```bash
dotnet test                          # 38 integration tests, no external dependencies

# run locally (three terminals; Development enables Swagger + chaos)
dotnet run --project CustomerService      # http://localhost:5294/swagger
dotnet run --project NotificationService  # http://localhost:5227/swagger
dotnet run --project OrderService         # http://localhost:5186/swagger

# or the whole stack incl. Prometheus (:9090) and Jaeger (:16686)
docker compose up --build
```

## Try the resilience behaviour

```bash
curl localhost:5186/api/orders/7261                       # healthy: customerStatus "Found"

# break the Customer service at runtime (only exists when Chaos:Enabled=true)
curl -X PUT localhost:5294/api/chaos -H 'content-type: application/json' -d '{"mode":"PermanentFailure"}'
curl localhost:5186/api/orders/7261   # 200 OK, customerStatus "Degraded", degradedReason "http-500" -> then "circuit-open"

curl -X PUT localhost:5294/api/chaos -H 'content-type: application/json' -d '{"mode":"Latency","latencyMs":30000}'
curl -X PUT localhost:5294/api/chaos -H 'content-type: application/json' -d '{"mode":"TransientFailure","failureRate":0.5}'
curl -X PUT localhost:5294/api/chaos -H 'content-type: application/json' -d '{"mode":"None"}'   # heal
```

If `Security:ApiKey` is configured, add `-H 'X-Api-Key: <key>'` (docker compose uses `local-dev-key-change-me`).

## API

| Service | Endpoint | Notes |
|---|---|---|
| Order | `GET /api/orders/{id}` | Order enriched with the customer name. **Never fails because Customer is down** – returns `customerStatus: Degraded` + `degradedReason` (`http-5xx`, `timeout`, `circuit-open`, `bulkhead-full`, `unreachable`). |
| Order | `POST /api/orders` | Creates an order (201). Does not depend on other services; a notification is queued in an outbox. |
| Customer | `GET /api/customers/{code}` | 200 / 404 (problem+json). |
| Customer | `GET/PUT /api/chaos` | Fault injection: `None`, `Latency`, `TransientFailure`, `PermanentFailure`. **404 unless `Chaos:Enabled`.** |
| Notification | `POST /api/notifications` | Requires `Idempotency-Key`. 202 first time, 200 + `Idempotent-Replayed: true` on replay. |
| all | `/health/live`, `/health/ready`, `/metrics` | Anonymous, exempt from rate limiting. |

## Resilience design

**Outbound calls from Order** use `Microsoft.Extensions.Http.Resilience` (Polly v8). The pipeline order matters
(outermost first), and is tuned per dependency under `Resilience:*` in `appsettings.json`:

| # | Strategy | Customer (read) | Why |
|---|---|---|---|
| – | **Fallback** (in `CustomerClient`) | degraded result | Caller still gets the order. |
| 1 | **Bulkhead** (concurrency limiter) | 20 concurrent, 10 queued | One slow dependency can't eat all threads/sockets. |
| 2 | **Total timeout** | 10 s | Hard upper bound for the whole call incl. retries. |
| 3 | **Retry** | 3×, exponential backoff + jitter | Rides out blips without synchronised retry storms; only for transient errors (5xx/408/429/network) – 404 is *not* retried. |
| 4 | **Circuit breaker** | opens at ≥50 % failures over ≥10 calls / 30 s, 15 s break | Fail fast and give the dependency room to recover. |
| 5 | **Attempt timeout** | 2 s | Bounds each try. |

Other decisions worth knowing:
- **Policies are created once per `HttpClient` by the factory** (not per request) so breaker/bulkhead state is actually shared.
- **Everything is async and cancellation-aware**: no `.Result`; the Customer chaos delay honours `RequestAborted`, so a caller that timed out frees the server thread.
- **Retries on POST are safe only because of idempotency**: Order sends `Idempotency-Key: order-created-{id}`; Notification de-duplicates.
- **Writes are decoupled**: order creation → in-process bounded `Channel` → background dispatcher. A dead Notification service cannot fail or slow order creation. *Limitation:* the outbox is in memory (lost on crash). Use a transactional outbox table or a broker where notifications must never be lost. The dispatcher drains on graceful shutdown.
- **Readiness vs liveness**: liveness never checks dependencies (a failing liveness probe restarts the pod, which would turn a dependency outage into a restart storm). Readiness reports a down dependency as **Degraded (HTTP 200)** because the service can still serve through its fallback; make a dependency fatal by registering it with `HealthStatus.Unhealthy`.

## Cross-cutting platform (`BuildingBlocks`)

One `AddServiceDefaults()` / `UseServiceDefaults()` gives every service:
structured **Serilog** logs (readable in Development, one JSON object per line otherwise) with `CorrelationId`/`TraceId`;
**OpenTelemetry** traces + metrics (ASP.NET Core, HttpClient, runtime, Polly, rate limiter, custom `orders.*`) exported to
Prometheus (`/metrics`) and, when `OTEL_EXPORTER_OTLP_ENDPOINT` is set, OTLP;
**RFC 7807 problem+json** for all errors (no stack traces outside Development);
**per-client rate limiting** (429 + `Retry-After`); **server request deadline** (504);
**correlation-id** propagation (validated, echoed, forwarded downstream); **API-key authentication**
(fallback policy – every endpoint except probes/metrics requires it once `Security:ApiKey` is set);
graceful shutdown (30 s); Swagger (Development or `Swagger:Enabled`).

Useful signals: `orders_customer_lookups_total{status,reason}` (degradation rate), `orders_notifications_total{outcome}`,
Polly `resilience.polly.*` (retries, breaker state, rejections), `http_server_request_duration_seconds`, ASP.NET rate limiter metrics.

## Configuration

| Key | Default | Purpose |
|---|---|---|
| `Security:ApiKey` | *(empty = open, warns at startup)* | Shared secret for `X-Api-Key`. **Set it everywhere except local dev.** |
| `Security:RedirectToHttps` | `false` | Enable only if TLS terminates in the app (normally the ingress does it). |
| `Services:Customer:BaseUrl`, `Services:Notification:BaseUrl` | localhost dev ports | Validated at startup. |
| `Resilience:Customer:*`, `Resilience:Notification:*` | see `appsettings.json` | Pipeline tuning (binds to `HttpStandardResilienceOptions`). Missing section = startup failure (fail fast). |
| `RateLimiting:PermitLimit` / `WindowSeconds` | 100 / 10 | Per client IP. |
| `RequestTimeout:Seconds` | 30 | Server-side deadline. |
| `Chaos:Enabled` | `false` (`true` in Development) | Fault-injection switch. **Never enable in production.** |
| `OTEL_EXPORTER_OTLP_ENDPOINT` | unset | Enables OTLP export. |

Environment variables use `__`, e.g. `Services__Customer__BaseUrl`.

## Operations

- **Kubernetes**: `deploy/k8s` (kustomize) – 2 replicas, zero-downtime rolling updates, startup/liveness/readiness probes, `preStop` + 45 s grace period, PDB, HPA, non-root read-only containers, topology spread.
  Create the secret first: `kubectl create secret generic platform-api-key --from-literal=api-key="$(openssl rand -hex 32)"`, set real image names, then `kubectl apply -k deploy/k8s`.
- **CI** (`.github/workflows/ci.yml`): build + test (NuGet vulnerability audit fails the build), Docker image build, manifest validation. `trivy.yml` runs Trivy + Gitleaks.
- **Suggested SLOs** to start from (tune with real traffic): Order `GET` availability 99.9 % (success = non-5xx; degraded responses count as success *but* alert on `degraded` ratio > 5 % for 10 min), p99 latency < 500 ms; alert on breaker `open` > 2 min and on notification `dropped` > 0.

## Layout

```
BuildingBlocks/        shared platform (logging, telemetry, health, errors, rate limit, auth, correlation)
OrderService/          resilient consumer (typed clients, pipelines, fallback, outbox)
CustomerService/       dependency with chaos injection
NotificationService/   idempotent intake
tests/                 xUnit integration tests (WebApplicationFactory + scriptable downstream stubs)
deploy/                Kubernetes manifests, Prometheus config
```

## Known limitations / next steps

- In-memory repositories and outbox (demo persistence).
- API-key auth is a baseline; use JWT / mTLS (or a service mesh) for production.
- No distributed rate limiting (limits are per instance).
- Container images and Kubernetes manifests are validated statically in CI but not deployed by it.
