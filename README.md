# Chum Catch — серверные практики (ПР4–ПР7)

Серверная часть учебных практик по сетевому коду реального времени, вынесенная из репозитория игры Chum Catch
(мобильная игра по реальной карте). Здесь только то, что собирается и запускается без Unity: авторитетный UDP-сервер
«комнаты», каталог сессий, общий с клиентом сетевой код, боты, тесты, документы практик и телеметрия.

| Практика | Что сделано | Документы |
|-|-|-|
| **ПР4. Предсказание и сверка** | авторитетный сервер, клиент шлёт только ввод; общий шаг движения `CatcherMotor`; рывок с проверками на сервере; сохранённые ходы, сверка и повтор вводов; интерполяция чужих ловцов; эмуляция сети; защита от ускорения; боты | [Prediction_Implementation.md](Docs/Prediction_Implementation.md), [Prediction_Test_Matrix.md](Docs/Prediction_Test_Matrix.md) |
| **ПР5. Оптимизация репликации** | мир комнаты из сида (48 чамов, 24 алтаря, 8 кратеров), пакет WORLD; семь оптимизаций, каждая включается клиентом отдельно (сетка релевантности, «сон», дельта по подтверждениям, квантование, частоты и приоритеты с бюджетом, конус обзора, экстраполяция); профилировщик сервера и стенд сравнения | [Replication_Baseline.md](Docs/Replication_Baseline.md), [Replication_Optimization.md](Docs/Replication_Optimization.md), профили — [Docs/profiles](Docs/profiles), **телеметрия в CSV — [telemetry/pr5](telemetry/pr5)** |
| **ПР6. Шифрование UDP** | X25519, HKDF-SHA256, AES-256-GCM, защита от повторов, тесты подмены, сравнение Playit и прямого входа на VPS | [Отчёт PDF](Docs/PR6.pdf) · [Телеметрия ПР6 в CSV](telemetry/pr6/) |
| **ПР7. Выделенный сервер и сессии** | Docker-образы `realtime` и `directory` (непривилегированный пользователь, read-only, лимиты, журналы, `restart: unless-stopped`); собственный каталог сессий HTTP/JSON с токеном, TTL 15 с и heartbeat занятости; общий автомат `Idle → Searching → ResultsReady → Joining → InGame / Error` с защитой от поздних ответов; закрепление ключа сервера из записи сессии; 83 серверных теста этого репозитория (84 — в основном репозитории игры) и 17 EditMode-тестов | [Отчёт PDF](Docs/PR7.pdf) · [CSV-таблицы ПР7](telemetry/pr7/) |

## Состав

```
Server/
  src/ChumCatch.Net/              сборка общего сетевого кода из Packages/com.chumcatch.net
  src/ChumCatch.Realtime/         UDP-сервер: комната, проверки, репликация мира, профилировщик, стенд, шифрование, публикация сессии
  src/ChumCatch.Directory/        HTTP-каталог сессий ПР7: SessionStore, DirectoryServer, Program (TTL, токен)
  tools/ChumCatch.NetBots/        боты — настоящие клиенты с предсказанием, управляемые скриптом
  tools/udp_tamper_proxy.py       UDP-прокси, портящий пакеты (проверка ПР6)
  tests/ChumCatch.Realtime.Tests/ клиент против сервера через эмулированную сеть, криптография
  deploy/                         служба systemd, выкладка на VPS, Dockerfile и compose для ПР7
Packages/com.chumcatch.net/       общий код клиента и сервера (.NET Standard 2.1, C# 9; в игре — пакет Unity)
Docs/                             документы ПР4–ПР7, профили, скриншоты
telemetry/pr5/                    все замеры ПР5 в CSV
telemetry/pr6/                    пакеты, события сервера и замеры маршрутов ПР6
telemetry/pr7/                    проверки, контейнеры, события сервера, метрики клиентов и тесты ПР7 в CSV
```

Подробно о сервере, параметрах запуска и ботах — [Server/README.md](Server/README.md). Клиент на Unity (панель «Сеть»,
отрисовка мира) остаётся в репозитории игры; документы ссылаются на него по путям `Assets/...`.

## Сборка и запуск

Нужен .NET SDK 10.

```bash
dotnet run --project Server/src/ChumCatch.Realtime -- --port 9000
dotnet run --project Server/tools/ChumCatch.NetBots -- --host 127.0.0.1 --count 3
dotnet test Server/tests/ChumCatch.Realtime.Tests
```

Стенд сравнения оптимизаций ПР5 (без сети, модельные часы, воспроизводим до байта):

```bash
dotnet run --project Server/src/ChumCatch.Realtime -c Release -- --bench --bench-seconds 20 --profile ablation.md
```

ПР7 в Docker (каталог сессий и игровой сервер, образы `chumcatch-realtime:pr7` и `chumcatch-directory:pr7`) собирается из
[`Server/deploy/Dockerfile`](Server/deploy/Dockerfile); запуск — [`Server/deploy/compose.yaml`](Server/deploy/compose.yaml)
с env-файлом по образцу [`chumcatch.env.example`](Server/deploy/chumcatch.env.example). Параметры и маршруты каталога — в
[Server/README.md](Server/README.md), отчёт — в [Docs/PR7.pdf](Docs/PR7.pdf), таблицы — в [telemetry/pr7](telemetry/pr7/).

Адрес тестового VPS в документах заменён на `<VPS>`, сырые сетевые захваты (pcap) не выкладываются.
