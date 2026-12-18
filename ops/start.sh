#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
docker compose version
if [[ ! -e .env ]] && docker volume inspect socialforge_pgdata >/dev/null 2>&1; then
    echo "Found existing database volume. Restore matching .env before startup." >&2
    exit 1
fi
bash ops/init.sh
docker compose config --quiet
docker compose build api web
if ! docker volume inspect socialforge_pgdata >/dev/null 2>&1; then
    if [[ -e storage/.initialized ]]; then
        echo "Existing deployment lost its database volume. Restore the database first." >&2
        exit 1
    fi
    docker volume create socialforge_pgdata >/dev/null
fi
docker compose up -d --wait --wait-timeout 180
mkdir -p storage
touch storage/.initialized
docker compose ps
