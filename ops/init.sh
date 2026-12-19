#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
umask 077
mkdir -p secrets/vk
# Only the API needs write access to the optional ChatGPT session.
if [[ ! -e secrets/chatgpt && ! -L secrets/chatgpt ]]; then
    mkdir -m 700 secrets/chatgpt
    if [[ $(id -u) == 0 && -f .env ]]; then
        uid=$(sed -n 's/^SF_UID=\([0-9]\+\)$/\1/p' .env)
        gid=$(sed -n 's/^SF_GID=\([0-9]\+\)$/\1/p' .env)
        chown "${uid:-1654}:${gid:-1654}" secrets/chatgpt
    fi
fi
# Add the independent encryption key once when upgrading from the local-only release.
ensure_vk_key() {
    if ! grep -q '^VK_TOKEN_KEY=' .env; then
        local key
        key=$(openssl rand -hex 32)
        printf '\nVK_TOKEN_KEY=%s\n' "$key" >> .env
    fi
}
if [[ -e .env || -L .env ]]; then
    ensure_vk_key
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
ensure_vk_key
echo "Created .env (owner only). Use OWNER_PASSWORD to sign in. Keep it private."
