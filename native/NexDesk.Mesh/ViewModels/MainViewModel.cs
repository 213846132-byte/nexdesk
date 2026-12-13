using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using NexDesk.Mesh.Core;

namespace NexDesk.Mesh.ViewModels
{
    public sealed class MainViewModel : ObservableObject, IDisposable
    {
        private const int MaxLogLines = 800;
        private const int MaxReconnects = 5;

        private readonly Dispatcher _dispatcher;
        private readonly EasyTierEngine _engine = new();
        private readonly GameFirewall _gameFirewall = new();
        private readonly SemaphoreSlim _roomGate = new(1);
        private volatile MeshSnapshot _firewallSnapshot = new();
        private bool _closing;
        private string _firewallPeerIpv4 = "";
        private string _firewallPort = "";
        private string? _firewallProtocol;
        private readonly MeshSettings _settings;
        private readonly Queue<string> _logLines = new();
        private readonly DispatcherTimer _logTimer;
        private bool _logDirty;
        private EasyTierBinaries? _binaries;
        private NodeSnapshot? _node;
        private CancellationTokenSource? _sessionCts;
        private int _reconnectAttempts;
        private volatile bool _userStopped = true;

        // Page navigation.
        private string _page = "lobby";

        // Status.
        private EngineState _state = EngineState.Stopped;
        private string _statusTitle = "未联机";
        private string _statusDetail = "创建一个房间，或粘贴好友发来的邀请码";
        private string _myIp = "—";
        private string _myNat = "—";
        private string _tuningStatus = string.Empty;
        private string _routeHint = string.Empty;
        private string _toast = string.Empty;
        private RoomItem? _currentRoom;
        private string _inviteCode = string.Empty;
        private string _engineStatus = "正在查找 EasyTier 引擎…";
        private bool _engineMissing;
        private bool _isDownloading;
        private string _downloadProgress = string.Empty;
        private string _createTitle = string.Empty;
        private string _joinCode = string.Empty;
        private string _logText = string.Empty;
        private string _relayText;
        private bool _isDiagnosing;
        private string _uptime = string.Empty;
        private int _p2pCount;
        private int _memberCount;
        private string _gameQuery = string.Empty;

        public MainViewModel(Dispatcher dispatcher)
        {
            _dispatcher = dispatcher;
            _settings = MeshSettings.Load();
            _relayText = string.Join(Environment.NewLine, _settings.RelayPeers);

            foreach (var room in _settings.Rooms.OrderByDescending(item => item.LastUsedAt ?? item.CreatedAt))
            {
                Rooms.Add(new RoomItem(room));
            }

            _engine.LogLine += line => AppendLog(line);
            _engine.StateChanged += (state, reason) => _dispatcher.BeginInvoke(() => OnEngineState(state, reason));
            _engine.SnapshotReceived += snapshot => _dispatcher.BeginInvoke(() => ApplySnapshot(snapshot));

            _logTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(400), DispatcherPriority.Background, (_, _) => FlushLog(), dispatcher);
            _logTimer.Start();

            var uptimeTimer = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, async (_, _) =>
            {
                UpdateUptime();
                if (!_closing && CurrentRoom != null && !await _gameFirewall.RevokeIfStaleAsync(IsFirewallScopeCurrent))
                {
                    RefreshFirewallStatus();
                    await DisconnectAsync();
                }
                RefreshFirewallStatus();
            }, dispatcher);
            uptimeTimer.Start();

            CreateRoomCommand = new AsyncCommand(_ => CreateRoomAsync(), ReportError, _ => !IsBusy);
            JoinRoomCommand = new AsyncCommand(_ => JoinRoomAsync(), ReportError, _ => !IsBusy && !string.IsNullOrWhiteSpace(JoinCode));
            ConnectRoomCommand = new AsyncCommand(p => p is RoomItem room ? ConnectAsync(room) : Task.CompletedTask, ReportError, _ => !IsBusy);
            DeleteRoomCommand = new AsyncCommand(p => DeleteRoomAsync(p as RoomItem), ReportError);
            CopyRoomInviteCommand = new RelayCommand(p => { if (p is RoomItem room) CopyInvite(room); });
            DisconnectCommand = new AsyncCommand(_ => DisconnectAsync(), ReportError, _ => State != EngineState.Stopped);
            CopyInviteCommand = new RelayCommand(_ => { if (CurrentRoom != null) CopyInvite(CurrentRoom); }, _ => CurrentRoom != null);
            CopyTextCommand = new RelayCommand(p => CopyText(p as string));
            PingPeerCommand = new AsyncCommand(p => PingPeerAsync(p as PeerItem), ReportError);
            ApplyTuningCommand = new AsyncCommand(_ => ApplyTuningAsync(true), ReportError, _ => IsConnected);
            GrantFirewallCommand = new AsyncCommand(_ => GrantFirewallAsync(), ReportError,
                _ => !_closing && IsAdministrator && IsConnected);
            RemoveFirewallCommand = new AsyncCommand(_ => RemoveFirewallAsync(), ReportError,
                _ => !_closing && IsAdministrator);
            RunDiagnosticsCommand = new AsyncCommand(_ => RunDiagnosticsAsync(), ReportError, _ => !IsDiagnosing);
            DownloadEngineCommand = new AsyncCommand(_ => DownloadEngineAsync(), ReportError, _ => !IsDownloading);
            SaveRelaysCommand = new RelayCommand(_ => SaveRelays());
            ApplyRelayPresetCommand = new RelayCommand(p => ApplyRelayPreset(p as string));
            OpenLogDirCommand = new RelayCommand(_ => OpenFolder(EasyTierEngine.LogDirectory));
            ClearLogCommand = new RelayCommand(_ => { lock (_logLines) _logLines.Clear(); LogText = string.Empty; });
            NavigateCommand = new RelayCommand(p => Page = p as string ?? "lobby");

