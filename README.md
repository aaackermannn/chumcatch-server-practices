# Chum Catch — серверные практики (ПР4–ПР6)

Серверная часть учебных практик по сетевому коду реального времени, вынесенная из репозитория игры Chum Catch
(мобильная игра по реальной карте). Здесь только то, что собирается и запускается без Unity: авторитетный UDP-сервер
«комнаты», общий с клиентом сетевой код, боты, тесты, документы практик и телеметрия.

| Практика | Что сделано | Документы |
|-|-|-|
| **ПР4. Предсказание и сверка** | авторитетный сервер, клиент шлёт только ввод; общий шаг движения `CatcherMotor`; рывок с проверками на сервере; сохранённые ходы, сверка и повтор вводов; интерполяция чужих ловцов; эмуляция сети; защита от ускорения; боты | [Prediction_Implementation.md](Docs/Prediction_Implementation.md), [Prediction_Test_Matrix.md](Docs/Prediction_Test_Matrix.md) |
| **ПР5. Оптимизация репликации** | мир комнаты из сида (48 чамов, 24 алтаря, 8 кратеров), пакет WORLD; семь оптимизаций, каждая включается клиентом отдельно (сетка релевантности, «сон», дельта по подтверждениям, квантование, частоты и приоритеты с бюджетом, конус обзора, экстраполяция); профилировщик сервера и стенд сравнения | [Replication_Baseline.md](Docs/Replication_Baseline.md), [Replication_Optimization.md](Docs/Replication_Optimization.md), профили — [Docs/profiles](Docs/profiles), **телеметрия в CSV — [telemetry/pr5](telemetry/pr5)** |
| **ПР6. Шифрование UDP** | X25519, HKDF-SHA256, AES-256-GCM, защита от повторов, тесты подмены, сравнение Playit и прямого входа на VPS | [Отчёт PDF](Docs/PR6.pdf) · [Телеметрия ПР6 в CSV](telemetry/pr6/) |

## Состав

```
Server/
  src/ChumCatch.Net/              сборка общего сетевого кода из Packages/com.chumcatch.net
  src/ChumCatch.Realtime/         UDP-сервер: комната, проверки, репликация мира, профилировщик, стенд, шифрование
  tools/ChumCatch.NetBots/        боты — настоящие клиенты с предсказанием, управляемые скриптом
  tools/udp_tamper_proxy.py       UDP-прокси, портящий пакеты (проверка ПР6)
  tests/ChumCatch.Realtime.Tests/ клиент против сервера через эмулированную сеть, криптография
  deploy/                         служба systemd и выкладка на VPS
Packages/com.chumcatch.net/       общий код клиента и сервера (.NET Standard 2.1, C# 9; в игре — пакет Unity)
Docs/                             документы ПР4–ПР6, профили, скриншоты
telemetry/pr5/                    все замеры ПР5 в CSV
telemetry/pr6/                    пакеты, события сервера и замеры маршрутов ПР6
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

Адрес тестового VPS в документах заменён на `<VPS>`, сырые сетевые захваты (pcap) не выкладываются.
