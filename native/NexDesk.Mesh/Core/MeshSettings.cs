using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace NexDesk.Mesh.Core
{
    /// <summary>A saved game room (one EasyTier virtual network).</summary>
    public sealed class MeshRoom
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N");
        public string Title { get; set; } = "联机房间";
        public string NetworkName { get; set; } = string.Empty;
        public string NetworkSecret { get; set; } = string.Empty;
        /// <summary>Extra bootstrap peers embedded by the room creator (e.g. its public IPv6 listener).</summary>
        public List<string> Peers { get; set; } = new();
        public bool IsOwner { get; set; }
        public DateTime CreatedAt { get; set; } = DateTime.Now;
        public DateTime? LastUsedAt { get; set; }

        public static MeshRoom CreateNew(string title)
        {
            return new MeshRoom
            {
                Title = string.IsNullOrWhiteSpace(title) ? "联机房间" : title.Trim(),
                NetworkName = "nxm-" + RandomToken(10),
                NetworkSecret = RandomToken(20),
                IsOwner = true,
            };
        }

        public static string RandomToken(int length)
        {
            const string alphabet = "abcdefghjkmnpqrstuvwxyz23456789";
            var bytes = RandomNumberGenerator.GetBytes(length);
            var builder = new StringBuilder(length);
            foreach (byte value in bytes)
            {
                builder.Append(alphabet[value % alphabet.Length]);
            }
            return builder.ToString();
        }
    }

    /// <summary>User settings persisted to %APPDATA%\NexDesk\mesh\settings.json.</summary>
    public sealed class MeshSettings
    {
        public const string DefaultSubnet = "10.144.144.0/24";

        public string Nickname { get; set; } = Environment.MachineName;
        public List<string> RelayPeers { get; set; } = new()
        {
            "tcp://public.easytier.cn:11010",
            "tcp://public.easytier.top:11010",
        };
        public string Subnet { get; set; } = DefaultSubnet;
        public string FixedIpv4 { get; set; } = string.Empty;
        public int ListenPort { get; set; } = 11010;

        // Gaming tuning switches.
        public bool BroadcastRelay { get; set; } = true;
        public bool LatencyFirst { get; set; } = true;
        public bool KcpProxy { get; set; } = true;
        public bool MultiThread { get; set; } = true;
        public bool TuneInterfaceMetric { get; set; } = true;
        public bool FirewallAllow { get; set; } = true;
        public bool MagicDns { get; set; }
        public bool ShareDirectAddresses { get; set; } = true;

        // Shell behaviour.
        public bool MinimizeToTray { get; set; } = true;
        public bool AutoReconnect { get; set; } = true;

        public List<MeshRoom> Rooms { get; set; } = new();
        public string? LastRoomId { get; set; }

        [JsonIgnore]
        public static string Directory => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "NexDesk", "mesh");

        [JsonIgnore]
        public static string FilePath => Path.Combine(Directory, "settings.json");

        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };

        public static MeshSettings Load()
        {
            try
            {
                if (File.Exists(FilePath))
                {
                    var loaded = JsonSerializer.Deserialize<MeshSettings>(File.ReadAllText(FilePath, Encoding.UTF8), JsonOptions);
                    if (loaded != null)
                    {
                        loaded.Normalize();
                        return loaded;
                    }
                }
            }
            catch
            {
                // Corrupt settings: fall back to defaults rather than refusing to start.
            }
            var settings = new MeshSettings();
            settings.Normalize();
            return settings;
        }

        public void Save()
        {
            System.IO.Directory.CreateDirectory(Directory);
            string temp = FilePath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(this, JsonOptions), new UTF8Encoding(false));
            File.Move(temp, FilePath, true);
        }

        private void Normalize()
        {
            if (string.IsNullOrWhiteSpace(Nickname))
            {
                Nickname = Environment.MachineName;
            }
            RelayPeers = (RelayPeers ?? new List<string>())
                .Select(item => item.Trim())
                .Where(item => item.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (string.IsNullOrWhiteSpace(Subnet))
            {
                Subnet = DefaultSubnet;
            }
            if (ListenPort is <= 0 or > 65535)
            {
                ListenPort = 11010;
            }
            Rooms ??= new List<MeshRoom>();
        }
    }
}
