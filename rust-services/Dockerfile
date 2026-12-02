FROM rust:bookworm AS builder

WORKDIR /app
COPY Cargo.toml ./
COPY crates ./crates

RUN cargo build --release --workspace

FROM debian:bookworm-slim AS runtime

RUN apt-get update \
    && apt-get install -y --no-install-recommends ca-certificates libssl3 \
    && rm -rf /var/lib/apt/lists/*

COPY --from=builder /app/target/release/shortener-links-api /usr/local/bin/shortener-links-api
COPY --from=builder /app/target/release/shortener-redirect-api /usr/local/bin/shortener-redirect-api
COPY --from=builder /app/target/release/shortener-analytics-api /usr/local/bin/shortener-analytics-api

CMD ["shortener-links-api"]
