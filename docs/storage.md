# Хранение и восстановление

## Расположение

В каталоге проекта находятся код, локальный .env, каталог для медиа и папка с дампами. Файлы PostgreSQL расположены отдельно в постоянном Docker volume. Посмотреть путь и фактические подключения можно после старта.

```bash
docker volume inspect socialforge_pgdata --format '{{.Mountpoint}}'
docker inspect "$(docker compose ps -q db)" --format '{{json .Mounts}}'
docker inspect "$(docker compose ps -q api)" --format '{{json .Mounts}}'
```

Выбранный том предназначен для одного экземпляра SocialForge на хосте. Перед установкой второго экземпляра понадобятся другие имена проекта и тома, порт и каталоги. Не копируйте файлы активной БД из точки монтирования.

## Выбор диска

Вариант для выделенного каталога на подключённом диске Linux. Сначала убедитесь, что диск примонтирован. Команды запускаются из корня репозитория.

```bash
bash ops/init.sh
findmnt --target /mnt/data
install -d -m 750 /mnt/data/socialforge/media
```

Укажите `MEDIA_DIR=/mnt/data/socialforge/media` в .env. Пользователь, под которым работает API и Worker, задаётся SF_UID и SF_GID. По умолчанию это идентификаторы пользователя, создавшего .env. У него должна быть возможность записи в выбранную папку. Для нового пути каталог создаётся вручную, чтобы ошибка в пути не привела к созданию пустой папки на системном диске. Перед перезагрузкой хоста настройте автоматическое монтирование диска до старта Docker.

## Копии

- `bash ops/backup.sh` создаёт дамп PostgreSQL в формате pg_dump -Fc. Дамп включает карточки групп, контент-план и очередь проверок.
- Медиатеку и .env копируйте отдельно за пределы сервера. Для .env используйте зашифрованное хранилище с доступом владельца.
- Раз в месяц проверяйте восстановление. Подберите частоту копирования по допустимой потере данных. Старые дампы не удаляются автоматически.
- Перед обновлением через `bash ops/update.sh` автоматически создаётся копия базы. Плановая ротация копий на хосте пока не настроена.

## Тест восстановления в отдельной БД

Выберите проверенный собственный архив. Следующие команды создают отдельную базу со случайным именем. Рабочая БД остаётся без изменений. Проверьте запас места, восстановление расходует место на томе.

```bash
set -euo pipefail
archive=backups/REPLACE_WITH_FILENAME.dump
test -s "$archive"
target="restore_$(openssl rand -hex 6)"
docker compose exec -T db createdb -U socialforge "$target"
docker compose exec -T db pg_restore -U socialforge --exit-on-error --no-owner -d "$target" < "$archive"
docker compose exec -T db psql -U socialforge -d "$target" -c 'SELECT count(*) FROM "Communities"; SELECT count(*) FROM "Posts";'
echo "Restored database: $target"
```

Тестовая копия останется в томе. Удалять её следует отдельно после проверки имени. В рабочую базу поверх существующих записей этот сценарий ничего не восстанавливает.

## Перенос на чистый сервер

1. Скопируйте репозиторий той же версии, .env, дамп и медиа. Проверьте MEDIA_DIR, SF_UID, SF_GID и права на .env (600).
2. На новом сервере убедитесь, что тома socialforge_pgdata ещё нет и нет другого экземпляра. Выполните `docker volume create socialforge_pgdata` и `docker compose up -d --wait db`. До восстановления не запускайте API или Worker.
3. Импортируйте дамп в пустую базу командой `docker compose exec -T db pg_restore -U socialforge --exit-on-error --no-owner -d socialforge < backups/REPLACE_WITH_FILENAME.dump`.
4. Если дамп содержит подключение ВК, до запуска API проверьте ключ VK_TOKEN_KEY в .env и сбросьте восстановленную очередь. Некоторые посты могли уже уйти после снятия копии. Для схемы v2 выполните

```bash
docker compose exec -T db psql -U socialforge -d socialforge -v ON_ERROR_STOP=1 <<'SQL'
UPDATE "Posts" SET "Delivery"='unknown', "DeliveryError"='Восстановлено из копии. Сверьте со стеной ВК.'
WHERE "Delivery" IN ('queued','sending');
UPDATE "Communities" SET "VkMode"='manual', "NextSync"=NULL;
SQL
```

5. Выполните `bash ops/start.sh` и проверьте число групп, публикации и ближайшие запуски. Сохраните исходные копии до завершения проверки.
