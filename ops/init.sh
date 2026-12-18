#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
umask 077
if [[ -e .env || -L .env ]]; then
    echo ".env already exists. Existing credentials preserved."
    exit 0
fi
if [[ $(id -u) == 0 ]]; then
    echo "Run setup as the user who will own the media directory, not root." >&2
    exit 1
fi
command -v openssl >/dev/null
db=$(openssl rand -hex 32)
owner=$(openssl rand -hex 24)
mkdir -p storage/media
set -o noclobber
printf '%s\n' "DB_PASSWORD=$db" "OWNER_PASSWORD=$owner" 'SF_BIND=127.0.0.1' 'SF_PORT=8787' 'SF_HTTPS=false' 'MEDIA_DIR=./storage/media' "SF_UID=$(id -u)" "SF_GID=$(id -g)" > .env
echo "Created .env (owner only). Use OWNER_PASSWORD to sign in. Keep it private."
