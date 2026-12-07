using System;
using NexDesk.Mesh.Core;

namespace NexDesk.Mesh.ViewModels
{
    public enum LatencyLevel
    {
        None,
        Good,
        Fair,
        Poor,
    }

    /// <summary>A member of the current virtual LAN, updated in place on each poll.</summary>
    public sealed class PeerItem : ObservableObject
    {
        private string _hostname = string.Empty;
        private string _ipv4 = string.Empty;
        private string _route = string.Empty;
        private bool _isP2P;
        private bool _isSelf;
        private string _latencyText = "-";
        private LatencyLevel _latencyLevel;
        private string _loss = "-";
        private string _nat = "-";
        private string _tunnel = "-";
        private string _traffic = string.Empty;
        private string _pingResult = string.Empty;

        public PeerItem(string id)
        {
            Id = id;
        }

        public string Id { get; }

        public string Hostname { get => _hostname; private set { if (Set(ref _hostname, value)) OnPropertyChanged(nameof(Initial)); } }
        public string Initial => string.IsNullOrEmpty(Hostname) ? "?" : Hostname.Substring(0, 1).ToUpperInvariant();
        public string Ipv4 { get => _ipv4; private set { if (Set(ref _ipv4, value)) OnPropertyChanged(nameof(DisplayIp)); } }
        public string DisplayIp => string.IsNullOrEmpty(Ipv4) ? "分配中…" : Ipv4;
        public string Route { get => _route; private set => Set(ref _route, value); }
        public bool IsP2P { get => _isP2P; private set => Set(ref _isP2P, value); }
        public bool IsSelf { get => _isSelf; private set => Set(ref _isSelf, value); }
        public string LatencyText { get => _latencyText; private set => Set(ref _latencyText, value); }
        public LatencyLevel LatencyLevel { get => _latencyLevel; private set => Set(ref _latencyLevel, value); }
        public string Loss { get => _loss; private set => Set(ref _loss, value); }
        public string Nat { get => _nat; private set => Set(ref _nat, value); }
        public string Tunnel { get => _tunnel; private set => Set(ref _tunnel, value); }
        public string Traffic { get => _traffic; private set => Set(ref _traffic, value); }
        public string PingResult { get => _pingResult; set => Set(ref _pingResult, value); }

        public void Update(PeerSnapshot snapshot)
        {
            Hostname = snapshot.Hostname;
            Ipv4 = snapshot.Ipv4;
            IsSelf = snapshot.IsLocal;
            IsP2P = snapshot.IsP2P;
            Route = snapshot.IsLocal ? "本机" : snapshot.IsP2P ? "P2P 直连" : snapshot.Cost.StartsWith("relay", StringComparison.OrdinalIgnoreCase)
                ? "中继 " + snapshot.Cost.Replace("relay", string.Empty)
                : string.IsNullOrEmpty(snapshot.Cost) ? "连接中" : snapshot.Cost;
            if (snapshot.LatencyMs is double ms)
            {
                LatencyText = ms < 10 ? $"{ms:F1} ms" : $"{ms:F0} ms";
                LatencyLevel = ms < 40 ? LatencyLevel.Good : ms < 90 ? LatencyLevel.Fair : LatencyLevel.Poor;
            }
            else
            {
                LatencyText = snapshot.IsLocal ? "—" : "-";
                LatencyLevel = LatencyLevel.None;
            }
            Loss = snapshot.LossRate;
            Nat = NatTypes.Describe(snapshot.NatType);
            Tunnel = string.IsNullOrEmpty(snapshot.Tunnel) || snapshot.Tunnel == "-" ? "-" : snapshot.Tunnel.ToUpperInvariant();
            Traffic = snapshot.RxBytes == "-" ? string.Empty : $"↓ {snapshot.RxBytes}  ↑ {snapshot.TxBytes}";
        }
    }

    public sealed class RoomItem : ObservableObject
    {
        private bool _isActive;

        public RoomItem(MeshRoom room)
        {
            Room = room;
        }

        public MeshRoom Room { get; }
        public string Title => Room.Title;
        public string Subtitle => (Room.IsOwner ? "我创建的 · " : "已加入 · ") +
            (Room.LastUsedAt is DateTime used ? "上次 " + used.ToString("MM-dd HH:mm") : "创建于 " + Room.CreatedAt.ToString("MM-dd HH:mm"));
        public string Initial => string.IsNullOrEmpty(Title) ? "#" : Title.Substring(0, 1).ToUpperInvariant();
        public bool IsActive { get => _isActive; set => Set(ref _isActive, value); }

        public void Refresh()
        {
            OnPropertyChanged(nameof(Title));
            OnPropertyChanged(nameof(Subtitle));
            OnPropertyChanged(nameof(Initial));
        }
    }

    public sealed class CheckItem
    {
        public CheckItem(CheckResult result)
        {
            Title = result.Title;
            Detail = result.Detail;
            Level = result.Level;
        }

        public string Title { get; }
        public string Detail { get; }
        public CheckLevel Level { get; }
        public string Glyph => Level switch
        {
            CheckLevel.Ok => "\uE73E",
            CheckLevel.Info => "\uE946",
            CheckLevel.Warn => "\uE7BA",
            _ => "\uE711",
        };
    }
}
