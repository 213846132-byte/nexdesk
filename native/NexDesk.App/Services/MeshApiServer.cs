using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using NexDesk.Mesh.Core;

namespace NexDesk.App.Services;

internal sealed class MeshApiServer : IAsyncDisposable
{
    private const int DefaultPort = 18795;
    private const int MaxLogLines = 800;
    private const int MaxBodyBytes = 64 * 1024;
    private const int MaxReconnects = 5;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    private readonly HttpListener _listener = new();
    private readonly EasyTierEngine _engine = new();
    private readonly GameFirewall _gameFirewall = new();
    private readonly RemoteDiagnostics _remoteDiagnostics;
    private readonly SemaphoreSlim _stateGate = new(1);
    private readonly SemaphoreSlim _tunerGate = new(1);
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Queue<string> _logs = new();
    private readonly bool _isAdministrator = NetDiagnostics.IsAdministrator();
    private volatile MeshSettings _settings = MeshSettings.Load();
    private volatile MeshSnapshot _snapshot = new();
    private volatile string _tuningStatus = "";
    private volatile string _downloadProgress = "";
    private MeshRoom? _room;
    private EasyTierBinaries? _binaries;
    private Task<string>? _engineVersion;
    private Task? _download;
    private Task? _acceptLoop;
    private Task? _reconnectLoop;
    private Task? _autoTune;
    private Task? _firewallInspection;
    private CancellationTokenSource? _roomLifetime;
    private GameRoomProbe? _roomProbe;
    private DateTimeOffset? _retryAt;
    private int _reconnectAttempts;

    public int Port { get; }
    public bool MinimizeToTray => _settings.MinimizeToTray;
    public string? FirewallExitWarning => _gameFirewall.ExitWarning;
    private EngineState State => _room == null ? EngineState.Stopped :
        _roomLifetime == null ? EngineState.Faulted : _engine.State;

    public MeshApiServer(RemoteDiagnostics diagnostics)
    {
        _remoteDiagnostics = diagnostics;
        string? configured = Environment.GetEnvironmentVariable("NEXDESK_MESH_API_PORT");
        Port = string.IsNullOrWhiteSpace(configured) ? DefaultPort :
            int.TryParse(configured, out int port) && port is > 0 and <= 65535 ? port :
            throw new InvalidOperationException("NEXDESK_MESH_API_PORT 必须为 1 到 65535。");
        _listener.Prefixes.Add($"http://127.0.0.1:{Port}/");
        _engine.LogLine += AppendLog;
        _engine.SnapshotReceived += snapshot => _snapshot = snapshot;
    }

    public void Start()
    {
        try { _listener.Start(); }
        catch (HttpListenerException error)
        {
            throw new InvalidOperationException($"无法监听本机联机接口 127.0.0.1:{Port}。{error.Message}", error);
        }

        SetBinaries(EasyTierLocator.Find());
        _firewallInspection = _gameFirewall.InspectAsync();
        _acceptLoop = AcceptAsync(_shutdown.Token);
        _reconnectLoop = ReconnectAsync(_shutdown.Token);
    }

