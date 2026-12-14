> [!WARNING]
> **Устарело (legacy, obsolete).** Это описание протокола **v1** — того, что работает
> в выпущенных сборках. Код живёт в `src\RemoteControl.Core\Protocol\V1`
> (пространство имён `RemoteControl.Core.Protocol.V1`, все типы помечены `[Obsolete]`)
> и продолжает использоваться клиентом, сервером и агентом.
>
> Документ **заморожен**: раскладки кадров и пакетов, коды сообщений и правила
> рукопожатия здесь не меняются — правка раскладки рвёт связь с уже установленными
> серверами и агентами. Описание нового протокола — [`docs/PROTOCOL.md`](../PROTOCOL.md).

# Протокол RemoteControl v1 — legacy (obsolete)

## 1. Кадрирование

Все сообщения передаются внутри одного потока (TCP+TLS между клиентом и сервером,
именованный канал между службой и агентом) в виде кадров:

```
 0        1        2        3        4        5        6        7
┌────────┬────────┬─────────────────┬──────────────────────────────┐
│ версия │ флаги  │ тип (LE, u16)   │ длина payload (LE, i32)      │
└────────┴────────┴─────────────────┴──────────────────────────────┘
                        payload (длина указывается в заголовке)
```

* версия = 1 (несовпадение → разрыв соединения);
* флаги: `Compressed`, `Final` (зарезервированы);
* максимальный payload — 64 МиБ.

Типы сообщений (`MessageType`):

| Код | Имя | Формат | Назначение |
|---|---|---|---|
| 0x0001 | ClientHello | JSON | запрос подключения клиента |
| 0x0002 | ServerHello | JSON | ответ сервера (принято/отказ) |
| 0x0004 / 0x0005 | Ping / Pong | JSON | измерение задержки |
| 0x0006 | Disconnect | JSON | корректное завершение с кодом и причиной |
| 0x0010 / 0x0011 | Request / Response | JSON | RPC |
| 0x0012 | Event | JSON | асинхронные события сервера |
| 0x0021 | VideoFrame | бинарный | кадр видео |
| 0x0030 | InputEvent | бинарный | пакет событий ввода |
| 0x0050 | AudioFrame | бинарный | кадр звука (в обе стороны) |

## 2. Рукопожатие

1. Клиент открывает TLS-соединение. Клиентский сертификат не используется; сервер
   предъявляет свой самоподписанный сертификат только для шифрования, клиент его не проверяет.
2. Клиент отправляет `ClientHello` (первое сообщение **обязательно** этого типа).
3. Сервер проверяет версию протокола, способ входа (`server-password` / `keyfile` /
   `windows`), политику и ограничение перебора, затем возвращает `ServerHello` с
   `Accepted`, правами, идентификатором сеанса, сведениями об экране, качеством, звуком
   и состоянием устройств.
4. При отказе `ServerHello.Accepted = false`, заполнены `ErrorCode`/`ErrorText`, затем
   `Disconnect`.

`ClientHelloDto` (сокращённо): `protocolVersion`, `clientName`, `clientId`, `authMode`,
`userName`, `password`, `keyFileBytesBase64`, `wantsSystemAudio`, `wantsMicrophone`,
`clientVersion`, `osVersion`.

Как заполняются поля по способу входа:

| `authMode` | Что передаётся |
|---|---|
| `server-password` | `password` — пароль сервера, заданный при установке |
| `keyfile` | `keyFileBytesBase64` — всё содержимое выбранного файла (32…256 байт) |
| `windows` | `userName` — логин администратора сервера, `password` — его пароль |

`ServerHelloDto`: `accepted`, `errorCode`, `errorText`, `serverName`, `serverVersion`,
`serverId`, `sessionId`, `permissions`, `remoteSessionId`, `consoleUser`,
`controllerClientId`, `hasController`, `screen`, `quality`, `audio`, `devices`,
`allowedAuthModes`, `serverTimeUtc`.

## 3. RPC

Запрос: `{ "id": 12, "method": "video.setQuality", "payload": { … } }`
Ответ: `{ "id": 12, "ok": true, "error": null, "payload": { … } }`
Событие: `{ "name": "notify", "payload": { "level": "warning", "text": "…" } }`

