# Server — сервер реального времени Chum Catch

Авторитетный сервер «комнаты»: ловцы рядом друг с другом ходят и делают рывки по сети. Клиент шлёт только ввод
(направление, бег, рывок). Где стоит ловец и разрешён ли рывок, решает сервер. У комнаты есть свой мир — чамы,
алтари и кратеры, — который сервер реплицирует каждому клиенту с оптимизациями на выбор клиента (ПР5).

```
Server/
  src/ChumCatch.Net/            сборка общего сетевого кода из Packages/com.chumcatch.net (тот же код у Unity-клиента)
  src/ChumCatch.Realtime/       UDP-сервер: RealtimeServer (комната, проверки), Program (запуск и параметры)
    Replication/                RoomWorld (мир из сида), SpatialGrid (сетка 64 м), WorldReplicator (что слать
                                каждому клиенту), NetProfiler (профиль трафика), ReplicationBench (стенд сравнения)
  tools/ChumCatch.NetBots/      боты: настоящие клиенты с предсказанием, управляемые скриптом
  tests/ChumCatch.Realtime.Tests/  тесты: клиент против сервера через эмулированную сеть
  deploy/                       служба systemd и скрипт выкладки на тестовый сервер
```

Общий код клиента и сервера лежит в [`Packages/com.chumcatch.net`](../Packages/com.chumcatch.net):

| Папка | Что внутри |
|-|-|
| `Runtime/Protocol` | заголовок пакета (тип, номер, длина), типы пакетов, сообщения, чтение и запись |
| `Runtime/Sim` | `CatcherMotor` — шаг движения и проверка рывка, одинаковые на клиенте и сервере |
| `Runtime/Transport` | UDP-сокет, сеть в памяти для тестов, `NetEmulator` (задержка, разброс, потери) |
| `Runtime/Client` | `NetClient` — предсказание, сохранённые ходы, сверка с повтором вводов, интерполяция чужих; `NetWorld` — объекты мира на клиенте, слияние по полям, экстраполяция |
| `Runtime/Replication` | флаги оптимизаций, состояние объекта, квантование, формат пакета WORLD |

## Запуск

```powershell
dotnet run --project Server/src/ChumCatch.Realtime -- --port 9000
```

Параметры: `--send-rate 20` (состояний в секунду), `--origin lat,lng` (центр комнаты; без него комната
центрируется на первом вошедшем), `--lag`, `--in-lag`, `--lag-variance`, `--loss`, `--in-loss` (эмуляция плохой сети
на стороне сервера), `--world-seed`, `--chums`, `--altars`, `--craters` (мир комнаты).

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

## Тесты

```powershell
dotnet test Server/tests/ChumCatch.Realtime.Tests
```

## Выкладка на тестовый сервер

```powershell
bash Server/deploy/deploy.sh
```

Скрипт собирает самодостаточный бинарник под linux-x64 на этой машине (на сервере 1 ядро и 2 ГБ, там ничего не
собирается), копирует его в `/opt/chumcatch/realtime` и перезапускает службу `chumcatch-realtime`. Параметры
сервера задаются в `/etc/chumcatch/realtime.env` строкой `REALTIME_ARGS="…"`.

Журнал сервера: `ssh chumcatch journalctl -u chumcatch-realtime -f`.