    private async Task AcceptAsync(CancellationToken cancellationToken)
    {
        var pending = new List<Task>();
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var context = await _listener.GetContextAsync().ConfigureAwait(false);
                pending.RemoveAll(task => task.IsCompleted);
                pending.Add(RespondAsync(context, cancellationToken));
            }
        }
        catch (HttpListenerException) when (cancellationToken.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (cancellationToken.IsCancellationRequested) { }
        finally { await Task.WhenAll(pending).ConfigureAwait(false); }
    }

    private async Task RespondAsync(HttpListenerContext context, CancellationToken cancellationToken)
    {
        var response = context.Response;
        try
        {
            response.Headers["Access-Control-Allow-Origin"] = "*";
            response.Headers["Access-Control-Allow-Methods"] = "GET, POST, OPTIONS";
            response.Headers["Access-Control-Allow-Headers"] = "Content-Type, Authorization";
            response.Headers["Cache-Control"] = "no-store";
            if (context.Request.HttpMethod == "OPTIONS")
            {
                response.StatusCode = 204;
                return;
            }

            // Loopback clients can call directly. Keep browser requests tied to the local console.
            string? origin = context.Request.Headers["Origin"];
            if (origin != null && (!Uri.TryCreate(origin, UriKind.Absolute, out var uri) ||
                uri.Scheme is not ("http" or "https") ||
                (uri.Host != "localhost" && uri.Host != "127.0.0.1" && uri.Host != "[::1]")))
                throw new ApiError(403, "请从本机 NexDesk 控制台访问联机接口。");

            var body = context.Request.HttpMethod == "POST"
                ? await ReadBodyAsync(context.Request, cancellationToken).ConfigureAwait(false)
                : default;
            string route = context.Request.HttpMethod + " " + context.Request.Url!.AbsolutePath.TrimEnd('/');
            object result = await DispatchAsync(route, body, cancellationToken).ConfigureAwait(false);
            await WriteJsonAsync(response, 200, result, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception error)
        {
            int status = error switch
            {
                ApiError api => api.Status,
                ArgumentException or JsonException or FormatException => 400,
                _ => 500,
            };
            if (status == 500) AppendLog($"[NexDesk] {error.Message}");
            try { await WriteJsonAsync(response, status, new { error = error.Message }, cancellationToken).ConfigureAwait(false); }
            catch (Exception writeError) when (writeError is IOException or HttpListenerException or ObjectDisposedException or OperationCanceledException) { }
        }
        finally { response.Close(); }
    }

    private static async Task<JsonElement> ReadBodyAsync(HttpListenerRequest request, CancellationToken cancellationToken)
    {
        if (!request.HasEntityBody) return default;
        if (request.ContentLength64 > MaxBodyBytes) throw new ApiError(413, "请求内容过长。");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        using var data = new MemoryStream();
        var buffer = new byte[4096];
        try
        {
            int bytes;
            while ((bytes = await request.InputStream.ReadAsync(buffer.AsMemory(), timeout.Token).ConfigureAwait(false)) != 0)
            {
                if (data.Length + bytes > MaxBodyBytes) throw new ApiError(413, "请求内容过长。");
                data.Write(buffer, 0, bytes);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new ApiError(408, "读取请求超时。");
        }
        using var document = JsonDocument.Parse(data.ToArray());
        if (document.RootElement.ValueKind != JsonValueKind.Object)
            throw new ApiError(400, "请求必须是 JSON 对象。");
        return document.RootElement.Clone();
    }

    private static async Task WriteJsonAsync(HttpListenerResponse response, int status, object result, CancellationToken cancellationToken)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(result, Json);
        response.StatusCode = status;
        response.ContentType = "application/json; charset=utf-8";
        response.ContentLength64 = json.Length;
        await response.OutputStream.WriteAsync(json.AsMemory(), cancellationToken).ConfigureAwait(false);
    }

    private async Task<object> DispatchAsync(string route, JsonElement body, CancellationToken cancellationToken)
    {
        switch (route)
        {
            case "GET /games":
                return new { games = GameGuides.All };
            case "GET /logs":
                lock (_logs) return new { lines = _logs.ToArray() };
            case "POST /logs/clear":
                lock (_logs) _logs.Clear();
                return new { ok = true };
            case "POST /ping":
                return await PingAsync(ReadString(body, "ip"), cancellationToken).ConfigureAwait(false);
            case "POST /remote/diagnostics":
                return await _remoteDiagnostics.RunAsync(cancellationToken).ConfigureAwait(false);
            case "POST /remote/diagnostics/fix":
                return await _remoteDiagnostics.FixAsync(ReadString(body, "fixId"), ReadString(body, "payload"), cancellationToken)
                    .ConfigureAwait(false);
            case "POST /diagnostics":
                return new
                {
                    checks = await NetDiagnostics.RunAsync(_settings, EasyTierLocator.Find(), _snapshot.Node, cancellationToken)
                        .ConfigureAwait(false),
                };
            case "POST /diagnostics/fix":
                return await RunDiagnosticFixAsync(ReadString(body, "fixId"), ReadString(body, "payload"), cancellationToken)
                    .ConfigureAwait(false);
            case "POST /tune":
                return new { ok = true, message = await TuneAsync(cancellationToken).ConfigureAwait(false) };
        }

        await _stateGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            switch (route)
            {
                case "GET /status":
                    return Status();
                case "POST /firewall/grant":
                    return await GrantGameFirewallAsync(body).ConfigureAwait(false);
                case "POST /firewall/remove":
                    return await _gameFirewall.RemoveAllAsync().ConfigureAwait(false);
                case "GET /room-check":
                    return GameRoomCheckStatus();
                case "POST /room-check/start":
                    return StartGameRoomCheck(body);
                case "POST /room-check/stop":
                    var probe = _roomProbe;
                    if (probe == null || probe.Result.Id != ReadString(body, "id"))
                        throw new ApiError(409, "这次联机实测已经结束或更换。");
                    await probe.StopAsync().ConfigureAwait(false);
                    return GameRoomCheckStatus();
                case "POST /rooms/create":
                    var room = MeshRoom.CreateNew(ReadString(body, "title"));
                    var created = CopySettings();
                    created.Rooms.Add(room);
                    await ConnectAsync(room, created).ConfigureAwait(false);
                    return Status();
                case "POST /rooms/join":
                    await JoinAsync(ReadString(body, "code")).ConfigureAwait(false);
                    return Status();
                case "POST /rooms/connect":
                    var saved = CopySettings();
                    await ConnectAsync(FindRoom(saved, ReadString(body, "roomId")), saved).ConfigureAwait(false);
                    return Status();
                case "POST /rooms/disconnect":
                    await DisconnectAsync().ConfigureAwait(false);
                    return Status();
                case "POST /rooms/delete":
                    var next = CopySettings();
                    var deleted = FindRoom(next, ReadString(body, "roomId"));
                    next.Rooms.Remove(deleted);
                    if (next.LastRoomId == deleted.Id) next.LastRoomId = null;
                    SaveSettings(next);
                    if (_room?.Id == deleted.Id) await DisconnectAsync().ConfigureAwait(false);
                    return Status();
                case "POST /rooms/invite":
                    string id = ReadString(body, "roomId");
                    return Invite(id.Length > 0 ? FindRoom(_settings, id) :
                        _room ?? throw new ApiError(404, "当前没有联机房间。"));
                case "POST /settings":
                    var updated = CopySettings(body);
                    SaveSettings(updated);
                    return new { ok = true, settings = PublicSettings(updated) };
                case "POST /relays/preset":
                    var preset = CopySettings();
                    preset.RelayPeers = ReadString(body, "preset") switch
                    {
                        "official" => new MeshSettings().RelayPeers,
                        "community" => new() { "tcp://public.easytier.top:11010", "tcp://easytier.public.kkrainbow.top:11010", "tcp://et.sh.suhoan.cn:11010" },
                        "direct" => new(),
                        _ => throw new ApiError(400, "未知的中继预设。"),
                    };
                    SaveSettings(preset);
                    return new { ok = true, settings = PublicSettings(preset) };
                case "POST /engine/download":
                    if (State is EngineState.Starting or EngineState.Running)
                        throw new ApiError(409, "请先断开联机再下载或修复引擎。");
                    bool started = _download is not { IsCompleted: false };
                    if (started)
                    {
                        _downloadProgress = "正在准备下载 EasyTier…";
                        _download = Task.Run(() => DownloadAsync(cancellationToken));
                    }
                    return new { ok = true, started };
                default:
                    throw new ApiError(404, "未找到联机接口。");
            }
        }
        finally { _stateGate.Release(); }
    }

    private object StartGameRoomCheck(JsonElement body)
    {
        var room = _room;
        var lifetime = _roomLifetime;
        if (room == null || lifetime == null || State != EngineState.Running || room.Id != ReadString(body, "roomId"))
            throw new ApiError(409, "请在当前已连接的联机房间内开始实测。");
        if (_roomProbe?.Result.SocketReleased == false)
            throw new ApiError(409, "已有联机实测在运行，请先结束这次实测。");
        if (!ReadRoomCheckFlag(body, "consent"))
            throw new ApiError(400, "请明确同意本次联机实测。");

        string mode = ReadString(body, "mode");
        string code = ReadString(body, "code");
        bool offer = mode == "offer";
        if ((!offer && mode != "join") || (offer && code.Length != 0))
            throw new ApiError(400, "请选择创建或输入队友的配对码。");
        if (!offer && (code.Length != 32 || !code.All(Uri.IsHexDigit)))
            throw new ApiError(400, "配对码必须为 32 位十六进制字符。");
        if (!body.TryGetProperty("port", out var field) || field.ValueKind != JsonValueKind.Number ||
            !field.TryGetInt32(out int port) || port is < 1 or > 65535)
            throw new ApiError(400, "请填写双方已配置的单个游戏 UDP 端口。");
        string game = ReadString(body, "game");
        string version = ReadString(body, "version");
        string mods = ReadString(body, "mods");
        if (game.Length is 0 or > 120 || version.Length is 0 or > 120 || mods.Length > 4096 ||
            (mods.Length == 0) != ReadRoomCheckFlag(body, "noMods"))
            throw new ApiError(400, "请填写游戏和版本，并填写实际模组列表或确认无模组。");

        string peerId = ReadString(body, "peerId");
        bool allowBroadcast = ReadRoomCheckFlag(body, "allowBroadcast");
        try
        {
            var target = GameRoomProbeTarget.Resolve(_snapshot, peerId, port, allowBroadcast);
            if (!GameRoomCheckScopeIsCurrent(target))
                throw new ApiError(409, "房间成员状态已变动，请刷新后重试。");
            if (offer) code = GameRoomProbe.NewCode();
            _roomProbe = new GameRoomProbe(room.Id, room.NetworkName, target,
                new GameRoomProbeOptions(game, version, mods, allowBroadcast), code, offer,
                () => GameRoomCheckScopeIsCurrent(target), lifetime.Token);
            return new { check = _roomProbe.Result, pairingCode = offer ? code : null };
        }
        catch (InvalidOperationException error) { throw new ApiError(409, error.Message); }
        catch (NetworkInformationException) { throw new ApiError(409, "暂时无法读取虚拟网卡状态，请重试。"); }
        catch (SocketException error) when (error.SocketErrorCode is SocketError.AddressAlreadyInUse or SocketError.AccessDenied)
        {
            throw new ApiError(409, "无法独占游戏 UDP 端口。请先关闭游戏或占用该端口的程序。");
        }
        catch (SocketException) { throw new ApiError(409, "无法在虚拟网卡上建立受限的 UDP 测试。"); }
    }

    private bool GameRoomCheckScopeIsCurrent(GameRoomProbeTarget target)
    {
        var snapshot = _snapshot;
        return _engine.State == EngineState.Running && DateTime.Now - snapshot.At < TimeSpan.FromSeconds(8) &&
            target.IsCurrent(snapshot);
    }

    private object GameRoomCheckStatus()
    {
        var probe = _roomProbe;
        bool roomExited = probe != null && _room == null;
        bool? exitAddressRemoved = null;
        if (roomExited && probe != null)
        {
            try { exitAddressRemoved = !GameRoomProbeTarget.HasRoomAddress(probe.LocalAddress); }
            catch (NetworkInformationException) { }
        }
        return new { check = probe?.Result, roomExited, exitAddressRemoved };
    }

    private static bool ReadRoomCheckFlag(JsonElement body, string name) =>
        body.ValueKind == JsonValueKind.Object && body.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.True;

    private async Task<object> RunDiagnosticFixAsync(string fixId, string payload, CancellationToken cancellationToken)
    {
        switch (fixId)
        {
            case "clean_dead_relays":
            {
                string message = await CleanDeadRelaysAsync(payload, cancellationToken).ConfigureAwait(false);
                return new { ok = true, message, settings = PublicSettings(_settings) };
            }
            case "patch_clash_verge":
            {
                var (ok, message) = NetDiagnostics.PatchClashVergeScript();
                return new { ok, message };
            }
            case "disable_adapter":
            {
                var (ok, message) = await NetDiagnostics.SetAdapterEnabledAsync(payload, false).ConfigureAwait(false);
                return new { ok, message };
            }
            case "enable_adapter":
            {
                var (ok, message) = await NetDiagnostics.SetAdapterEnabledAsync(payload, true).ConfigureAwait(false);
                return new { ok, message };
            }
            case "open_ncpa":
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("ncpa.cpl") { UseShellExecute = true });
                return new { ok = true, message = "已打开网络连接面板" };
            }
            case "tune_network":
            {
                string message = await TuneAsync(cancellationToken).ConfigureAwait(false);
                return new { ok = true, message };
            }
            case "download_engine":
            {
                await _stateGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    if (State is EngineState.Starting or EngineState.Running)
                        return new { ok = false, message = "请先断开当前房间再修复引擎" };
                    if (_download is not { IsCompleted: false })
                    {
                        _downloadProgress = "正在下载 EasyTier…";
                        _download = Task.Run(() => DownloadAsync(cancellationToken));
                    }
                    return new { ok = true, message = "已开始下载 EasyTier 引擎" };
                }
                finally { _stateGate.Release(); }
            }
            case "fix_all":
            {
                var actions = new List<string>();
                string relayMsg = await CleanDeadRelaysAsync("", cancellationToken).ConfigureAwait(false);
                if (!relayMsg.Contains("无需")) actions.Add(relayMsg);

                if (NetDiagnostics.FindClashVergeScript() is string script && !NetDiagnostics.IsClashVergeEasyTierDirect(script))
                {
                    var (ok, msg) = NetDiagnostics.PatchClashVergeScript();
                    actions.Add(ok ? "已写入 Clash Verge 直连规则（请重载 Clash 配置）" : msg);
                }

                if (GameNetTuner.FindAdapter() != null)
                {
                    string tuneMsg = await TuneAsync(cancellationToken).ConfigureAwait(false);
                    actions.Add(tuneMsg);
                }

                var checks = await NetDiagnostics.RunAsync(_settings, EasyTierLocator.Find(), _snapshot.Node, cancellationToken)
                    .ConfigureAwait(false);
                string summary = actions.Count > 0 ? string.Join("；", actions) : "所有可自动修复项均已就绪";
                return new { ok = true, message = summary, checks, settings = PublicSettings(_settings) };
            }
            default:
                throw new ApiError(400, $"未知修复操作：{fixId}");
        }
    }

    private async Task<string> CleanDeadRelaysAsync(string targetRelay, CancellationToken cancellationToken)
    {
        await _stateGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var next = CopySettings();
            if (next.RelayPeers.Count == 0) return "当前无中继配置，无需清理";

            var removed = new List<string>();
            if (!string.IsNullOrWhiteSpace(targetRelay))
            {
                if (next.RelayPeers.RemoveAll(r => string.Equals(r, targetRelay, StringComparison.OrdinalIgnoreCase)) > 0)
                    removed.Add(targetRelay);
            }
            else
            {
                var kept = new List<string>();
                foreach (string relay in next.RelayPeers)
                {
                    var probe = await NetDiagnostics.ProbeRelayAsync(relay, cancellationToken).ConfigureAwait(false);
                    if (probe.Level == CheckLevel.Fail) removed.Add(relay);
                    else kept.Add(relay);
                }
                next.RelayPeers = kept;
            }

            if (removed.Count == 0) return "未发现失效中继，无需清理";
            SaveSettings(next);
            return $"已移除 {removed.Count} 个失效中继";
        }
        finally { _stateGate.Release(); }
    }

    private async Task JoinAsync(string code)
    {
        var incoming = RoomCode.Decode(code);
        ValidateArgument(incoming.NetworkName, "网络名称");
        ValidateArgument(incoming.NetworkSecret, "网络密码");
        incoming.Peers = ValidateRelays(incoming.Peers);

        var next = CopySettings();
        var existing = next.Rooms.Find(item =>
            item.NetworkName == incoming.NetworkName && item.NetworkSecret == incoming.NetworkSecret);
        if (existing == null)
        {
            next.Rooms.Add(incoming);
        }
        else
        {
            incoming.Id = existing.Id;
            incoming.IsOwner = existing.IsOwner;
            incoming.CreatedAt = existing.CreatedAt;
            if (incoming.Peers.Count == 0) incoming.Peers = existing.Peers;
            next.Rooms[next.Rooms.IndexOf(existing)] = incoming;
        }

        var invitedRelays = incoming.Peers.Where(IsRelay).ToList();
        if (invitedRelays.Count > 0) next.RelayPeers = invitedRelays;
        await ConnectAsync(incoming, next).ConfigureAwait(false);
    }

    private async Task<GameFirewallResult> GrantGameFirewallAsync(JsonElement body)
    {
        if (!_isAdministrator) throw new ApiError(403, "调整 Windows 防火墙规则需要管理员权限。");
        string roomId = ReadString(body, "roomId");
        if (State != EngineState.Running || _room?.Id != roomId)
            throw new ApiError(409, "请先进入当前联机房间。");
        if (!body.TryGetProperty("port", out var field) || field.ValueKind != JsonValueKind.Number || !field.TryGetInt32(out int port))
            throw new ApiError(400, "请填写有效的本机游戏端口。");

        var scope = GameFirewallScope.Resolve(roomId, _snapshot, ReadString(body, "peerId"),
            ReadString(body, "peerIpv4"), port, ReadString(body, "protocol"));
        return await _gameFirewall.GrantAsync(scope,
            () => !_shutdown.IsCancellationRequested && GameFirewallScopeIsCurrent(scope)).ConfigureAwait(false);
    }

    private bool GameFirewallScopeIsCurrent(GameFirewallScope scope) =>
        State == EngineState.Running && scope.IsCurrent(_room?.Id, _snapshot);

    private async Task ConnectAsync(MeshRoom room, MeshSettings settings)
    {
        if (_download is { IsCompleted: false })
            throw new ApiError(409, "EasyTier 正在下载，请稍后再连接。");
        if (EasyTierLocator.Find() is not { } binaries)
            throw new ApiError(409, "未找到 EasyTier 引擎，请先下载或修复引擎。");
        SetBinaries(binaries);

        ValidateArgument(room.NetworkName, "网络名称");
        ValidateArgument(room.NetworkSecret, "网络密码");
        ValidateRelays(room.Peers);
        room.LastUsedAt = DateTime.Now;
        settings.LastRoomId = room.Id;
        if (!await DisconnectAsync().ConfigureAwait(false))
            throw new ApiError(409, _gameFirewall.Status.Message);
        SaveSettings(settings);
        _room = room;
        StartEngine(binaries, room);
    }

    private void StartEngine(EasyTierBinaries binaries, MeshRoom room)
    {
        _snapshot = new();
        _tuningStatus = "";
        _engine.Start(binaries, room, _settings);
        var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
        _roomLifetime = lifetime;
        if (_settings.TuneInterfaceMetric)
            _autoTune = TuneWhenReadyAsync(lifetime.Token);
    }

    private async Task<bool> DisconnectAsync()
    {
        _room = null;
        _retryAt = null;
        _reconnectAttempts = 0;
        try { return await EndRoomAttemptAsync().ConfigureAwait(false); }
        finally
        {
            await _engine.StopAsync().ConfigureAwait(false);
            _snapshot = new();
            _tuningStatus = "";
        }
    }

    private async Task<bool> EndRoomAttemptAsync()
    {
        var revocation = _gameFirewall.RevokeAsync();
        try
        {
            _roomLifetime?.Cancel();
            if (_roomProbe is { } probe) await probe.StopAsync().ConfigureAwait(false);
            if (_autoTune != null) await _autoTune.ConfigureAwait(false);
        }
        finally
        {
            _autoTune = null;
            _roomLifetime?.Dispose();
            _roomLifetime = null;
            await revocation.ConfigureAwait(false);
        }
        return await revocation.ConfigureAwait(false);
    }

    private async Task ReconnectAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                await _stateGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    if (_room != null && !await _gameFirewall.RevokeIfStaleAsync(GameFirewallScopeIsCurrent).ConfigureAwait(false))
                    {
                        AppendLog("[NexDesk] " + _gameFirewall.Status.Message);
                        await DisconnectAsync().ConfigureAwait(false);
                        continue;
                    }
                    if (_room == null || State == EngineState.Running)
                    {
                        _retryAt = null;
                        _reconnectAttempts = 0;
                    }
                    else if (State == EngineState.Faulted && _settings.AutoReconnect &&
                        _reconnectAttempts < MaxReconnects && _binaries != null)
                    {
                        if (_retryAt == null)
                        {
                            int delay = 2 * (_reconnectAttempts + 1);
                            _retryAt = DateTimeOffset.UtcNow.AddSeconds(delay);
                            AppendLog($"[NexDesk] {delay} 秒后自动重连（第 {_reconnectAttempts + 1}/{MaxReconnects} 次）");
                        }
                        else if (_retryAt <= DateTimeOffset.UtcNow)
                        {
                            _reconnectAttempts++;
                            _retryAt = null;
                            if (!await EndRoomAttemptAsync().ConfigureAwait(false)) continue;
                            try { StartEngine(_binaries, _room); }
                            catch (Exception error) { AppendLog($"[NexDesk] 重连失败：{error.Message}"); }
                        }
                    }
                    else
                    {
                        _retryAt = null;
                    }
                }
                finally { _stateGate.Release(); }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
    }

    private async Task TuneWhenReadyAsync(CancellationToken cancellationToken)
    {
        try
        {
            var adapter = await GameNetTuner.WaitForAdapterAsync(TimeSpan.FromSeconds(40), cancellationToken).ConfigureAwait(false);
            if (adapter?.OperationalStatus != OperationalStatus.Up ||
                !adapter.GetIPProperties().UnicastAddresses.Any(item => item.Address.AddressFamily == AddressFamily.InterNetwork))
                return;
            if (_settings.TuneInterfaceMetric)
                await TuneAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception error) { AppendLog($"[NexDesk] 自动优化失败：{error.Message}"); }
    }

    private async Task<string> TuneAsync(CancellationToken cancellationToken)
    {
        await _tunerGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _tuningStatus = "正在调整虚拟网卡优先级…";
            string message = await GameNetTuner.ApplyMetricAsync().ConfigureAwait(false);
            _tuningStatus = message;
            AppendLog("[NexDesk] " + message);
            return message;
        }
        finally { _tunerGate.Release(); }
    }

    private async Task DownloadAsync(CancellationToken cancellationToken)
    {
        try
        {
            var binaries = await EasyTierLocator.DownloadAsync(
                new DownloadProgress(message => _downloadProgress = message), cancellationToken).ConfigureAwait(false);
            await _stateGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                SetBinaries(binaries, refreshVersion: true);
                _downloadProgress = "EasyTier 引擎已就绪。";
            }
            finally { _stateGate.Release(); }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception error)
        {
            _downloadProgress = "下载失败：" + error.Message;
            AppendLog("[NexDesk] " + _downloadProgress);
        }
    }

    private void SetBinaries(EasyTierBinaries? binaries, bool refreshVersion = false)
    {
        if (_binaries == binaries && !refreshVersion) return;
        _binaries = binaries;
        _engineVersion = binaries == null ? null : EasyTierLocator.ReadVersionAsync(binaries);
    }

    private object Status()
    {
        var room = _room;
        var state = State;
        bool active = state is EngineState.Starting or EngineState.Running;
        var snapshot = active ? _snapshot : new MeshSnapshot();
        var node = snapshot.Node;
        var peers = snapshot.Peers;
        int relayed = peers.Count(peer => !peer.IsLocal && !peer.IsP2P);
        int direct = peers.Count(peer => !peer.IsLocal && peer.IsP2P);
        string routeHint = relayed > 0 ? $"{relayed} 位成员正在走中继" :
            direct > 0 ? "所有成员均已 P2P 直连" : "";
        if (_retryAt.HasValue) routeHint = $"等待自动重连（第 {_reconnectAttempts + 1}/{MaxReconnects} 次）";
        var invite = room == null ? new RoomInvite("", "") : Invite(room);
        var startedAt = active ? _engine.StartedAt : null;

        return new
        {
            embedded = true,
            running = state == EngineState.Running,
            state = state.ToString(),
            isAdministrator = _isAdministrator,
            engineInstalled = _binaries != null,
            engineVersion = _engineVersion is { IsCompletedSuccessfully: true } version ? version.Result : "",
            engineDir = _binaries?.Directory ?? "",
            isDownloading = _download is { IsCompleted: false },
            downloadProgress = _downloadProgress,
            roomId = room?.Id ?? "",
            roomTitle = room?.Title ?? "",
            networkName = room?.NetworkName ?? "",
            deviceName = EasyTierEngine.DeviceName,
            virtualIpv4 = node?.Ipv4 ?? peers.FirstOrDefault(peer => peer.IsLocal)?.Ipv4 ?? "",
            natType = NatTypes.Describe(node?.UdpNatType ?? 0),
            rpcPortal = active ? _engine.RpcPortal : "",
            startedAt,
            uptimeSec = startedAt is DateTime start ? (int)Math.Max(0, (DateTime.Now - start).TotalSeconds) : 0,
            tuningStatus = _tuningStatus,
            gameFirewall = _gameFirewall.Status,
            routeHint,
            invite.InviteCode,
            invite.InviteText,
            peers = peers.Select(peer => new
            {
                peer.Id, peer.Ipv4, peer.Hostname, peer.Cost, peer.IsLocal, peer.IsP2P, peer.LatencyMs, peer.LossRate,
                peer.RxBytes, peer.TxBytes, peer.Tunnel, natType = NatTypes.Describe(peer.NatType),
            }).ToArray(),
            rooms = _settings.Rooms.Select(item => new
            {
                item.Id, item.Title, item.NetworkName, item.IsOwner, item.CreatedAt, item.LastUsedAt, isActive = item.Id == room?.Id,
            }).ToArray(),
            settings = PublicSettings(_settings),
        };
    }

    private RoomInvite Invite(MeshRoom room)
    {
        var relays = room.Peers.Where(IsRelay).Concat(_settings.RelayPeers);
        var direct = _settings.ShareDirectAddresses
            ? NetDiagnostics.GlobalIpv6Addresses().Select(address => $"tcp://[{address}]:{_settings.ListenPort}")
            : Enumerable.Empty<string>();
        string code = RoomCode.Encode(room, direct.Concat(relays));
        return new RoomInvite(code, $"【NexDesk 联机】邀请你加入房间「{room.Title}」\r\n在 NexDesk 的「加入房间」中粘贴这段文字即可。\r\n{code}");
    }

    private static bool IsRelay(string peer) => !peer.Contains("://[", StringComparison.Ordinal);

    private static object PublicSettings(MeshSettings settings) => new
    {
        settings.Nickname, settings.RelayPeers, settings.Subnet, settings.FixedIpv4, settings.ListenPort,
        settings.BroadcastRelay, settings.LatencyFirst, settings.KcpProxy, settings.MultiThread, settings.TuneInterfaceMetric,
        settings.MagicDns, settings.ShareDirectAddresses, settings.MinimizeToTray, settings.AutoReconnect,
    };

    private MeshSettings CopySettings(JsonElement patch = default)
    {
        var fields = JsonSerializer.SerializeToElement(PublicSettings(_settings), Json).EnumerateObject()
            .ToDictionary(item => item.Name, item => item.Value, StringComparer.OrdinalIgnoreCase);
        if (patch.ValueKind == JsonValueKind.Object)
        {
            foreach (var field in patch.EnumerateObject())
            {
                if (!fields.ContainsKey(field.Name) || field.Value.ValueKind == JsonValueKind.Null)
                    throw new ApiError(400, $"无效的联机设置：{field.Name}。");
                fields[field.Name] = field.Value;
            }
        }
        var next = JsonSerializer.SerializeToElement(fields, Json).Deserialize<MeshSettings>(Json)!;
        next.Rooms = _settings.Rooms.Select(room => new MeshRoom
        {
            Id = room.Id, Title = room.Title, NetworkName = room.NetworkName, NetworkSecret = room.NetworkSecret,
            Peers = room.Peers.ToList(), IsOwner = room.IsOwner, CreatedAt = room.CreatedAt, LastUsedAt = room.LastUsedAt,
        }).ToList();
        next.LastRoomId = _settings.LastRoomId;
        return next;
    }

    private void SaveSettings(MeshSettings settings)
    {
        settings.Nickname = EasyTierEngine.SanitizeHostname(settings.Nickname);
        ValidateArgument(settings.Nickname, "昵称");
        settings.RelayPeers = ValidateRelays(settings.RelayPeers);
        settings.Subnet = settings.Subnet.Trim();
        settings.FixedIpv4 = settings.FixedIpv4.Trim();
        if (settings.ListenPort is < 1 or > 65535)
            throw new ApiError(400, "监听端口必须为 1 到 65535。");
        if (!IsIpv4Cidr(settings.Subnet, requirePrefix: true))
            throw new ApiError(400, "子网必须为 IPv4 CIDR，例如 10.144.144.0/24。");
        if (settings.FixedIpv4.Length > 0 && !IsIpv4Cidr(settings.FixedIpv4, requirePrefix: false))
            throw new ApiError(400, "固定地址必须为 IPv4 地址，可附带 CIDR 前缀。");
        settings.Save();
        _settings = settings;
    }

    private static bool IsIpv4Cidr(string value, bool requirePrefix)
    {
        string[] parts = value.Split('/');
        return IPAddress.TryParse(parts[0], out var ip) && ip.AddressFamily == AddressFamily.InterNetwork &&
            (parts.Length == 1 && !requirePrefix ||
                parts.Length == 2 && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int prefix) &&
                prefix is >= 0 and <= 32);
    }

    private static List<string> ValidateRelays(IEnumerable<string> values)
    {
        var relays = new List<string>();
        foreach (string value in values)
        {
            if (value == null) throw new ApiError(400, "中继地址必须为字符串。");
            string relay = value.Trim();
            if (relay.Length == 0) continue;
            ValidateArgument(relay, "中继地址");
            if (!Uri.TryCreate(relay, UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.Host))
                throw new ApiError(400, "中继地址应形如 tcp://example.com:11010。");
            relays.Add(relay);
        }
        return relays.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static void ValidateArgument(string value, string name)
    {
        if (value.StartsWith("-", StringComparison.Ordinal) || value.Contains('"') || value.Contains('\\') || value.Any(char.IsControl))
            throw new ApiError(400, $"{name}含有不支持的字符。");
    }

    private static MeshRoom FindRoom(MeshSettings settings, string roomId) =>
        settings.Rooms.Find(item => item.Id == roomId) ?? throw new ApiError(404, "找不到指定的联机房间。");

    private static string ReadString(JsonElement body, string name)
    {
        if (body.ValueKind == JsonValueKind.Undefined || !body.TryGetProperty(name, out var field)) return "";
        if (field.ValueKind != JsonValueKind.String) throw new ApiError(400, $"{name} 必须为字符串。");
        return field.GetString()!.Trim();
    }

    private static async Task<object> PingAsync(string ip, CancellationToken cancellationToken)
    {
        if (!IPAddress.TryParse(ip, out var target) || target.AddressFamily != AddressFamily.InterNetwork)
            throw new ApiError(400, "请输入有效的 IPv4 地址。");
        const int packetCount = 4;
        using var ping = new Ping();
        var samples = new List<long>();
        for (int packet = 0; packet < packetCount; packet++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var reply = await ping.SendPingAsync(target, 1200).ConfigureAwait(false);
                if (reply.Status == IPStatus.Success) samples.Add(reply.RoundtripTime);
            }
            catch (PingException) { }
            if (packet + 1 < packetCount) await Task.Delay(150, cancellationToken).ConfigureAwait(false);
        }

        bool reachable = samples.Count > 0;
        double? avgMs = reachable ? samples.Average() : null;
        long? jitterMs = reachable ? samples.Max() - samples.Min() : null;
        int lossPct = (packetCount - samples.Count) * 100 / packetCount;
        string summary = reachable ? $"实测 {avgMs:F0} ms · 抖动 {jitterMs} ms · 丢包 {lossPct}%" : "Ping 不通 · 丢包 100%";
        return new { ip, reachable, avgMs, jitterMs, lossPct, summary };
    }

    private void AppendLog(string line)
    {
        lock (_logs)
        {
            if (_logs.Count >= MaxLogLines) _logs.Dequeue();
            _logs.Enqueue(line);
        }
    }

    public async ValueTask DisposeAsync()
    {
        _shutdown.Cancel();
        _listener.Close();
        try
        {
            if (_acceptLoop != null) await _acceptLoop.ConfigureAwait(false);
            if (_firewallInspection != null) await _firewallInspection.ConfigureAwait(false);
            if (_reconnectLoop != null) await _reconnectLoop.ConfigureAwait(false);
            if (_download != null) await _download.ConfigureAwait(false);
        }
        finally
        {
            try { await DisconnectAsync().ConfigureAwait(false); }
            finally
            {
                _engine.Dispose();
                _stateGate.Dispose();
                _tunerGate.Dispose();
                _shutdown.Dispose();
            }
        }
    }

    private sealed record RoomInvite(string InviteCode, string InviteText);
    private sealed record DownloadProgress(Action<string> ReportMessage) : IProgress<string>
    {
        public void Report(string value) => ReportMessage(value);
    }

    private sealed class ApiError : Exception
    {
        public ApiError(int status, string message) : base(message) => Status = status;
        public int Status { get; }
    }
}