| Метод | Право | Назначение |
|---|---|---|
| `server.info` | — | версия, порт, состояние агента |
| `session.info` | — | сведения о текущем сеансе |
| `stats.get` | — | статистика по всем сеансам |
| `video.screenInfo` | View | мониторы, виртуальный рабочий стол, имя рабочего стола |
| `video.setQuality` | View | качество картинки (`QualityProfileDto` или `SetQualityRequest`) |
| `video.getQuality` | View | текущее качество |
| `video.keyframe` | View | принудительный опорный кадр |
| `video.setMonitor` | View | все мониторы или конкретный |
| `session.lock` | Control | блокировать рабочую станцию |
| `session.sendSas` | SendSas | Ctrl+Alt+Del |
| `session.logoff` | Power | завершить сеанс Windows |
| `session.reboot` / `session.shutdown` | Power | перезагрузка / выключение |
| `control.request` | Control | запросить аренду управления |
| `control.release` | Control | отказаться от управления |
| `control.grant` | ManagePeers | передать управление другому сеансу |
| `control.state` | — | кто управляет |
| `device.enumerate` | View | список клавиатур и мышей (только сведения) |
| `device.state` | — | состояние устройств ввода |
| `audio.devices` | AudioListen | список звуковых устройств |
| `audio.setOptions` / `audio.getOptions` | AudioTalk / AudioListen | режим звука |
| `clipboard.getText` / `clipboard.setText` | Clipboard | буфер обмена сервера |

События: `notify`, `device.stateChanged`, `control.leaseChanged`, `audio.stateChanged`,
`video.screenChanged`, `session.ending`, `peers.list`.

## 4. Пакет видео (`VideoFrame`)

Заголовок 44 байта, далее набор JPEG-прямоугольников:

```
i32 frameId
i32 flags            (1 = KeyFrame, 2 = GeometryChanged, 4 = HasCursor)
i32 sourceX, sourceY, sourceWidth, sourceHeight   — область на виртуальном рабочем столе
i32 imageWidth, imageHeight                       — размер закодированного изображения
f64 scale
i32 tileCount
повтор tileCount раз:
  i32 x, y, width, height  (в координатах изображения)
  i32 dataLength
  u8  data[dataLength]     (JPEG)
```

Клиент накладывает прямоугольники на буфер BGRA (`VideoAssembler`); при
`GeometryChanged` или `KeyFrame` буфер очищается.

## 5. Пакет ввода (`InputEvent`)

`i32 count` (длина блока записей в байтах), далее записи по 16 байт:

```
0  u8   kind      1=MouseMove 2=MouseButton 3=MouseWheel 4=MouseHWheel 5=KeyDown 6=KeyUp
1  u8   flags     bit0 Extended, bit1 ButtonDown, bit2 FromHook, bit3 SystemKey, bit4 WheelLines
2  u16  x         нормализовано 0…65535 относительно кадра
4  u16  y
6  i16  data1     кнопка мыши / виртуальная клавиша
8  u16  scanCode
10 u16  textChar  Unicode-символ для прямой печати
12 i32  время, мс
```

Нормализованные координаты устойчивы к смене разрешения и масштаба: сервер пересчитывает
их в пиксели виртуального рабочего стола по фактическому прямоугольнику захвата.

## 6. Пакет звука (`AudioFrame`)

```
0  u8  direction  0 = сервер→клиент, 1 = клиент→сервер
1  u8  codec      0 = PCM16, 1 = IMA ADPCM (зарезервировано)
2  u8  channels
3  u8  reserved
4  i32 sampleRate
8  i32 reserved
12 i64 sequence
20 …  данные
```

## 7. Канал «служба ↔ агент»

Тот же формат кадров. Для бинарных кадров видео, звука и ввода добавляется префикс:

```
i32 sessionId   — идентификатор сеанса оператора (сопоставляет поток с подключением)
… payload
```

