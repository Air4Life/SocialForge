#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
test -s .env
git diff --quiet && git diff --cached --quiet || { echo "Tracked files changed. Stopping."; exit 1; }
bash ops/backup.sh
git pull --ff-only
exec bash ops/start.sh
