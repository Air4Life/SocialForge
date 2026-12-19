#!/usr/bin/env bash
# Read only from the terminal. Never pass the key in arguments or export it.
set +x
set -euo pipefail
cd "$(dirname "$0")/.."
umask 077
if [[ $# != 1 || ! $1 =~ ^[1-9][0-9]{0,15}$ ]]; then
    echo "Usage: bash ops/vk-key.sh NUMERIC_GROUP_ID" >&2
    exit 1
fi
mkdir -p secrets/vk
file="secrets/vk/$1.token"
if [[ -e "$file" || -L "$file" ]]; then
    read -r -p "Replace existing key for group $1? [y/N] " answer </dev/tty
    [[ "$answer" == y ]] || exit 1
fi
read -rs -p "VK community key for $1 (hidden): " token </dev/tty
printf '\n'
if [[ -z "$token" || "$token" =~ [[:space:]] || ${#token} -gt 8192 ]]; then
    echo "Invalid key format" >&2
    exit 1
fi
tmp=$(mktemp secrets/vk/.key.XXXXXXXX)
trap 'rm -f -- "$tmp"' EXIT
printf '%s' "$token" > "$tmp"
unset token
mv -fT -- "$tmp" "$file"
echo "Saved locally. Verify the key in SocialForge before use."
