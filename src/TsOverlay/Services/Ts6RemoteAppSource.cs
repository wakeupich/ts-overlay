using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using TsOverlay.Models;

namespace TsOverlay.Services;

/// <summary>
/// Источник данных TeamSpeak 6 (и TS5) через встроенный WebSocket-интерфейс Remote Apps
/// (по умолчанию ws://127.0.0.1:5899). При первом подключении клиент спрашивает разрешение,
/// после чего выдаёт ключ API — его сохраняем и используем дальше.
/// </summary>
public sealed class Ts6RemoteAppSource : ITeamSpeakSource
{
    private const string AppIdentifier = "lv.aliennation.tsoverlay";
    private const string AppVersion = "1.0.0";
    private static readonly bool TraceEnabled = Environment.GetEnvironmentVariable("TSOVERLAY_TRACE") == "1";

    private readonly int _port;
    private readonly Func<string> _getApiKey;
    private readonly Action<string> _saveApiKey;
    private readonly CancellationTokenSource _stop = new();
    private readonly object _stateLock = new();

    private readonly Dictionary<int, TsChannelState> _channels = new();
    private readonly Dictionary<int, TsClientState> _clients = new();
    private readonly ConcurrentDictionary<int, int> _connectionClientIds = new();

    private Task? _worker;
    private Task? _arbiter;
    private readonly SemaphoreSlim _arbiterSignal = new(0, int.MaxValue);
    private volatile int _knownConnectionCount;
    private DateTime _lastArbiterSwitch = DateTime.MinValue;
    private ClientWebSocket? _ws;
    private CancellationTokenSource? _authWaitCts;
    private CancellationTokenSource? _receiveCts;
    private int _connectionId;
    private int _preferredConnectionId;
    private int _ownClientId;
    private int _ownChannelId;
    private string _serverName = "";
    private volatile bool _resyncRequested;
    private volatile bool _fastReconnect;
    private volatile bool _authenticated;
    private bool _authDenied;
    private readonly Dictionary<string, int> _unknownEvents = new();
    private DateTime _lastPermissionNotice = DateTime.MinValue;
    private string _status = "Подключение к TeamSpeak 6…";

    public Ts6RemoteAppSource(int port, Func<string> getApiKey, Action<string> saveApiKey)
    {
        _port = port;
        _getApiKey = getApiKey;
        _saveApiKey = saveApiKey;
    }

    public TsClientKind Kind => TsClientKind.Ts6;

    public TsSnapshot Current { get; private set; } = new()
    {
        Source = TsClientKind.Ts6,
        Status = "TeamSpeak 6 не запущен",
    };

    public bool IsRunning => _worker is { IsCompleted: false };

    public event Action<TsSnapshot>? SnapshotChanged;

    public event Action<string>? UserNotice;

    public Task StartAsync()
    {
        if (IsRunning)
        {
            return Task.CompletedTask;
        }

        _worker = Task.Run(WorkerAsync);
        if (_arbiter is not { IsCompleted: false })
        {
            _arbiter = Task.Run(ArbiterAsync);
        }

        return Task.CompletedTask;
    }

