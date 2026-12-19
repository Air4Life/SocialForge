#!/usr/bin/env bash
# The key must never appear in argv, shell tracing, diagnostics or an exported variable.
set +x
set -euo pipefail
cd "$(dirname "$0")/.."
umask 077

fail() { printf '%s\n' "$1" >&2; exit 1; }
mode=save
if [[ ${1:-} == --check ]]; then mode=check; shift; fi
suffix=
option=
label="Ключ сообщества"
if [[ ${1:-} == --stats ]]; then
    suffix=.stats
    option="--stats "
    label="Пользовательский токен с доступом к статистике группы"
    shift
fi
if [[ $# != 1 || ! $1 =~ ^[1-9][0-9]{0,15}$ ]]; then
    fail "Использование: bash ops/vk-key.sh [--check] [--stats] ЧИСЛОВОЙ_ID_ГРУППЫ"
fi
group=$1
dir=secrets/vk
file="$dir/$group$suffix.token"

# Run the checks under the same container UID and mount as the API. Never print key contents.
check_api() {
    local container source
    container=$(docker compose ps -q api) || fail "Не удалось проверить контейнер API. Проверьте доступ к Docker."
    [[ -n $container ]] || fail "API не запущен. Проверьте docker compose ps."
    source=$(docker inspect --format '{{range .Mounts}}{{if eq .Destination "/run/socialforge/vk"}}{{.Source}}{{end}}{{end}}' "$container")
    [[ -n $source ]] || fail "В API не подключён каталог ключей. Обновите установку командой bash ops/start.sh."
    [[ $source == "$(pwd -P)/$dir" || $source -ef $dir ]] ||
        fail "API использует другой каталог. Проверьте путь на сервере Docker: $source"
    docker compose exec -T api sh -ec '
        d=/run/socialforge/vk
        f="$d/$1.token"
        echo "API UID=$(id -u) GID=$(id -g)"
        [ -d "$d" ] || { echo "Каталог ключей не виден внутри API."; exit 1; }
        [ -x "$d" ] || { echo "Нет доступа к каталогу ключей. Сверьте его UID с UID API."; exit 1; }
        [ ! -L "$f" ] && [ -f "$f" ] || { echo "API не видит обычный файл $1.token. Сверьте ID и подключение каталога."; exit 1; }
        [ -r "$f" ] && ( : < "$f" ) || { echo "Ошибка открытия $1.token. Сверьте владельца файла с UID API."; exit 1; }
        [ -s "$f" ] && [ "$(stat -c %s "$f")" -le 8192 ] || { echo "Файл пуст или превышает 8192 байта."; exit 1; }
        echo "OK: API может открыть $1.token. Запросов к ВК не было."
    ' sh "$group$suffix"
}

[[ ! -L secrets && ! -L $dir ]] || fail "Каталог ключей не должен быть символической ссылкой."
if [[ $mode == check ]]; then
    echo "ID группы=$group, UID на сервере=$(id -u)"
    [[ -d $dir ]] || fail "Каталог $dir недоступен. Проверьте папку проекта и права на secrets."
    stat -c 'Каталог UID=%u GID=%g права=%a' "$dir"
    [[ -x $dir ]] || fail "Нет доступа к $dir у текущего пользователя."
    [[ ! -L $file ]] || fail "Символические ссылки на ключи запрещены."
    [[ -f $file ]] || fail "Нет $file. Сверьте номер из карточки ВК, имя файла и каталог установки."
    stat -c 'Файл UID=%u GID=%g права=%a' "$file"
    check_api
    exit 0
fi

[[ $(id -u) != 0 ]] || fail "Запустите скрипт без sudo от пользователя установки SocialForge."
mkdir -p "$dir"
[[ -w $dir && -x $dir ]] || fail "Нет доступа к $dir. Проверьте владельца каталога."
if [[ -e $file || -L $file ]]; then
    [[ -f $file && ! -L $file ]] || fail "Нельзя заменять ссылку или каталог."
    read -r -p "Заменить $file? [y/N] " answer </dev/tty
    [[ $answer == y ]] || exit 1
fi
unset token
IFS= read -rs -p "$label $group (скрытый ввод): " token </dev/tty
printf '\n'
if [[ -z $token || $token =~ [[:space:]] || ${#token} -gt 8192 ]]; then
    fail "Ожидается один ключ без пробелов."
fi
tmp=$(mktemp "$dir/.key.XXXXXXXX")
trap 'rm -f -- "$tmp"' EXIT
printf '%s' "$token" > "$tmp"
unset token
mv -fT -- "$tmp" "$file"
echo "Сохранён $file. Повторно вводить ключ для проверки не нужно."
if command -v docker >/dev/null && [[ -f compose.yaml && -f .env ]]; then
    check_api
else
    echo "После запуска API выполните bash ops/vk-key.sh --check $option$group"
fi