RPC-методы агента: `agent.info`, `agent.ping`, `agent.session.open`,
`agent.session.close`, `agent.session.quality`, `agent.session.keyframe`,
`agent.screen.selection`, `agent.screen.info`, `agent.audio.options`, `agent.sas`,
`agent.lock`, `agent.clipboard.get`, `agent.clipboard.set`.

События агента: `agent.hello`, `agent.screen.changed`, `agent.audio.state`,
`agent.fatal`, `agent.stats`.

## 8. Версионирование

Версия протокола проверяется в `ClientHello`. Обратная совместимость: новые поля в JSON
игнорируются старыми версиями; изменение раскладок бинарных пакетов или заголовка кадра
требует увеличения `RcJson.ProtocolVersion` (при несовпадении соединение завершается
кодом `protocol-mismatch`).

## 9. Обнаружение серверов (UDP)

Отдельный, максимально простой протокол поверх UDP. Используется только для того, чтобы
клиент узнал адреса серверов; никакие данные сеанса через него не передаются.

| Параметр | Значение |
|---|---|
| Порт по умолчанию | **54320** (настраивается: `discoveryPort` в `server.json`, «Порт поиска» в клиенте) |
| Транспорт | UDP, ответ — unicast отправителю |
| Формат полезной нагрузки | UTF-8 JSON |
| Максимальный размер запроса | 1024 байта (более крупные датаграммы отбрасываются) |
| Метка протокола | `magic = "REMOTECONTROL-DISCOVERY"`, `version = 1` |
| Ограничение частоты | 5 запросов в секунду с одного адреса |

### Запрос (клиент → широковещательный адрес)

```json
{
  "magic": "REMOTECONTROL-DISCOVERY",
  "version": 1,
  "nonce": "b3f1c2d4e5a6f7089a1b2c3d4e5f6071",
  "clientName": "NOTEBOOK-01",
  "clientVersion": "1.0.0"
}
```

Адреса рассылки: `255.255.255.255` и направленные адреса подсетей каждого активного
интерфейса (адрес ИЛИ инверсия маски), плюс `127.0.0.1`, чтобы найти сервер на этом же
компьютере. Запрос повторяется (по умолчанию до 3 раз), потому что UDP может теряться.

### Ответ (сервер → отправителю)

```json
{
  "magic": "REMOTECONTROL-DISCOVERY",
  "version": 1,
  "nonce": "b3f1c2d4e5a6f7089a1b2c3d4e5f6071",
  "serverName": "Бухгалтерия-ПК",
  "machine": "ACC-01",
  "port": 7443,
  "serverVersion": "1.0.0",
  "protocolVersion": 1,
  "osVersion": "Microsoft Windows NT 10.0.26200.0",
  "keyFileAuthAllowed": true,
  "passwordAuthAllowed": false,
  "certificateRequired": false,
  "allowedAuthModes": ["server-password", "keyfile", "windows"],
  "agentConnected": true,
  "secureDesktopAvailable": true,
  "remoteSessionId": 1,
  "consoleUser": "ivanov",
  "uptimeSeconds": 8123,
  "timeUtc": "2026-01-01T10:00:00.0000000Z"
}
```

Правила обработки:

1. `nonce` возвращается без изменений — клиент принимает только ответы на свой запрос
   (защита от посторонних пакетов и от подмешивания чужих ответов).
2. Сервер проверяет `magic` и `version` и молча отбрасывает всё остальное; ответы на мусор
   не отправляются (клиент это никак не увидит).
3. Частота ответов ограничена (5/с на адрес) — протокол нельзя использовать как усилитель
   трафика.
4. В ответе нет ни ключей, ни учётных данных: только то, что нужно для заполнения профиля
   подключения. Никакого доверия к серверу из ответа не следует — сама проверка входа
   выполняется при TLS-сеансе и на уровне протокола.
5. Один и тот же сервер может ответить с нескольких адресов (несколько интерфейсов) —
   клиент группирует ответы по `machine` + `port` и показывает сервер один раз.

Отключение: `"discoveryEnabled": false` в `server.json` (или `--no-discovery` при установке).
UDP-порт открывается правилом фаервола `RemoteControl Server (UDP discovery)`.

