# com.chumcatch.net — сеть реального времени

Общий код клиента и сервера на чистом C# (.NET Standard 2.1, C# 9, без UnityEngine). Unity-клиент подключает
пакет как обычно, сервер собирает те же исходники проектом `Server/src/ChumCatch.Net`.

| Папка | Что внутри |
|-|-|
| `Runtime/Protocol` | пакет: заголовок `{тип u8, номер u16, длина u16}`, типы пакетов, сообщения HELLO / WELCOME / MOVEMENT / STATE / ROSTER, чтение и запись без выделения памяти |
| `Runtime/Sim` | `CatcherMotor.Step` — один шаг движения ловца и проверка рывка; один и тот же код считает предсказание на клиенте и результат на сервере. `CatcherState`, `InputCmd`, `MotorRules`, `RoomFrame` (метры комнаты ↔ широта и долгота) |
| `Runtime/Client` | `NetClient` — сохранённые ходы, отправка вводов, сверка с сервером и повтор неподтверждённых вводов, сглаживание коррекций, интерполяция чужих ловцов; `NetStats` — пинг, потери, трафик, коррекции; `NetEvent` — журнал событий |
| `Runtime/Transport` | `UdpTransport`, `LoopbackNetwork` (сеть в памяти для тестов), `NetEmulator` (задержка, разброс, потери — параметры названы как `PktLag`, `PktLoss` и т. д.) |
| `Runtime/Sessions` | `SessionInfo`, `SessionFilter`, `SessionBrowser` — контракт записи сессии в каталоге и автомат `Idle → Searching → ResultsReady → Joining → InGame / Error` (ПР7) |
| `Tests/Editor` | тесты шага движения и протокола, `SessionTests` для автомата сессий (EditMode в Unity, те же проходят в `Server/tests`) |

Как всё это работает и почему так — [Docs/Prediction_Implementation.md](../../Docs/Prediction_Implementation.md).
