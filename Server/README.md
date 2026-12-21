# Server — сервер реального времени Chum Catch

Авторитетный сервер «комнаты»: ловцы рядом друг с другом ходят и делают рывки по сети. Клиент шлёт только ввод
(направление, бег, рывок). Где стоит ловец и разрешён ли рывок, решает сервер. У комнаты есть свой мир — чамы,
алтари и кратеры, — который сервер реплицирует каждому клиенту с оптимизациями на выбор клиента (ПР5).
В ПР7 сервер публикует комнату в каталоге сессий и разворачивается в Docker на VPS.

```
Server/
  src/ChumCatch.Net/            сборка общего сетевого кода из Packages/com.chumcatch.net (тот же код у Unity-клиента)
  src/ChumCatch.Realtime/       UDP-сервер: RealtimeServer (комната, проверки), Program (запуск и параметры)
    Replication/                RoomWorld (мир из сида), SpatialGrid (сетка 64 м), WorldReplicator (что слать
                                каждому клиенту), NetProfiler (профиль трафика), ReplicationBench (стенд сравнения)
    Sessions/                   SessionPublisher: публикация сессии в каталоге (POST, heartbeat, DELETE, повтор после 404)
  src/ChumCatch.Directory/      HTTP-каталог сессий ПР7: SessionStore, DirectoryServer (TcpListener), Program (TTL, токен)
  tools/ChumCatch.NetBots/      боты: настоящие клиенты с предсказанием, управляемые скриптом
  tests/ChumCatch.Realtime.Tests/  тесты: клиент против сервера через эмулированную сеть
  deploy/                       служба systemd, скрипт выкладки, Dockerfile и compose для ПР7
```

Общий код клиента и сервера лежит в [`Packages/com.chumcatch.net`](../Packages/com.chumcatch.net):

| Папка | Что внутри |
|-|-|
| `Runtime/Protocol` | заголовок пакета (тип, номер, длина), типы пакетов, сообщения, чтение и запись |
| `Runtime/Sim` | `CatcherMotor` — шаг движения и проверка рывка, одинаковые на клиенте и сервере |
| `Runtime/Transport` | UDP-сокет, сеть в памяти для тестов, `NetEmulator` (задержка, разброс, потери) |
| `Runtime/Client` | `NetClient` — предсказание, сохранённые ходы, сверка с повтором вводов, интерполяция чужих; `NetWorld` — объекты мира на клиенте, слияние по полям, экстраполяция |
| `Runtime/Replication` | флаги оптимизаций, состояние объекта, квантование, формат пакета WORLD |
| `Runtime/Sessions` | `SessionInfo`, `SessionFilter`, `SessionBrowser` — общий контракт и автомат жизненного цикла сессии ПР7 |

## Запуск

```powershell
dotnet run --project Server/src/ChumCatch.Realtime -- --port 9000
```

Параметры: `--send-rate 20` (состояний в секунду), `--origin lat,lng` (центр комнаты; без него комната
центрируется на первом вошедшем), `--lag`, `--in-lag`, `--lag-variance`, `--loss`, `--in-loss` (эмуляция плохой сети
на стороне сервера), `--world-seed`, `--chums`, `--altars`, `--craters` (мир комнаты).

ПР7: `--max-players 4` (вместимость комнаты), `--directory-url http://host:8080` (включить публикацию сессии),
`--advertise-host <VPS>` и `--advertise-port 9000` (адрес, который получат клиенты из каталога), `--session-id`,
`--session-name`, `--map-name`, `--game-mode`, `--project-tag`, `--build-id`, `--heartbeat-ms 1000`. Токен записи
передаётся через `--directory-token` или переменную окружения `CHUMCATCH_DIRECTORY_TOKEN`. Без `--directory-url`
сервер работает как раньше — без публикации.

Профиль трафика (аналог `netprofile`): `--profile отчёт.md --profile-seconds 60 --profile-players 8 --profile-exit` —
когда в комнате соберётся 8 игроков, сервер выждет 5 с (`--profile-warmup`), 60 с считает трафик и пишет Markdown-отчёт:
байты по типам пакетов, видам объектов и полям, самые тяжёлые объекты, время репликации, всё — по наборам флагов.

Стенд сравнения оптимизаций (без сети, модельные часы): `--bench [--bench-players 8] [--bench-seconds 20]
[--bench-lag 40] [--bench-loss 2] [--profile таблица.md]`.

Боты (второй игрок для показа на одном телефоне или нагрузка):

```powershell
dotnet run --project Server/tools/ChumCatch.NetBots -- --host <адрес-сервера> --count 3
```

Для замеров репликации: `--roam` (бродят по комнате прямыми отрезками), `--spread 60` (появляются в 60 м друг от
друга), `--seed 7` (тот же сценарий), `--replication none|all|Relevancy,Delta,…` (какие оптимизации просить).

## ПР7: каталог сессий и Docker

`ChumCatch.Directory` — HTTP/JSON-каталог на `TcpListener` (TCP 8080): `GET /health`,
`GET /sessions?projectTag=&buildId=&mapName=&gameMode=&includeFull=`, `GET /sessions/{id}`, `POST /sessions`,
`PUT /sessions/{id}`, `DELETE /sessions/{id}`. Чтение открыто для метаданных комнат, запись требует заголовок
`X-Session-Token` (сравнение за постоянное время); тело запроса — до 8192 байт; запись живёт 15 с и продлевается
heartbeat-сервера. Сервер с `--directory-url` публикует сессию при старте, обновляет занятость, перерегистрируется
после `404` (перезапуск каталога или TTL) и удаляет запись по SIGTERM.

Сборка образов и запуск compose (на VPS только запуск, сборка — локально или в CI):

```bash
docker build -f Server/deploy/Dockerfile --target realtime  -t chumcatch-realtime:pr7  .
docker build -f Server/deploy/Dockerfile --target directory -t chumcatch-directory:pr7 .
cp Server/deploy/chumcatch.env.example /opt/chumcatch/chumcatch.env   # DIRECTORY_TOKEN и ADVERTISE_HOST, chmod 600
docker compose --env-file /opt/chumcatch/chumcatch.env -f Server/deploy/compose.yaml up -d
```

В compose опубликованы только `9000/udp` и `8080/tcp`; оба контейнера работают от `10001:10001`, корневая ФС
read-only, `cap_drop: ALL`, `no-new-privileges`, лимиты памяти и pid, логи json-file 5 МБ × 3,
`restart: unless-stopped`, `stop_grace_period: 8s`. Ключ сервера лежит в томе `/var/lib/chumcatch`, реальный
`chumcatch.env` в репозиторий не коммитится. Полный отчёт и CSV-таблицы — [Docs/PR7.pdf](../Docs/PR7.pdf) и
[telemetry/pr7](../telemetry/pr7/).

## Тесты

```powershell
dotnet test Server/tests/ChumCatch.Realtime.Tests
```

## Выкладка на тестовый сервер

Для ПР7 используется Docker-раздел выше; служба systemd ниже оставлена для запусков ПР4–ПР6.

```powershell
bash Server/deploy/deploy.sh
```

Скрипт собирает самодостаточный бинарник под linux-x64 на этой машине (на сервере 1 ядро и 2 ГБ, там ничего не
собирается), копирует его в `/opt/chumcatch/realtime` и перезапускает службу `chumcatch-realtime`. Параметры
сервера задаются в `/etc/chumcatch/realtime.env` строкой `REALTIME_ARGS="…"`.

Журнал сервера: `ssh chumcatch journalctl -u chumcatch-realtime -f`.