            _ = _gameFirewall.InspectAsync();
            _ = InitializeEngineAsync();
        }

        // ── Collections ─────────────────────────────────────────────
        public ObservableCollection<RoomItem> Rooms { get; } = new();
        public ObservableCollection<PeerItem> Peers { get; } = new();
        public ObservableCollection<CheckItem> Checks { get; } = new();
        public IReadOnlyList<GameGuide> Games => string.IsNullOrWhiteSpace(GameQuery)
            ? GameGuides.All
            : GameGuides.All.Where(g =>
                g.Name.Contains(GameQuery.Trim(), StringComparison.OrdinalIgnoreCase) ||
                g.Mode.Contains(GameQuery.Trim(), StringComparison.OrdinalIgnoreCase) ||
                g.Ports.Contains(GameQuery.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();

        public string GameQuery
        {
            get => _gameQuery;
            set { if (Set(ref _gameQuery, value)) OnPropertyChanged(nameof(Games)); }
        }

        // ── Commands ────────────────────────────────────────────────
        public ICommand CreateRoomCommand { get; }
        public ICommand JoinRoomCommand { get; }
        public ICommand ConnectRoomCommand { get; }
        public ICommand DeleteRoomCommand { get; }
        public ICommand CopyRoomInviteCommand { get; }
        public ICommand DisconnectCommand { get; }
        public ICommand CopyInviteCommand { get; }
        public ICommand CopyTextCommand { get; }
        public ICommand PingPeerCommand { get; }
        public ICommand ApplyTuningCommand { get; }
        public ICommand GrantFirewallCommand { get; }
        public ICommand RemoveFirewallCommand { get; }
        public ICommand RunDiagnosticsCommand { get; }
        public ICommand DownloadEngineCommand { get; }
        public ICommand SaveRelaysCommand { get; }
        public ICommand ApplyRelayPresetCommand { get; }
        public ICommand OpenLogDirCommand { get; }
        public ICommand ClearLogCommand { get; }
        public ICommand NavigateCommand { get; }

        // ── Navigation ──────────────────────────────────────────────
        public string Page
        {
            get => _page;
            set
            {
                if (Set(ref _page, value))
                {
                    OnPropertyChanged(nameof(IsLobbyPage));
                    OnPropertyChanged(nameof(IsTuningPage));
                    OnPropertyChanged(nameof(IsGamesPage));
                    OnPropertyChanged(nameof(IsDiagPage));
                    if (value == "diag" && Checks.Count == 0)
                    {
                        RunDiagnosticsCommand.Execute(null);
                    }
                }
            }
        }

        public bool IsLobbyPage { get => Page == "lobby"; set { if (value) Page = "lobby"; } }
        public bool IsTuningPage { get => Page == "tuning"; set { if (value) Page = "tuning"; } }
        public bool IsGamesPage { get => Page == "games"; set { if (value) Page = "games"; } }
        public bool IsDiagPage { get => Page == "diag"; set { if (value) Page = "diag"; } }

        // ── Status ──────────────────────────────────────────────────
        public EngineState State
        {
            get => _state;
            private set
            {
                if (Set(ref _state, value))
                {
                    OnPropertyChanged(nameof(IsConnected));
                    OnPropertyChanged(nameof(IsIdle));
                    OnPropertyChanged(nameof(IsBusy));
                    OnPropertyChanged(nameof(IsStarting));
                    OnPropertyChanged(nameof(StatusKind));
                    CommandManager.InvalidateRequerySuggested();
                }
            }
        }

        public bool IsConnected => State == EngineState.Running;
        public bool IsStarting => State == EngineState.Starting;
        public bool IsIdle => State is EngineState.Stopped or EngineState.Faulted;
        public bool IsBusy => State is EngineState.Starting or EngineState.Stopping || IsDownloading;

        /// <summary>"idle" / "starting" / "online" / "error" for XAML triggers.</summary>
        public string StatusKind => State switch
        {
            EngineState.Running => "online",
            EngineState.Starting or EngineState.Stopping => "starting",
            EngineState.Faulted => "error",
            _ => "idle",
        };

        public string StatusTitle { get => _statusTitle; private set => Set(ref _statusTitle, value); }
        public string StatusDetail { get => _statusDetail; private set => Set(ref _statusDetail, value); }
        public string MyIp { get => _myIp; private set => Set(ref _myIp, value); }
        public string MyNat { get => _myNat; private set => Set(ref _myNat, value); }
        public string TuningStatus { get => _tuningStatus; private set => Set(ref _tuningStatus, value); }
        public string RouteHint { get => _routeHint; private set => Set(ref _routeHint, value); }
        public string Uptime { get => _uptime; private set => Set(ref _uptime, value); }
        public int MemberCount { get => _memberCount; private set { if (Set(ref _memberCount, value)) OnPropertyChanged(nameof(MemberSummary)); } }
        public int P2PCount { get => _p2pCount; private set { if (Set(ref _p2pCount, value)) OnPropertyChanged(nameof(MemberSummary)); } }
        public string MemberSummary => MemberCount <= 1 ? "等待好友加入…" : $"{MemberCount} 人在线 · {P2PCount}/{MemberCount - 1} 直连";

        public string Toast { get => _toast; private set => Set(ref _toast, value); }

        public RoomItem? CurrentRoom
        {
            get => _currentRoom;
            private set
            {
                if (_currentRoom != null) _currentRoom.IsActive = false;
                if (Set(ref _currentRoom, value))
                {
                    OnPropertyChanged(nameof(CurrentRoomTitle));
                }
                if (_currentRoom != null) _currentRoom.IsActive = true;
            }
        }

        public string CurrentRoomTitle => CurrentRoom?.Title ?? "—";
        public string InviteCode { get => _inviteCode; private set => Set(ref _inviteCode, value); }

        public string EngineStatus { get => _engineStatus; private set => Set(ref _engineStatus, value); }
        public bool EngineMissing { get => _engineMissing; private set => Set(ref _engineMissing, value); }
        public bool IsDownloading
        {
            get => _isDownloading;
            private set { if (Set(ref _isDownloading, value)) { OnPropertyChanged(nameof(IsBusy)); CommandManager.InvalidateRequerySuggested(); } }
        }
        public string DownloadProgress { get => _downloadProgress; private set => Set(ref _downloadProgress, value); }
        public bool IsAdministrator { get; } = NetDiagnostics.IsAdministrator();

        public string CreateTitle { get => _createTitle; set => Set(ref _createTitle, value); }
        public string JoinCode { get => _joinCode; set { if (Set(ref _joinCode, value)) CommandManager.InvalidateRequerySuggested(); } }
        public string LogText { get => _logText; private set => Set(ref _logText, value); }
        public bool IsDiagnosing { get => _isDiagnosing; private set { if (Set(ref _isDiagnosing, value)) CommandManager.InvalidateRequerySuggested(); } }

        // ── Settings (two-way, persisted immediately) ───────────────
        public string Nickname { get => _settings.Nickname; set { _settings.Nickname = value; SaveSettings(true); OnPropertyChanged(); } }
        public string FixedIpv4 { get => _settings.FixedIpv4; set { _settings.FixedIpv4 = value.Trim(); SaveSettings(true); OnPropertyChanged(); } }
        public string Subnet { get => _settings.Subnet; set { _settings.Subnet = value.Trim(); SaveSettings(true); OnPropertyChanged(); } }
        public int ListenPort { get => _settings.ListenPort; set { _settings.ListenPort = value; SaveSettings(true); OnPropertyChanged(); } }
        public bool BroadcastRelay { get => _settings.BroadcastRelay; set { _settings.BroadcastRelay = value; SaveSettings(true); OnPropertyChanged(); } }
        public bool LatencyFirst { get => _settings.LatencyFirst; set { _settings.LatencyFirst = value; SaveSettings(true); OnPropertyChanged(); } }
        public bool KcpProxy { get => _settings.KcpProxy; set { _settings.KcpProxy = value; SaveSettings(true); OnPropertyChanged(); } }
        public bool MultiThread { get => _settings.MultiThread; set { _settings.MultiThread = value; SaveSettings(true); OnPropertyChanged(); } }
        public bool MagicDns { get => _settings.MagicDns; set { _settings.MagicDns = value; SaveSettings(true); OnPropertyChanged(); } }
        public bool TuneInterfaceMetric { get => _settings.TuneInterfaceMetric; set { _settings.TuneInterfaceMetric = value; SaveSettings(false); OnPropertyChanged(); } }
        public string FirewallPeerIpv4 { get => _firewallPeerIpv4; set => Set(ref _firewallPeerIpv4, value); }
        public string FirewallPort { get => _firewallPort; set => Set(ref _firewallPort, value); }
        public string? FirewallProtocol { get => _firewallProtocol; set => Set(ref _firewallProtocol, value); }
        public IReadOnlyList<string> FirewallProtocols { get; } = new[] { "TCP", "UDP" };
        private GameFirewallStatus? _shownFirewallStatus;
        public string FirewallStatus => _gameFirewall.Status.Message;
        public bool FirewallWarning => _gameFirewall.Status.Warning;
        public string? FirewallExitWarning => _gameFirewall.ExitWarning;
        public bool ShareDirectAddresses { get => _settings.ShareDirectAddresses; set { _settings.ShareDirectAddresses = value; SaveSettings(false); OnPropertyChanged(); RefreshInvite(); } }
        public bool MinimizeToTray { get => _settings.MinimizeToTray; set { _settings.MinimizeToTray = value; SaveSettings(false); OnPropertyChanged(); } }
        public bool AutoReconnect { get => _settings.AutoReconnect; set { _settings.AutoReconnect = value; SaveSettings(false); OnPropertyChanged(); } }
        public string RelayText { get => _relayText; set => Set(ref _relayText, value); }

        // ── Engine bootstrap ────────────────────────────────────────
        private async Task InitializeEngineAsync()
        {
            _binaries = await Task.Run(EasyTierLocator.Find);
            if (_binaries == null)
            {
                EngineMissing = true;
                EngineStatus = "未找到 EasyTier 引擎";
                return;
            }
            EngineMissing = false;
            string version = await EasyTierLocator.ReadVersionAsync(_binaries);
            EngineStatus = $"EasyTier {version}";
        }

        private async Task<EasyTierBinaries> EnsureEngineAsync()
        {
            if (_binaries != null && File.Exists(_binaries.CorePath))
            {
                return _binaries;
            }
            await DownloadEngineAsync();
            return _binaries ?? throw new InvalidOperationException("EasyTier 引擎不可用");
        }

        private async Task DownloadEngineAsync()
        {
            IsDownloading = true;
            try
            {
                var progress = new Progress<string>(text => { DownloadProgress = text; AppendLog("[NexDesk] " + text); });
                _binaries = await EasyTierLocator.DownloadAsync(progress, CancellationToken.None);
                EngineMissing = false;
                EngineStatus = $"EasyTier {await EasyTierLocator.ReadVersionAsync(_binaries)}";
                ShowToast("EasyTier 引擎已就绪");
            }
            finally
            {
                IsDownloading = false;
            }
        }

        // ── Room flows ──────────────────────────────────────────────
        private async Task CreateRoomAsync()
        {
            var room = MeshRoom.CreateNew(string.IsNullOrWhiteSpace(CreateTitle) ? $"{Nickname} 的房间" : CreateTitle);
            var item = AddRoom(room);
            CreateTitle = string.Empty;
            await ConnectAsync(item);
        }

        private async Task JoinRoomAsync()
        {
            var decoded = RoomCode.Decode(JoinCode);
            var existing = Rooms.FirstOrDefault(item => item.Room.NetworkName == decoded.NetworkName);
            RoomItem target;
            if (existing != null)
            {
                existing.Room.NetworkSecret = decoded.NetworkSecret;
                existing.Room.Title = decoded.Title;
                existing.Room.Peers = decoded.Peers;
                existing.Refresh();
                target = existing;
            }
            else
            {
                target = AddRoom(decoded);
            }
            // Adopt relays carried by the invite so both sides meet on the same rendezvous server.
            MergeRelays(decoded.Peers.Where(IsRelayLike));
            JoinCode = string.Empty;
            await ConnectAsync(target);
        }

        private RoomItem AddRoom(MeshRoom room)
        {
            _settings.Rooms.Add(room);
            var item = new RoomItem(room);
            Rooms.Insert(0, item);
            SaveSettings(false);
            return item;
        }

        private async Task DeleteRoomAsync(RoomItem? item)
        {
            if (item == null)
            {
                return;
            }
            if (CurrentRoom == item && !IsIdle)
            {
                await DisconnectAsync();
            }
            _settings.Rooms.Remove(item.Room);
            Rooms.Remove(item);
            SaveSettings(false);
        }

        public async Task ConnectAsync(RoomItem item)
        {
            if (!IsAdministrator)
            {
                throw new InvalidOperationException("需要管理员权限才能创建虚拟网卡，请右键以管理员身份运行 NexDesk 联机。");
            }
            await _roomGate.WaitAsync();
            try
            {
                if (_closing) return;
                if (!await DisconnectCoreAsync())
                    throw new InvalidOperationException(FirewallStatus);
                var binaries = await EnsureEngineAsync();
                if (_closing) return;
                _userStopped = false;
                _reconnectAttempts = 0;
                StartEngine(binaries, item);
            }
            finally { _roomGate.Release(); }
        }

        private void StartEngine(EasyTierBinaries binaries, RoomItem item)
        {
            Peers.Clear();
            _firewallSnapshot = new();
            FirewallPeerIpv4 = "";
            FirewallPort = "";
            FirewallProtocol = null;
            _node = null;
            MyIp = "分配中…";
            MyNat = "检测中…";
            TuningStatus = string.Empty;
            RouteHint = string.Empty;
            MemberCount = 0;
            P2PCount = 0;
            CurrentRoom = item;
            item.Room.LastUsedAt = DateTime.Now;
            item.Refresh();
            _settings.LastRoomId = item.Room.Id;
            SaveSettings(false);
            RefreshInvite();
            Page = "lobby";

            _sessionCts?.Cancel();
            _sessionCts?.Dispose();
            _sessionCts = new CancellationTokenSource();
            _engine.Start(binaries, item.Room, _settings);
            _ = TuneWhenAdapterReadyAsync(_sessionCts.Token);
        }

        private async Task DisconnectAsync()
        {
            await _roomGate.WaitAsync();
            try { await DisconnectCoreAsync(); }
            finally { _roomGate.Release(); }
        }

        private async Task<bool> DisconnectCoreAsync()
        {
            _userStopped = true;
            _sessionCts?.Cancel();
            var revocation = _gameFirewall.RevokeAsync();
            try { await _engine.StopAsync(); }
            finally
            {
                if (!await revocation) AppendLog("[NexDesk] " + FirewallStatus);
                RefreshFirewallStatus();
            }
            _firewallSnapshot = new();
            _sessionCts?.Dispose();
            _sessionCts = null;
            Peers.Clear();
            MyIp = "—";
            MyNat = "—";
            MemberCount = 0;
            P2PCount = 0;
            RouteHint = string.Empty;
            TuningStatus = string.Empty;
            CurrentRoom = null;
            InviteCode = string.Empty;
            return await revocation;
        }

        private async Task TuneWhenAdapterReadyAsync(CancellationToken cancellationToken)
        {
            try
            {
                var nic = await GameNetTuner.WaitForAdapterAsync(TimeSpan.FromSeconds(40), cancellationToken);
                if (nic == null || cancellationToken.IsCancellationRequested)
                {
                    return;
                }
                await ApplyTuningAsync(false);
            }
            catch (OperationCanceledException)
            {
                // Session ended before the adapter appeared.
            }
        }

        private async Task ApplyTuningAsync(bool manual)
        {
            if (!TuneInterfaceMetric && !manual)
            {
                return;
            }
            TuningStatus = "正在调整虚拟网卡优先级…";
            string result = await GameNetTuner.ApplyMetricAsync();
            TuningStatus = result;
            AppendLog("[NexDesk] " + result);
            if (manual)
            {
                ShowToast(result);
            }
        }

        private async Task GrantFirewallAsync()
        {
            var lifetime = _sessionCts?.Token;
            var room = CurrentRoom;
            if (!IsAdministrator || !IsConnected || room == null || lifetime == null)
                throw new InvalidOperationException("请以管理员身份进入当前联机房间。");
            var snapshot = _firewallSnapshot;
            string ip = FirewallPeerIpv4.Trim();
            string peerId = snapshot.Peers.FirstOrDefault(peer => !peer.IsLocal && peer.Ipv4 == ip)?.Id ?? "";
            if (!int.TryParse(FirewallPort, NumberStyles.None, CultureInfo.InvariantCulture, out int port))
                throw new ArgumentException("请填写 1 到 65535 之间的本机游戏端口。");
            var scope = GameFirewallScope.Resolve(room.Room.Id, snapshot, peerId, ip, port, FirewallProtocol ?? "");
            var result = await _gameFirewall.GrantAsync(scope,
                () => !lifetime.Value.IsCancellationRequested && IsFirewallScopeCurrent(scope));
            RefreshFirewallStatus();
            AppendLog("[NexDesk] " + result.Message);
            ShowToast(result.Message);
        }

        private async Task RemoveFirewallAsync()
        {
            var result = await _gameFirewall.RemoveAllAsync();
            RefreshFirewallStatus();
            AppendLog("[NexDesk] " + result.Message);
            ShowToast(result.Message);
        }

        private bool IsFirewallScopeCurrent(GameFirewallScope scope) =>
            !_userStopped && _engine.State == EngineState.Running && scope.IsCurrent(CurrentRoom?.Room.Id, _firewallSnapshot);

        private void RefreshFirewallStatus()
        {
            var status = _gameFirewall.Status;
            if (_shownFirewallStatus == status) return;
            _shownFirewallStatus = status;
            OnPropertyChanged(nameof(FirewallStatus));
            OnPropertyChanged(nameof(FirewallWarning));
        }

        // ── Engine callbacks ────────────────────────────────────────
        private void OnEngineState(EngineState state, string? reason)
        {
            State = state;
            switch (state)
            {
                case EngineState.Starting:
                    StatusTitle = "正在连接…";
                    StatusDetail = $"正在加入「{CurrentRoomTitle}」，首次创建虚拟网卡可能需要几秒";
                    break;
                case EngineState.Running:
                    StatusTitle = "已联机";
                    StatusDetail = $"房间「{CurrentRoomTitle}」";
                    _reconnectAttempts = 0;
                    break;
                case EngineState.Stopping:
                    StatusTitle = "正在断开…";
                    break;
                case EngineState.Stopped:
                    StatusTitle = "未联机";
                    StatusDetail = "创建一个房间，或粘贴好友发来的邀请码";
                    break;
                case EngineState.Faulted:
                    StatusTitle = "连接中断";
                    StatusDetail = FriendlyError(reason);
                    TryAutoReconnect();
                    break;
            }
        }

        private void TryAutoReconnect()
        {
            if (_userStopped || !AutoReconnect || CurrentRoom == null || _binaries == null || _reconnectAttempts >= MaxReconnects)
            {
                return;
            }
            _reconnectAttempts++;
            int delay = Math.Min(15, 2 * _reconnectAttempts);
            StatusDetail += $"  ·  {delay} 秒后自动重连（第 {_reconnectAttempts}/{MaxReconnects} 次）";
            var room = CurrentRoom;
            var binaries = _binaries;
            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(delay) };
            timer.Tick += async (_, _) =>
            {
                timer.Stop();
                if (!_userStopped && State == EngineState.Faulted && CurrentRoom == room)
                {
                    await _roomGate.WaitAsync();
                    try
                    {
                        if (_closing || _userStopped || State != EngineState.Faulted || CurrentRoom != room) return;
                        if (await _gameFirewall.RevokeAsync() && !_closing)
                            StartEngine(binaries, room);
                        RefreshFirewallStatus();
                    }
                    catch (Exception error) { ReportError(error); }
                    finally { _roomGate.Release(); }
                }
            };
            timer.Start();
        }

        private static string FriendlyError(string? reason)
        {
            string text = reason ?? "未知错误";
            if (text.Contains("wintun", StringComparison.OrdinalIgnoreCase) || text.Contains("tun", StringComparison.OrdinalIgnoreCase) && text.Contains("denied", StringComparison.OrdinalIgnoreCase))
            {
                return "虚拟网卡创建失败：请确认以管理员身份运行，且 wintun.dll 与引擎在同一目录。";
            }
            if (text.Contains("address in use", StringComparison.OrdinalIgnoreCase) || text.Contains("10048"))
            {
                return "监听端口被占用：请在「加速设置」中更换本机监听端口，或关闭其他 EasyTier 实例。";
            }
            string firstLine = text.Split('\n').FirstOrDefault()?.Trim() ?? text;
            return firstLine.Length > 160 ? firstLine.Substring(0, 160) + "…" : firstLine;
        }

        private void ApplySnapshot(MeshSnapshot snapshot)
        {
            if (State != EngineState.Running)
            {
                return;
            }
            _firewallSnapshot = snapshot;
            if (snapshot.Node != null)
            {
                _node = snapshot.Node;
                MyIp = string.IsNullOrEmpty(snapshot.Node.Ipv4) ? "分配中…" : snapshot.Node.Ipv4;
                MyNat = NatTypes.Describe(snapshot.Node.UdpNatType);
            }

            var seen = new HashSet<string>();
            foreach (var peer in snapshot.Peers
                         .OrderByDescending(item => item.IsLocal)
                         .ThenBy(item => item.Hostname, StringComparer.OrdinalIgnoreCase))
            {
                string id = string.IsNullOrEmpty(peer.Id) ? peer.Hostname + peer.Ipv4 : peer.Id;
                seen.Add(id);
                var existing = Peers.FirstOrDefault(item => item.Id == id);
                if (existing == null)
                {
                    existing = new PeerItem(id);
                    if (peer.IsLocal) Peers.Insert(0, existing); else Peers.Add(existing);
                    if (!peer.IsLocal && Peers.Count > 1)
                    {
                        AppendLog($"[NexDesk] 成员加入：{peer.Hostname} {peer.Ipv4}");
                    }
                }
                existing.Update(peer);
            }
            for (int index = Peers.Count - 1; index >= 0; index--)
            {
                if (!seen.Contains(Peers[index].Id))
                {
                    AppendLog($"[NexDesk] 成员离开：{Peers[index].Hostname}");
                    Peers.RemoveAt(index);
                }
            }

            MemberCount = Peers.Count;
            P2PCount = Peers.Count(item => !item.IsSelf && item.IsP2P);
            int relayed = Peers.Count(item => !item.IsSelf && !item.IsP2P);
            RouteHint = relayed > 0
                ? $"{relayed} 位成员正在走中继：延迟会略高。双方开启 IPv6 / 路由器 UPnP，或使用自建中继可改善"
                : MemberCount > 1 ? "所有成员均已 P2P 直连，延迟最低" : string.Empty;
            StatusDetail = $"房间「{CurrentRoomTitle}」 · {MemberSummary}";
        }

        // ── Invite / clipboard ──────────────────────────────────────
        private void RefreshInvite()
        {
            InviteCode = CurrentRoom == null ? string.Empty : BuildInvite(CurrentRoom.Room);
        }

        private string BuildInvite(MeshRoom room)
        {
            var peers = new List<string>(room.Peers.Where(IsRelayLike));
            peers.AddRange(_settings.RelayPeers);
            if (ShareDirectAddresses)
            {
                foreach (var address in NetDiagnostics.GlobalIpv6Addresses())
                {
                    peers.Insert(0, $"tcp://[{address}]:{ListenPort}");
                }
            }
            return RoomCode.Encode(room, peers);
        }

        private static bool IsRelayLike(string peer)
        {
            // Direct IPv6 listeners of a previous host are transient; keep only DNS / IPv4 rendezvous peers.
            return !peer.Contains("://[", StringComparison.Ordinal);
        }

        private void CopyInvite(RoomItem room)
        {
            string code = BuildInvite(room.Room);
            string text = $"【NexDesk 联机】邀请你加入房间「{room.Title}」\r\n" +
                          "打开 NexDesk 联机 → 粘贴整段文字到「加入房间」即可，一起开黑！\r\n" +
                          code;
            CopyText(text, "邀请已复制，发给好友即可");
        }

        public void OfferClipboardInvite()
        {
            try
            {
                if (!IsIdle || !Clipboard.ContainsText())
                {
                    return;
                }
                string text = Clipboard.GetText();
                if (text.Contains(RoomCode.Prefix, StringComparison.OrdinalIgnoreCase) && text != JoinCode)
                {
                    var room = RoomCode.Decode(text);
                    if (Rooms.All(item => item.Room.NetworkName != room.NetworkName || !item.Room.IsOwner))
                    {
                        JoinCode = text.Trim();
                        ShowToast($"已从剪贴板识别到房间「{room.Title}」的邀请码");
                    }
                }
            }
            catch
            {
                // Clipboard may be locked by another process.
            }
        }

        private void CopyText(string? text, string? toast = null)
        {
            if (string.IsNullOrEmpty(text) || text == "—")
            {
                return;
            }
            for (int attempt = 0; attempt < 4; attempt++)
            {
                try
                {
                    Clipboard.SetText(text);
                    ShowToast(toast ?? $"已复制：{(text.Length > 40 ? text.Substring(0, 40) + "…" : text)}");
                    return;
                }
                catch
                {
                    Thread.Sleep(60);
                }
            }
            ShowToast("剪贴板被占用，复制失败");
        }

        // ── Tools ───────────────────────────────────────────────────
        private async Task PingPeerAsync(PeerItem? peer)
        {
            if (peer == null || string.IsNullOrEmpty(peer.Ipv4))
            {
                return;
            }
            peer.PingResult = "测速中…";
            using var ping = new Ping();
            var samples = new List<long>();
            int lost = 0;
            for (int index = 0; index < 5; index++)
            {
                try
                {
                    var reply = await ping.SendPingAsync(peer.Ipv4, 1500);
                    if (reply.Status == IPStatus.Success) samples.Add(reply.RoundtripTime); else lost++;
                }
                catch
                {
                    lost++;
                }
                await Task.Delay(150);
            }
            peer.PingResult = samples.Count == 0
                ? "Ping 不通（ICMP 可能被过滤。游戏端口放行与 Ping 独立）"
                : $"实测 {samples.Average():F0} ms · 抖动 {(samples.Max() - samples.Min())} ms · 丢包 {lost * 20}%";
        }

        private async Task RunDiagnosticsAsync()
        {
            IsDiagnosing = true;
            try
            {
                Checks.Clear();
                var results = await NetDiagnostics.RunAsync(_settings, _binaries ?? await Task.Run(EasyTierLocator.Find), _node, CancellationToken.None);
                foreach (var result in results)
                {
                    Checks.Add(new CheckItem(result));
                }
            }
            finally
            {
                IsDiagnosing = false;
            }
        }

        private void ApplyRelayPreset(string? preset)
        {
            RelayText = preset switch
            {
                "official" => "tcp://public.easytier.cn:11010\r\ntcp://public.easytier.top:11010",
                "community" => "tcp://public.easytier.top:11010\r\ntcp://easytier.public.kkrainbow.top:11010\r\ntcp://et.sh.suhoan.cn:11010",
                "direct" => string.Empty,
                _ => RelayText,
            };
            SaveRelays();
        }

        private void SaveRelays()
        {
            _settings.RelayPeers = RelayText
                .Split(new[] { '\r', '\n', ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(item => item.Trim())
                .Where(item => item.Contains("://", StringComparison.Ordinal))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            RelayText = string.Join(Environment.NewLine, _settings.RelayPeers);
            SaveSettings(true);
            RefreshInvite();
            ShowToast($"已保存 {_settings.RelayPeers.Count} 个中继服务器");
        }

        private void MergeRelays(IEnumerable<string> relays)
        {
            bool changed = false;
            foreach (string relay in relays)
            {
                if (!_settings.RelayPeers.Contains(relay, StringComparer.OrdinalIgnoreCase))
                {
                    _settings.RelayPeers.Add(relay);
                    changed = true;
                }
            }
            if (changed)
            {
                RelayText = string.Join(Environment.NewLine, _settings.RelayPeers);
                SaveSettings(false);
            }
        }

        private void SaveSettings(bool engineFlag)
        {
            try
            {
                _settings.Save();
            }
            catch (Exception error)
            {
                ShowToast("保存设置失败：" + error.Message);
                return;
            }
            if (engineFlag && IsConnected)
            {
                ShowToast("设置已保存，重新进入房间后生效");
            }
        }

        private static void OpenFolder(string path)
        {
            Directory.CreateDirectory(path);
            Process.Start(new ProcessStartInfo("explorer.exe", "\"" + path + "\"") { UseShellExecute = true });
        }

        private void UpdateUptime()
        {
            if (_engine.StartedAt is DateTime started && IsConnected)
            {
                var span = DateTime.Now - started;
                Uptime = span.TotalHours >= 1 ? $"{(int)span.TotalHours}:{span.Minutes:00}:{span.Seconds:00}" : $"{span.Minutes:00}:{span.Seconds:00}";
            }
            else
            {
                Uptime = string.Empty;
            }
        }

        // ── Logging & toasts ────────────────────────────────────────
        private void AppendLog(string line)
        {
            lock (_logLines)
            {
                _logLines.Enqueue(line);
                while (_logLines.Count > MaxLogLines)
                {
                    _logLines.Dequeue();
                }
                _logDirty = true;
            }
        }

        private void FlushLog()
        {
            lock (_logLines)
            {
                if (!_logDirty)
                {
                    return;
                }
                _logDirty = false;
                var builder = new StringBuilder();
                foreach (string line in _logLines)
                {
                    builder.AppendLine(line);
                }
                LogText = builder.ToString();
            }
        }

        private DispatcherTimer? _toastTimer;

        public void ShowToast(string message)
        {
            _dispatcher.BeginInvoke(() =>
            {
                Toast = message;
                _toastTimer?.Stop();
                _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3.2) };
                _toastTimer.Tick += (_, _) => { _toastTimer?.Stop(); Toast = string.Empty; };
                _toastTimer.Start();
            });
        }

        private void ReportError(Exception error)
        {
            AppendLog("[NexDesk] 错误：" + error.Message);
            ShowToast(error.Message);
        }

        public string TrayText => IsConnected ? $"NexDesk 联机 · {CurrentRoomTitle} · {MyIp}" : "NexDesk 联机 · 未联机";

        public async Task ShutdownAsync()
        {
            _closing = true;
            _userStopped = true;
            _sessionCts?.Cancel();
            await DisconnectAsync();
        }

        public void Dispose()
        {
            _logTimer.Stop();
            _engine.Dispose();
        }
    }
}
