# Rust Services (Parallel Implementation)

Rust port of the .NET URL shortener microservices (`Links`, `Redirect`, `Analytics`), designed to be wire-compatible with `Shortener.Contracts` (PascalCase RabbitMQ events), Redis (`readmodel:link:{code}`), and `Shortener.Gateway` (`X-User-Id` header + camelCase HTTP JSON).

## Crates

- `crates/shortener-contracts`: Shared `LinkCreated`, `LinkDeleted`, `LinkClicked` events, RabbitMQ constants, and `ProblemDetails` error response.
- `crates/shortener-links-api` (default port `5101`): `POST /links`, `GET /links/{code}`, `DELETE /links/{code}`, `POST /links/backfill`, plus transactional outbox dispatcher.
- `crates/shortener-redirect-api` (default port `5102`): `GET /{code}` (`302 Found`), Redis read-model consumer, bounded channel click publisher.
- `crates/shortener-analytics-api` (default port `5103`): `GET /analytics/{code}`, idempotent click consumer, and link-owner projection consumer.

## Environment Variables

| Service | Variables |
|---|---|
| `shortener-links-api` | `PORT` (`5101`), `DATABASE_URL` (`postgres://postgres:postgres@localhost:5432/linksdb`), `RABBITMQ_URL` (`amqp://guest:guest@localhost:5672/%2f`) |
| `shortener-redirect-api` | `PORT` (`5102`), `REDIS_URL` (`redis://127.0.0.1:6379`), `RABBITMQ_URL` |
| `shortener-analytics-api` | `PORT` (`5103`), `DATABASE_URL` (`postgres://postgres:postgres@localhost:5432/analyticsdb`), `RABBITMQ_URL` |

## Build & Test

```powershell
cargo test --workspace
cargo run -p shortener-links-api
cargo run -p shortener-redirect-api
cargo run -p shortener-analytics-api
```