    public async Task StopAsync()
    {
        try
        {
            await _stop.CancelAsync();
            CloseSocket();
            if (_worker != null)
            {
                await Task.WhenAny(_worker, Task.Delay(1500));
            }

            if (_arbiter != null)
            {
                await Task.WhenAny(_arbiter, Task.Delay(1500));
            }
        }
        catch (Exception ex)
        {
            Log.Error("TS6: ошибка остановки", ex);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        _stop.Dispose();
        _arbiterSignal.Dispose();
    }

    private async Task WorkerAsync()
    {
        var ct = _stop.Token;
        while (!ct.IsCancellationRequested)
        {
            var wasAuthenticated = false;
            try
            {
                await ConnectAsync(ct);
                await ReceiveLoopAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (OperationCanceledException)
            {
                // Прервано по запросу ресинка (например, арбитром микрофона) — идём на быстрый реконнект.
                Log.Info("TS6: требуется полная синхронизация, переподключаюсь");
            }
            catch (Exception ex)
            {
                // Обрыв сокета — штатная ситуация при перезапуске клиента.
                Log.Info("TS6: нет связи с Remote Apps — " + ex.Message);
            }
            finally
            {
                wasAuthenticated = _authenticated;
                _authenticated = false;
                CloseSocket();
            }

            if (ct.IsCancellationRequested)
            {
                break;
            }

            if (!wasAuthenticated)
            {
                var now = DateTime.UtcNow;
                if (_authDenied)
                {
                    // Приложение действительно не разрешено в клиенте — напоминаем редко.
                    SetStatus(Loc.Tr("Status_Ts6_AccessDenied"));
                    if (now - _lastPermissionNotice > TimeSpan.FromMinutes(10))
                    {
                        _lastPermissionNotice = now;
                        UserNotice?.Invoke(Loc.Tr("Notice_Ts6_Permission"));
                    }
                }
                else
                {
                    // Сервер/клиент временно недоступен — это не отказ в разрешениях.
                    SetStatus(Loc.Tr("Status_Ts6_Reconnecting"));
                }

                Publish();
            }
            else if (!_fastReconnect)
            {
                SetStatus(Loc.Tr("Status_Ts6_Reconnecting"));
                Publish();
            }

            try
            {
                var delay = _fastReconnect
                    ? TimeSpan.FromMilliseconds(250)
                    : wasAuthenticated ? TimeSpan.FromSeconds(2) : TimeSpan.FromSeconds(3);
                _fastReconnect = false;
                await Task.Delay(delay, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task ConnectAsync(CancellationToken ct)
    {
        CloseSocket();
        _resyncRequested = false;
        _connectionId = 0;
        _ownClientId = 0;
        _ownChannelId = 0;

        var ws = new ClientWebSocket();
        ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
        _ws = ws;

        using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            connectCts.CancelAfter(TimeSpan.FromSeconds(4));
            await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{_port}/"), connectCts.Token);
        }

        await SendAuthAsync(ct);

        // Если ключа ещё нет — значит это первый запуск или пользователь сбросил ключ.
        // Запустим отменяемый таймер ожидания разрешения в клиенте TeamSpeak.
        // Если ключ УЖЕ есть в конфигурации — подсказку не показываем, ждём штатного ответа auth от TS6.
        if (string.IsNullOrEmpty(_getApiKey()))
        {
            var authWaitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _authWaitCts = authWaitCts;
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(3), authWaitCts.Token);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                if (_authenticated || authWaitCts.IsCancellationRequested)
                {
                    return;
                }

                SetStatus(Loc.Tr("Status_Ts6_WaitingAuth"));
                Publish();

                var now = DateTime.UtcNow;
                if (now - _lastPermissionNotice > TimeSpan.FromMinutes(2))
                {
                    _lastPermissionNotice = now;
                    UserNotice?.Invoke(Loc.Tr("Notice_Ts6_Permission"));
                }
            }, authWaitCts.Token);
        }
    }

    private async Task SendAuthAsync(CancellationToken ct)
    {
        var ws = _ws;
        if (ws == null || ws.State != WebSocketState.Open)
        {
            return;
        }

        var json = BuildAuthJson();
        await ws.SendAsync(
            new ArraySegment<byte>(Encoding.UTF8.GetBytes(json)),
            WebSocketMessageType.Text,
            true,
            ct);
        Log.Info("TS6: отправлен запрос авторизации Remote Apps");
    }

    private string BuildAuthJson()
    {
        var auth = new
        {
            type = "auth",
            payload = new
            {
                identifier = AppIdentifier,
                version = AppVersion,
                name = "TS Overlay",
                description = "Оверлей TeamSpeak: кто в канале, кто говорит, у кого выключен микрофон",
                content = new
                {
                    apiKey = _getApiKey(),
                },
            },
        };

        return JsonSerializer.Serialize(auth);
    }

    private async Task ReceiveLoopAsync(CancellationToken ct)
    {
        var ws = _ws ?? throw new InvalidOperationException("Нет WebSocket");
        var buffer = new byte[16 * 1024];
        using var accumulator = new MemoryStream();
        using var receiveCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _receiveCts = receiveCts;

        try
        {
            while (!receiveCts.IsCancellationRequested && ws.State == WebSocketState.Open)
            {
                var result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), receiveCts.Token);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    Log.Info($"TS6: клиент закрыл соединение ({ws.CloseStatus})");
                    break;
                }

                accumulator.Write(buffer, 0, result.Count);
                if (!result.EndOfMessage)
                {
                    continue;
                }

                var text = Encoding.UTF8.GetString(accumulator.ToArray(), 0, (int)accumulator.Length);
                accumulator.SetLength(0);

                HandleMessage(text);

                if (_resyncRequested)
                {
                    Log.Info("TS6: требуется полная синхронизация, переподключаюсь");
                    break;
                }
            }
        }
        finally
        {
            Interlocked.CompareExchange(ref _receiveCts, null, receiveCts);
        }
    }

    private void HandleMessage(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var type = Str(root, "type");
            if (type.Length == 0)
            {
                return;
            }

            if (!root.TryGetProperty("payload", out var payload))
            {
                return;
            }

            if (TraceEnabled)
            {
                var conn = Int(payload, "connectionId");
                var parts = new StringBuilder();
                foreach (var p in payload.EnumerateObject())
                {
                    if (p.Name != "connectionId" && p.Value.ValueKind == JsonValueKind.Object)
                    {
                        parts.Append(p.Name).Append(',');
                    }
                }

                Log.Info($"TRACE {type} conn={conn} parts={parts}");
            }

            // TS6 присылает часть событий в обёртке:
            // {"type":"proto.ServerEvent","payload":{"connectionId":2,"clientEnterView":{...}}}
            if (type.StartsWith("proto.", StringComparison.Ordinal))
            {
                HandleWrappedEvents(payload);
                return;
            }

            switch (type)
            {
                case "auth":
                    HandleAuth(root, payload);
                    break;
                case "channels":
                    HandleChannels(payload);
                    break;
                case "channelCreated":
                case "channelEdited":
                case "channelPropertiesUpdated":
                    HandleChannelUpsert(payload);
                    break;
                case "channelDeleted":
                    HandleChannelDeleted(payload);
                    break;
                case "clientMoved":
                    HandleClientMoved(payload);
                    break;
                case "clientPropertiesUpdated":
                    HandleClientPropertiesUpdated(payload);
                    break;
                case "talkStatusChanged":
                    HandleTalkStatus(payload);
                    break;
                case "clientSelfPropertyUpdated":
                    HandleSelfProperty(payload);
                    break;
                case "connectStatusChanged":
                    HandleConnectStatus(payload);
                    break;
                case "soundDeviceListChanged":
                case "streamInfoReplace":
                    // Сменилось аудиоустройство или звуковой поток — микрофон мог уйти на другой сервер.
                    KickArbiter();
                    break;
                case "neededPermissions":
                case "clientNeededPermissions":
                    // Клиент запрашивает подтверждение прав; это не ошибка и не повод для уведомления.
                    break;
                case "serverPropertiesUpdated":
                    HandleServerProperties(payload);
                    break;
                case "clientJoined":
                case "channelMoved":
                case "serverEdited":
                {
                    var evConn = Int(payload, "connectionId");
                    if (evConn == 0 || _connectionId == 0 || evConn == _connectionId)
                    {
                        RequestResync("событие " + type);
                    }

                    break;
                }
                case "clientLeft":
                case "clientLeftView":
                case "clientDisconnected":
                    HandleClientLeftView(payload);
                    break;
                default:
                    LogUnknown(type);
                    break;
            }
        }
        catch (Exception ex)
        {
            Log.Error("TS6: ошибка разбора сообщения: " + Truncate(json, 400), ex);
        }
    }

    /// <summary>Разбор событий TS6 в обёртке proto.ClientEvent / proto.ServerEvent.</summary>
    private void HandleWrappedEvents(JsonElement payload)
    {
        var connId = Int(payload, "connectionId");
        if (_connectionId == 0 || (connId != 0 && connId != _connectionId))
        {
            // Даже у неактивного подключения смотрим сигналы смены активного сервера (речь, микрофон, статус).
            foreach (var prop in payload.EnumerateObject())
            {
                if (prop.Value.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                switch (prop.Name)
                {
                    case "clientSelfPropertyUpdated":
                        HandleSelfProperty(prop.Value, connId);
                        break;
                    case "talkStatusChanged":
                        HandleTalkStatus(prop.Value, connId);
                        break;
                    case "clientMoved":
                        HandleClientMoved(prop.Value, connId);
                        break;
                    case "clientEnterView":
                        HandleClientEnterView(prop.Value, connId);
                        break;
                    case "connectStatusChanged":
                        HandleConnectStatus(prop.Value, connId);
                        break;
                }
            }

            return;
        }

        foreach (var prop in payload.EnumerateObject())
        {
            if (prop.Name == "connectionId" || prop.Value.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            switch (prop.Name)
            {
                case "talkStatusChanged":
                    HandleTalkStatus(prop.Value, connId);
                    break;
                case "clientSelfPropertyUpdated":
                    HandleSelfProperty(prop.Value, connId);
                    break;
                case "connectStatusChanged":
                    HandleConnectStatus(prop.Value, connId);
                    break;
                case "clientEnterView":
                    HandleClientEnterView(prop.Value, connId);
                    break;
                case "clientUpdated":
                case "clientPropertiesUpdated":
                    HandleClientPropertiesUpdated(prop.Value, connId);
                    break;
                case "clientMoved":
                    HandleClientMoved(prop.Value, connId);
                    break;
                case "clientLeftView":
                case "clientLeft":
                case "clientDisconnected":
                    HandleClientLeftView(prop.Value, connId);
                    break;
                case "channelCreated":
                case "channelEdited":
                case "channelPropertiesUpdated":
                    HandleChannelUpsert(prop.Value, connId);
                    break;
                case "channelDeleted":
                    HandleChannelDeleted(prop.Value, connId);
                    break;
                case "serverUpdated":
                case "serverEdited":
                case "channelMoved":
                case "neededPermissions":
                case "clientNeededPermissions":
                    break;
                default:
                    LogUnknown("proto." + prop.Name);
                    break;
            }
        }
    }

    private static int ResolveConnId(JsonElement payload, int envelopeConnId)
    {
        var id = Int(payload, "connectionId");
        return id != 0 ? id : envelopeConnId;
    }

    private void HandleClientEnterView(JsonElement payload, int envelopeConnId = 0)
    {
        var clientId = Int(payload, "clientId");
        var connId = ResolveConnId(payload, envelopeConnId);
        if (_connectionId == 0 || (connId != 0 && connId != _connectionId))
        {
            // Если наш клиент вошёл в канал на другом сервере — проверим арбитром, ушёл ли туда микрофон.
            if (IsSelfClient(connId, clientId))
            {
                KickArbiter();
            }

            return;
        }

        var channelId = Int(payload, "channelToId");
        if (channelId <= 0)
        {
            channelId = Int(payload, "channelId");
        }

        if (clientId <= 0 || channelId <= 0 || !payload.TryGetProperty("properties", out var props))
        {
            RequestResync("clientEnterView без id/канала/свойств");
            return;
        }

        if (TraceEnabled)
        {
            Log.Info($"TRACE enter conn={connId} client={clientId} channel={channelId} own={_ownClientId} active={_connectionId}");
        }

        lock (_stateLock)
        {
            var isSelf = clientId == _ownClientId;
            _clients[clientId] = BuildClient(clientId, channelId, props, isSelf);
            if (isSelf)
            {
                _ownChannelId = channelId;
            }
        }

        Publish();
    }

    private void HandleClientLeftView(JsonElement payload, int envelopeConnId = 0)
    {
        var connId = ResolveConnId(payload, envelopeConnId);
        if (_connectionId == 0 || (connId != 0 && connId != _connectionId))
        {
            return;
        }

        var clientId = Int(payload, "clientId");
        if (clientId <= 0)
        {
            clientId = Int(payload, "id");
        }

        if (clientId <= 0)
        {
            return;
        }

        lock (_stateLock)
        {
            _clients.Remove(clientId);
        }

        Publish();
    }

    private void LogUnknown(string type)
    {
        if (!_unknownEvents.TryGetValue(type, out var seen) || seen < 3)
        {
            _unknownEvents[type] = seen + 1;
            Log.Info($"TS6: необработанное событие {type}");
        }
    }

    private void HandleAuth(JsonElement root, JsonElement payload)
    {
        var authWait = Interlocked.Exchange(ref _authWaitCts, null);
        if (authWait != null)
        {
            try
            {
                authWait.Cancel();
                authWait.Dispose();
            }
            catch
            {
            }
        }

        if (TraceEnabled)
        {
            var keys = new StringBuilder();
            foreach (var p in payload.EnumerateObject())
            {
                keys.Append(p.Name).Append('=').Append(p.Value.ValueKind == JsonValueKind.Object || p.Value.ValueKind == JsonValueKind.Array ? "..." : p.Value.ToString()).Append("; ");
            }

            Log.Info($"TRACE auth payload: {keys}");
        }

        var statusCode = 0;
        var statusMessage = "";
        if (root.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.Object)
        {
            statusCode = Int(status, "code");
            statusMessage = Str(status, "message");
        }

        if (statusCode != 0)
        {
            _authDenied = true;
            Log.Error($"TS6: авторизация отклонена ({statusCode} {statusMessage})");
            SetStatus(Loc.Tr("Status_Ts6_AccessDenied"));
            var now = DateTime.UtcNow;
            if (now - _lastPermissionNotice > TimeSpan.FromMinutes(2))
            {
                _lastPermissionNotice = now;
                UserNotice?.Invoke(Loc.Tr("Notice_Ts6_Permission"));
            }
            Publish();
            return;
        }

        _authDenied = false;

        var apiKey = Str(payload, "apiKey");
        if (string.IsNullOrEmpty(apiKey) && payload.TryGetProperty("content", out var contentElem) && contentElem.ValueKind == JsonValueKind.Object)
        {
            apiKey = Str(contentElem, "apiKey");
        }
        if (string.IsNullOrEmpty(apiKey) && payload.TryGetProperty("auth", out var authElem) && authElem.ValueKind == JsonValueKind.Object)
        {
            apiKey = Str(authElem, "apiKey");
        }

        if (apiKey.Length > 0 && apiKey != _getApiKey())
        {
            _saveApiKey(apiKey);
            Log.Info("TS6: получен и сохранён ключ Remote Apps");
        }

        _authenticated = true;

        if (!payload.TryGetProperty("connections", out var connections) || connections.ValueKind != JsonValueKind.Array)
        {
            Log.Info("TS6: в ответе auth нет списка подключений — повторю позже");
            RequestResync("в auth нет подключений");
            return;
        }

        _knownConnectionCount = connections.GetArrayLength();

        JsonElement chosen = default;
        var found = false;

        var currentConnectionId = Int(payload, "currentConnectionId");
        if (currentConnectionId > 0 && _preferredConnectionId == 0)
        {
            _preferredConnectionId = currentConnectionId;
            Log.Info($"TS6: currentConnectionId={currentConnectionId}");
        }

        _connectionClientIds.Clear();
        var hardwareConnectionId = 0;
        foreach (var conn in connections.EnumerateArray())
        {
            if (conn.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var connId = Int(conn, "id");
            var ownId = Int(conn, "clientId");
            var isAlive = connId > 0 && ownId > 0 && ConnectionContainsClient(conn, ownId);
            if (isAlive)
            {
                _connectionClientIds[connId] = ownId;
            }

            var inputHardware = false;
            var inputMuted = false;
            if (conn.TryGetProperty("clientInfos", out var clientInfosForFlags) &&
                clientInfosForFlags.ValueKind == JsonValueKind.Array)
            {
                foreach (var info in clientInfosForFlags.EnumerateArray())
                {
                    if (Int(info, "id") != ownId ||
                        !info.TryGetProperty("properties", out var clientProps) ||
                        clientProps.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    inputHardware = Has(clientProps, "inputHardware") && Bool(clientProps, "inputHardware");
                    inputMuted = Has(clientProps, "inputMuted") && Bool(clientProps, "inputMuted");
                    if (TraceEnabled)
                    {
                        var cp = new StringBuilder();
                        foreach (var p in clientProps.EnumerateObject())
                        {
                            if (p.Name is "metaData" or "myteamspeakId" or "serverPassword" or "defaultToken" or "defaultChannelPassword")
                            {
                                continue;
                            }

                            cp.Append(p.Name).Append('=').Append(p.Value.ToString()).Append("; ");
                            if (cp.Length > 900)
                            {
                                break;
                            }
                        }

                        Log.Info($"TRACE conn {connId} client props: {cp}");
                    }

                    break;
                }
            }

            if (TraceEnabled)
            {
                Log.Info($"TRACE conn {connId}: clid={ownId} inputHardware={inputHardware} inputMuted={inputMuted}");
                if (conn.TryGetProperty("properties", out var dump) && dump.ValueKind == JsonValueKind.Object)
                {
                    var sb = new StringBuilder();
                    foreach (var p in dump.EnumerateObject())
                    {
                        if (p.Name is "serverPassword" or "metaData" or "defaultToken" or "defaultChannelPassword")
                        {
                            continue;
                        }

                        sb.Append(p.Name).Append('=').Append(p.Value.ToString()).Append("; ");
                        if (sb.Length > 1200)
                        {
                            break;
                        }
                    }

                    Log.Info($"TRACE conn {connId} props: {sb}");
                }
            }

            if (isAlive && inputHardware && hardwareConnectionId == 0)
            {
                hardwareConnectionId = connId;
            }
        }

        // Микрофон физически захвачен только активным сервером — это самый надёжный маркер.
        if (hardwareConnectionId > 0)
        {
            _preferredConnectionId = hardwareConnectionId;
        }

        // Сначала пробуем подключение, которое TS6 уже называл активным в событиях.
        if (_preferredConnectionId > 0)
        {
            foreach (var conn in connections.EnumerateArray())
            {
                if (conn.ValueKind != JsonValueKind.Object || Int(conn, "id") != _preferredConnectionId)
                {
                    continue;
                }

                var preferredClientId = Int(conn, "clientId");
                if (preferredClientId > 0 && ConnectionContainsClient(conn, preferredClientId))
                {
                    chosen = conn;
                    found = true;
                }

                break;
            }
        }

        if (!found)
        {
            // Без эвристик: предпочитаем любое подключение, где есть свой клиент.
            // Активное уточняется self-событиями TS6 (см. HandleSelfProperty).
            foreach (var conn in connections.EnumerateArray())
            {
                if (conn.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var clientId = Int(conn, "clientId");
                if (clientId > 0 && ConnectionContainsClient(conn, clientId))
                {
                    chosen = conn;
                    found = true;
                    break;
                }
            }
        }

        if (!found)
        {
            Log.Info("TS6: в auth нет подключения с нашим клиентом — повторю позже");
            RequestResync("нет активного подключения");
            return;
        }

        var connectionIds = new StringBuilder();
        foreach (var conn in connections.EnumerateArray())
        {
            if (conn.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            if (connectionIds.Length > 0)
            {
                connectionIds.Append(',');
            }

            connectionIds.Append(Int(conn, "id"));
        }

        ParseConnection(chosen);
        _preferredConnectionId = _connectionId;
        Log.Info($"TS6: подключения [{connectionIds}], выбрано {_connectionId}, свой clid={_ownClientId}, cid={_ownChannelId}");
        SetStatus("TeamSpeak 6: подключено");
        Publish();
    }

    /// <summary>Свой ли это клиент для указанного подключения (по данным auth).</summary>
    private bool IsSelfClient(int connId, int clientId)
        => clientId > 0 && _connectionClientIds.TryGetValue(connId, out var own) && own == clientId;

    private static bool ConnectionContainsClient(JsonElement conn, int clientId)
    {
        if (!conn.TryGetProperty("clientInfos", out var infos) || infos.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        foreach (var info in infos.EnumerateArray())
        {
            if (Int(info, "id") == clientId)
            {
                return true;
            }
        }

        return false;
    }

    private void ParseConnection(JsonElement conn)
    {
        lock (_stateLock)
        {
            _channels.Clear();
            _clients.Clear();
            _connectionId = Int(conn, "id");
            _ownClientId = Int(conn, "clientId");
            _serverName = "";

            if (conn.TryGetProperty("properties", out var serverProps) && serverProps.ValueKind == JsonValueKind.Object)
            {
                var name = Str(serverProps, "name");
                if (name.Length > 0)
                {
                    _serverName = name;
                }
            }

            if (conn.TryGetProperty("channelInfos", out var channelInfos))
            {
                ParseChannelInfos(channelInfos);
            }

            if (conn.TryGetProperty("clientInfos", out var clientInfos) && clientInfos.ValueKind == JsonValueKind.Array)
            {
                foreach (var info in clientInfos.EnumerateArray())
                {
                    var id = Int(info, "id");
                    var channelId = Int(info, "channelId");
                    if (id <= 0 || !info.TryGetProperty("properties", out var props))
                    {
                        continue;
                    }

                    _clients[id] = BuildClient(id, channelId, props, id == _ownClientId);
                }
            }

            if (_clients.TryGetValue(_ownClientId, out var own))
            {
                _ownChannelId = own.ChannelId;
            }
        }
    }

    private void ParseChannelInfos(JsonElement channelInfos)
    {
        if (channelInfos.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        if (channelInfos.TryGetProperty("rootChannels", out var roots) && roots.ValueKind == JsonValueKind.Array)
        {
            foreach (var ch in roots.EnumerateArray())
            {
                AddChannel(ch);
            }
        }

        if (channelInfos.TryGetProperty("subChannels", out var subs) && subs.ValueKind == JsonValueKind.Object)
        {
            foreach (var group in subs.EnumerateObject())
            {
                if (group.Value.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                foreach (var ch in group.Value.EnumerateArray())
                {
                    AddChannel(ch);
                }
            }
        }
    }

    private void AddChannel(JsonElement ch)
    {
        var id = Int(ch, "id");
        if (id <= 0 || !ch.TryGetProperty("properties", out var props))
        {
            return;
        }

        _channels[id] = new TsChannelState
        {
            Id = id,
            ParentId = ParseInt(Str(ch, "parentId")),
            Name = Str(props, "name"),
            Order = ParseInt(Str(ch, "order")),
        };
    }

    private void HandleChannels(JsonElement payload)
    {
        var connId = Int(payload, "connectionId");
        if (connId != 0 && connId != _connectionId)
        {
            return;
        }

        lock (_stateLock)
        {
            _channels.Clear();
            if (payload.TryGetProperty("info", out var info))
            {
                ParseChannelInfos(info);
            }
        }

        Publish();
    }

    private void HandleChannelUpsert(JsonElement payload, int envelopeConnId = 0)
    {
        var connId = ResolveConnId(payload, envelopeConnId);
        if (_connectionId == 0 || (connId != 0 && connId != _connectionId))
        {
            return;
        }

        var id = Int(payload, "channelId");
        if (id <= 0)
        {
            id = Int(payload, "id");
        }

        if (id <= 0 || !payload.TryGetProperty("properties", out var props))
        {
            RequestResync("channel upsert без id/свойств");
            return;
        }

        lock (_stateLock)
        {
            var parent = ParseInt(Str(payload, "parentId"));
            _channels.TryGetValue(id, out var old);
            var name = Str(props, "name");
            if (name.Length == 0 && old != null)
            {
                name = old.Name;
            }

            var order = Str(props, "order");
            _channels[id] = new TsChannelState
            {
                Id = id,
                ParentId = parent != 0 ? parent : old?.ParentId ?? 0,
                Name = name,
                Order = order.Length > 0 ? ParseInt(order) : old?.Order ?? 0,
            };
        }

        Publish();
    }

    private void HandleChannelDeleted(JsonElement payload, int envelopeConnId = 0)
    {
        var connId = ResolveConnId(payload, envelopeConnId);
        if (_connectionId == 0 || (connId != 0 && connId != _connectionId))
        {
            return;
        }

        var id = Int(payload, "channelId");
        if (id <= 0)
        {
            return;
        }

        lock (_stateLock)
        {
            _channels.Remove(id);
        }

        Publish();
    }

    private void HandleClientMoved(JsonElement payload, int envelopeConnId = 0)
    {
        var connId = ResolveConnId(payload, envelopeConnId);
        var clientId = Int(payload, "clientId");
        if (_connectionId == 0 || (connId != 0 && connId != _connectionId))
        {
            // Если наш клиент переместился на другом сервере — проверим арбитром, там ли микрофон
            // (если админ перетащил нас на фоновом сервере без микрофона, оверлей не должен сбиваться).
            if (IsSelfClient(connId, clientId))
            {
                KickArbiter();
            }

            return;
        }

        var newChannel = Int(payload, "newChannelId");
        if (newChannel <= 0)
        {
            newChannel = Int(payload, "channelToId");
        }

        var oldChannel = Int(payload, "oldChannelId");
        if (oldChannel <= 0)
        {
            oldChannel = Int(payload, "channelFromId");
        }

        if (TraceEnabled)
        {
            Log.Info($"TRACE moved conn={connId} client={clientId} new={newChannel} old={oldChannel} " +
                     $"rawNew={Int(payload, "newChannelId")} rawTo={Int(payload, "channelToId")} " +
                     $"rawChannel={Int(payload, "channelId")} own={_ownClientId} active={_connectionId}");
        }

        if (clientId <= 0)
        {
            return;
        }

        lock (_stateLock)
        {
            if (newChannel <= 0)
            {
                _clients.Remove(clientId);
            }
            else if (payload.TryGetProperty("properties", out var props) && props.ValueKind == JsonValueKind.Object)
            {
                var isSelf = clientId == _ownClientId;
                var baseClient = _clients.TryGetValue(clientId, out var previous)
                    ? previous
                    : new TsClientState { Id = clientId, IsSelf = isSelf };
                _clients[clientId] = ApplyProperties(baseClient, props).Copy(channelId: newChannel, isSelf: isSelf);
                if (isSelf)
                {
                    _ownChannelId = newChannel;
                }
            }
            else if (_clients.TryGetValue(clientId, out var existing))
            {
                _clients[clientId] = existing.Copy(channelId: newChannel);
                if (clientId == _ownClientId)
                {
                    _ownChannelId = newChannel;
                }
            }
            else if (oldChannel <= 0)
            {
                // Вошёл новый клиент, а свойств в событии нет — дочитаем полным снимком.
                RequestResync($"вход клиента {clientId} без свойств");
            }
        }

        Publish();
    }

    private void HandleClientPropertiesUpdated(JsonElement payload, int envelopeConnId = 0)
    {
        var connId = ResolveConnId(payload, envelopeConnId);
        var clientId = Int(payload, "clientId");
        if (_connectionId == 0 || (connId != 0 && connId != _connectionId))
        {
            // Обновление неактивного сервера не трогает состояние активного.
            return;
        }

        if (clientId <= 0 || !payload.TryGetProperty("properties", out var props))
        {
            return;
        }


        lock (_stateLock)
        {
            if (!_clients.TryGetValue(clientId, out var existing))
            {
                existing = new TsClientState { Id = clientId, IsSelf = clientId == _ownClientId };
                _clients[clientId] = existing;
            }

            _clients[clientId] = ApplyProperties(existing, props);
        }

        Publish();
    }

    private void HandleTalkStatus(JsonElement payload, int envelopeConnId = 0)
    {
        var connId = ResolveConnId(payload, envelopeConnId);
        var clientId = Int(payload, "clientId");
        var status = Int(payload, "status");
        if (TraceEnabled)
        {
            Log.Info($"TRACE talk conn={connId} client={clientId} status={status} active={_connectionId}");
        }
        if (_connectionId == 0 || (connId != 0 && connId != _connectionId))
        {
            // Фактическая речь возможна только на активном сервере; мьют/анмьют — нет.
            if (status == 1 && connId > 0)
            {
                if (IsSelfClient(connId, clientId))
                {
                    NoteActiveConnection(connId, "self talk");
                }
                else if (!_connectionClientIds.ContainsKey(connId))
                {
                    KickArbiter();
                }
            }

            return;
        }

        lock (_stateLock)
        {
            if (_clients.TryGetValue(clientId, out var client))
            {
                var talking = status == 1;
                if (client.Talking != talking)
                {
                    _clients[clientId] = client.Copy(talking: talking);
                }
            }
        }

        Publish();
    }

    private void HandleSelfProperty(JsonElement payload, int envelopeConnId = 0)
    {
        var connId = ResolveConnId(payload, envelopeConnId);
        var flag = Str(payload, "flag");
        var newValue = Bool(payload, "newValue");

        if (string.Equals(flag, "inputHardware", StringComparison.OrdinalIgnoreCase))
        {
            // Любое изменение владельца микрофона — повод немедленно сверить его с клиентом.
            KickArbiter();
        }

        if (TraceEnabled)
        {
            Log.Info($"TRACE self conn={connId} flag={flag} value={newValue} active={_connectionId}");
        }

        if (_connectionId == 0 || (connId != 0 && connId != _connectionId))
        {
            // Активен тот сервер, где реально захвачен микрофон (inputHardware=true) или идёт наша речь (flagTalking=true).
            if (connId > 0 &&
                (string.Equals(flag, "inputHardware", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(flag, "flagTalking", StringComparison.OrdinalIgnoreCase)) && newValue)
            {
                NoteActiveConnection(connId, flag + "=true");
            }
            else if (string.Equals(flag, "inputMuted", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(flag, "outputMuted", StringComparison.OrdinalIgnoreCase))
            {
                // При нажатии кнопок звука/микрофона в TS6 активный сервер мог смениться без события inputHardware.
                KickArbiter();
            }

            return;
        }

        lock (_stateLock)
        {
            if (_clients.TryGetValue(_ownClientId, out var me))
            {
                var updated = flag switch
                {
                    "flagTalking" => me.Copy(talking: newValue),
                    "inputMuted" => me.Copy(inputMuted: newValue),
                    "outputMuted" => me.Copy(outputMuted: newValue),
                    "isMuted" => me.Copy(inputMuted: newValue),
                    "away" => me.Copy(away: newValue),
                    _ => me,
                };

                if (!ReferenceEquals(updated, me))
                {
                    _clients[_ownClientId] = updated;
                }
            }
        }

        Publish();
    }

    private void HandleConnectStatus(JsonElement payload, int envelopeConnId = 0)
    {
        var connId = ResolveConnId(payload, envelopeConnId);
        var status = Int(payload, "status");
        Log.Info($"TS6: connectStatus={status} conn={connId} active={_connectionId}");
        KickArbiter();

        if (status == 0)
        {
            if (connId > 0)
            {
                _connectionClientIds.TryRemove(connId, out _);
            }

            if (_preferredConnectionId == connId)
            {
                _preferredConnectionId = 0;
            }

            if (connId == _connectionId || _connectionId == 0)
            {
                // Если остались другие подключённые серверы (2, 3, 4...) — не уходим в «не подключён»,
                // а сразу переключаемся на оставшийся живой сервер и ловим, где включат микрофон.
                if (!_connectionClientIds.IsEmpty)
                {
                    _fastReconnect = true;
                    RequestResync($"сервер {connId} отключён, переключаюсь на другой активный сервер");
                    return;
                }

                lock (_stateLock)
                {
                    _clients.Clear();
                    _channels.Clear();
                    _ownClientId = 0;
                    _ownChannelId = 0;
                }

                _connectionId = 0;
                SetStatus(Loc.Tr("Status_Ts6_NotConnected"));
                Publish();
            }

            return;
        }

        if (status == 4)
        {
            Log.Info($"TS6: подключение {connId} установлено");
            if (connId <= 0)
            {
                return;
            }

            var isEmpty = false;
            lock (_stateLock)
            {
                isEmpty = _clients.Count == 0 || _ownClientId == 0;
            }

            if (_connectionId == 0 || isEmpty)
            {
                _preferredConnectionId = connId;
                _fastReconnect = true;
                RequestResync($"connectStatus=4 conn={connId} (активное={_connectionId}, пусто={isEmpty})");
            }
            else if (connId != _connectionId)
            {
                Log.Info($"TS6: фоновое подключение {connId} активно, но оверлей уже на {_connectionId}");
            }
        }
    }

    private void HandleServerProperties(JsonElement payload, int envelopeConnId = 0)
    {
        var connId = ResolveConnId(payload, envelopeConnId);
        if (_connectionId == 0 || (connId != 0 && connId != _connectionId))
        {
            return;
        }

        if (payload.TryGetProperty("properties", out var props))
        {
            var name = Str(props, "name");
            if (name.Length > 0)
            {
                lock (_stateLock)
                {
                    _serverName = name;
                }

                Publish();
            }
        }
    }

    private TsClientState BuildClient(int id, int channelId, JsonElement props, bool isSelf)
    {
        var fresh = new TsClientState { Id = id, ChannelId = channelId, IsSelf = isSelf };
        var result = ApplyProperties(fresh, props);
        return result.Copy(isQuery: IsQueryClient(props));
    }

    /// <summary>
    /// Применяет к клиенту только те свойства, которые реально пришли в событии
    /// (в TS6 частичные обновления: clientUpdated присылает один-два ключа).
    /// </summary>
    private TsClientState ApplyProperties(TsClientState client, JsonElement props)
    {
        var nickname = Has(props, "nickname") ? Str(props, "nickname")
            : Has(props, "name") ? Str(props, "name")
            : null;

        bool? inputMuted = null;
        if (Has(props, "inputMuted"))
        {
            inputMuted = Bool(props, "inputMuted");
        }

        if (Has(props, "inputDeactivated"))
        {
            inputMuted = (inputMuted ?? false) || Bool(props, "inputDeactivated");
        }

        // isMuted — мьют на стороне сервера (не путать с inputMuted).
        if (Has(props, "isMuted"))
        {
            inputMuted = (inputMuted ?? false) || Bool(props, "isMuted");
        }

        bool? outputMuted = null;
        if (Has(props, "outputMuted"))
        {
            outputMuted = Bool(props, "outputMuted");
        }

        if (Has(props, "outputOnlyMuted"))
        {
            outputMuted = (outputMuted ?? false) || Bool(props, "outputOnlyMuted");
        }

        return client.Copy(
            nickname: nickname,
            inputMuted: inputMuted,
            outputMuted: outputMuted,
            talking: Has(props, "flagTalking") ? Bool(props, "flagTalking") : null,
            away: Has(props, "away") ? Bool(props, "away") : null,
            awayMessage: Has(props, "awayMessage") ? Str(props, "awayMessage") : null,
            prioritySpeaker: Has(props, "isPrioritySpeaker") ? Bool(props, "isPrioritySpeaker") : null,
            channelCommander: Has(props, "isChannelCommander") ? Bool(props, "isChannelCommander") : null,
            avatarHash: Has(props, "flagAvatar") ? Str(props, "flagAvatar") : null,
            serverGroups: Has(props, "serverGroups") ? Str(props, "serverGroups") : null,
            isQuery: IsQueryClient(props) ? true : null);
    }

    private static bool IsQueryClient(JsonElement props)
    {
        if (!Has(props, "type"))
        {
            return false;
        }

        return props.GetProperty("type").ValueKind switch
        {
            JsonValueKind.String => props.GetProperty("type").GetString()?.Contains("QUERY", StringComparison.OrdinalIgnoreCase) == true,
            JsonValueKind.Number => props.GetProperty("type").TryGetInt32(out var number) && number == 1,
            _ => false,
        };
    }

    private static bool Has(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out _);

    private void SetStatus(string status)
    {
        _status = status;
    }

    private void KickArbiter()
    {
        try
        {
            _arbiterSignal.Release();
        }
        catch (SemaphoreFullException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    /// <summary>
    /// Арбитр микрофона. Единственный надёжный маркер активного сервера — inputHardware своего клиента
    /// в ответе auth: микрофон захвачен ровно одним подключением. Живые события TS6 о смене вкладки
    /// приходят нерегулярно, поэтому при двух и более подключениях мы сами периодически сверяем флаг
    /// через короткий отдельный сокет (основной сокет и оверлей это не затрагивает).
    /// </summary>
    private async Task ArbiterAsync()
    {
        var ct = _stop.Token;
        while (!ct.IsCancellationRequested)
        {
            var kicked = false;
            try
            {
                var interval = (_knownConnectionCount >= 2 || _connectionId == 0) ? 1500 : 15000;
                kicked = await _arbiterSignal.WaitAsync(interval, ct);
                if (kicked)
                {
                    while (_arbiterSignal.Wait(0))
                    {
                    }

                    // Даём TS6 дописать флаги нового владельца микрофона.
                    await Task.Delay(150, ct);
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }

            if (!_authenticated || _resyncRequested)
            {
                continue;
            }

            try
            {
                await ArbitrateOnceAsync(kicked, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                Log.Info("TS6: арбитр микрофона — " + ex.Message);
            }
        }
    }

    private async Task ArbitrateOnceAsync(bool kicked, CancellationToken ct)
    {
        var snapshot = await QueryMicSnapshotAsync(ct);
        if (snapshot == null)
        {
            return;
        }

        _knownConnectionCount = snapshot.Value.ConnectionCount;
        var active = _connectionId;
        var connected = snapshot.Value.ConnectedIds;
        var owners = snapshot.Value.HardwareConnections;

        if (TraceEnabled)
        {
            Log.Info($"TRACE арбитр: серверов={connected.Count} [{string.Join(',', connected)}], микрофон=[{string.Join(',', owners)}], активное={active}, kicked={kicked}");
        }

        var target = 0;
        var reason = "";

        if (owners.Count > 0)
        {
            if (!owners.Contains(active))
            {
                target = owners[0];
                reason = $"арбитр: микрофон на сервере {target}";
            }
        }
        else if (connected.Count > 0 && (active == 0 || !connected.Contains(active)))
        {
            // Микрофон пока ни на одном из оставшихся серверов не активирован,
            // но активный сервер был закрыт — сразу показываем живой сервер и ждём включения микрофона.
            target = connected[0];
            reason = $"арбитр: переключение на живой сервер {target}";
        }

        if (target <= 0 || target == active)
        {
            return;
        }

        if (active != 0 && DateTime.UtcNow - _lastArbiterSwitch < TimeSpan.FromMilliseconds(1500))
        {
            return;
        }

        _lastArbiterSwitch = DateTime.UtcNow;
        NoteActiveConnection(target, reason);
    }

    private readonly record struct MicSnapshot(int ConnectionCount, List<int> ConnectedIds, List<int> HardwareConnections);

    /// <summary>Отдельный короткий сокет: auth → читаем, на каких подключениях inputHardware=true у своего клиента.</summary>
    private async Task<MicSnapshot?> QueryMicSnapshotAsync(CancellationToken ct)
    {
        if (string.IsNullOrEmpty(_getApiKey()))
        {
            return null;
        }

        using var ws = new ClientWebSocket();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(5));

        try
        {
            await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{_port}/"), cts.Token);
            await ws.SendAsync(
                new ArraySegment<byte>(Encoding.UTF8.GetBytes(BuildAuthJson())),
                WebSocketMessageType.Text,
                true,
                cts.Token);

            var buffer = new byte[16 * 1024];
            using var accumulator = new MemoryStream();
            while (ws.State == WebSocketState.Open)
            {
                var result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), cts.Token);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    return null;
                }

                accumulator.Write(buffer, 0, result.Count);
                if (!result.EndOfMessage)
                {
                    continue;
                }

                var text = Encoding.UTF8.GetString(accumulator.ToArray(), 0, (int)accumulator.Length);
                accumulator.SetLength(0);

                using var doc = JsonDocument.Parse(text);
                var root = doc.RootElement;
                if (Str(root, "type") != "auth")
                {
                    continue;
                }

                if (root.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.Object && Int(status, "code") != 0)
                {
                    return null;
                }

                if (!root.TryGetProperty("payload", out var payload) ||
                    !payload.TryGetProperty("connections", out var connections) ||
                    connections.ValueKind != JsonValueKind.Array)
                {
                    return null;
                }

                var count = 0;
                var connectedIds = new List<int>();
                var owners = new List<int>();
                var aliveIds = new HashSet<int>();
                foreach (var conn in connections.EnumerateArray())
                {
                    if (conn.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    var connId = Int(conn, "id");
                    var ownId = Int(conn, "clientId");
                    if (connId <= 0)
                    {
                        continue;
                    }

                    count++;
                    if (ownId <= 0 || !ConnectionContainsClient(conn, ownId))
                    {
                        continue;
                    }

                    aliveIds.Add(connId);
                    connectedIds.Add(connId);
                    _connectionClientIds[connId] = ownId;

                    if (!conn.TryGetProperty("clientInfos", out var infos) ||
                        infos.ValueKind != JsonValueKind.Array)
                    {
                        continue;
                    }

                    foreach (var info in infos.EnumerateArray())
                    {
                        if (Int(info, "id") != ownId ||
                            !info.TryGetProperty("properties", out var props) ||
                            props.ValueKind != JsonValueKind.Object)
                        {
                            continue;
                        }

                        if (Has(props, "inputHardware") && Bool(props, "inputHardware"))
                        {
                            owners.Add(connId);
                        }

                        break;
                    }
                }

                foreach (var key in _connectionClientIds.Keys)
                {
                    if (!aliveIds.Contains(key))
                    {
                        _connectionClientIds.TryRemove(key, out _);
                    }
                }

                return new MicSnapshot(Math.Max(count, connectedIds.Count), connectedIds, owners);
            }

            return null;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null;
        }
        catch (WebSocketException)
        {
            return null;
        }
        finally
        {
            try
            {
                ws.Abort();
            }
            catch
            {
            }
        }
    }

    private void RequestResync(string reason)
    {
        if (_resyncRequested)
        {
            return;
        }

        _resyncRequested = true;
        Log.Info("TS6: нужна полная синхронизация — " + reason);

        var receiveCts = _receiveCts;
        if (receiveCts != null)
        {
            try
            {
                receiveCts.Cancel();
            }
            catch
            {
            }
        }
    }

    /// <summary>
    /// Запоминает подключение, которое TS6 считает активным, и просит один ресинк,
    /// чтобы авторизация выбрала именно его. Без этого события с другим connectionId
    /// бесконечно вызывали реконнект.
    /// </summary>
    private void NoteActiveConnection(int connId, string reason)
    {
        if (connId <= 0 || connId == _connectionId || _resyncRequested)
        {
            return;
        }

        _preferredConnectionId = connId;
        _fastReconnect = true;

        // Повторный auth на том же сокете TS6 игнорирует (проверено по логу),
        // поэтому для смены вкладки переподключаемся — уже с запомненным connectionId.
        RequestResync($"{reason}: активное {connId}, текущее {_connectionId}");
    }

    private void Publish()
    {
        TsSnapshot snapshot;
        lock (_stateLock)
        {
            var channelName = _channels.TryGetValue(_ownChannelId, out var own) ? own.Name : "";
            var connected = _ownClientId > 0 && _ownChannelId > 0;
            snapshot = new TsSnapshot
            {
                Source = TsClientKind.Ts6,
                Connected = connected,
                Status = connected ? _status : (_status.Contains("подключено", StringComparison.OrdinalIgnoreCase) || _status.Contains("connected", StringComparison.OrdinalIgnoreCase) ? Loc.Tr("Status_Ts6_NotConnected") : _status),
                ServerName = _serverName,
                OwnClientId = _ownClientId,
                CurrentChannelId = _ownChannelId,
                ChannelName = channelName,
                Channels = _channels.Values.ToArray(),
                Clients = _clients.Values.ToArray(),
            };
        }

        Current = snapshot;
        SnapshotChanged?.Invoke(snapshot);
    }

    /// <summary>
    /// Жёстко закрываем сокет: CloseAsync ждёт ответа сервера и может зависнуть на минуты,
    /// а Abort освобождает ресурсы сразу.
    /// </summary>
    private void CloseSocket()
    {
        var authWait = Interlocked.Exchange(ref _authWaitCts, null);
        if (authWait != null)
        {
            try
            {
                authWait.Cancel();
                authWait.Dispose();
            }
            catch
            {
            }
        }

        var ws = Interlocked.Exchange(ref _ws, null);
        if (ws == null)
        {
            return;
        }

        try
        {
            ws.Abort();
        }
        catch
        {
            // не критично
        }

        try
        {
            ws.Dispose();
        }
        catch
        {
        }
    }

    private static string Str(JsonElement element, string name)
    {
        if (element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value))
        {
            return value.ValueKind switch
            {
                JsonValueKind.String => value.GetString() ?? "",
                JsonValueKind.Number => value.ToString(),
                JsonValueKind.True => "1",
                JsonValueKind.False => "0",
                _ => "",
            };
        }

        return "";
    }

    private static int Int(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var value))
        {
            return 0;
        }

        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number))
        {
            return number;
        }

        return int.TryParse(value.ToString(), out var parsed) ? parsed : 0;
    }

    private static bool Bool(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var value))
        {
            return false;
        }

        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.Number => value.TryGetInt32(out var number) && number != 0,
            JsonValueKind.String => value.GetString() is "1" or "true",
            _ => false,
        };
    }

    private static int ParseInt(string value) => int.TryParse(value, out var result) ? result : 0;

    private static string Truncate(string value, int max) => value.Length <= max ? value : value[..max] + "…";
}

