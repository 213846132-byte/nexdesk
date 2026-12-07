using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace NexDesk.Mesh.Core
{
    /// <summary>
    /// Shareable invite code: <c>NXM1-</c> + base64url(JSON). It carries the room
    /// title, EasyTier network name/secret and bootstrap peers so a friend can join
    /// with a single paste.
    /// </summary>
    public static class RoomCode
    {
        public const string Prefix = "NXM1-";

        private sealed class Payload
        {
            [JsonPropertyName("t")] public string Title { get; set; } = string.Empty;
            [JsonPropertyName("n")] public string Name { get; set; } = string.Empty;
            [JsonPropertyName("s")] public string Secret { get; set; } = string.Empty;
            [JsonPropertyName("p")] public List<string> Peers { get; set; } = new();
        }

        public static string Encode(MeshRoom room, IEnumerable<string> peers)
        {
            var payload = new Payload
            {
                Title = room.Title,
                Name = room.NetworkName,
                Secret = room.NetworkSecret,
                Peers = peers.Where(item => !string.IsNullOrWhiteSpace(item)).Distinct(StringComparer.OrdinalIgnoreCase).Take(8).ToList(),
            };
            byte[] json = JsonSerializer.SerializeToUtf8Bytes(payload);
            return Prefix + Convert.ToBase64String(json).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        }

        /// <summary>
        /// Decode an invite. Also accepts the manual form <c>网络名/密码</c> or
        /// <c>network-name secret</c> so EasyTier users can join without a code.
        /// </summary>
        public static MeshRoom Decode(string raw)
        {
            string text = (raw ?? string.Empty).Trim();
            int start = text.IndexOf(Prefix, StringComparison.OrdinalIgnoreCase);
            if (start >= 0)
            {
                string body = new string(text.Substring(start + Prefix.Length)
                    .TakeWhile(ch => char.IsLetterOrDigit(ch) || ch == '-' || ch == '_')
                    .ToArray());
                string base64 = body.Replace('-', '+').Replace('_', '/');
                base64 = base64.PadRight(base64.Length + (4 - base64.Length % 4) % 4, '=');
                Payload? payload;
                try
                {
                    payload = JsonSerializer.Deserialize<Payload>(Convert.FromBase64String(base64));
                }
                catch (Exception error)
                {
                    throw new FormatException("邀请码已损坏，请让房主重新复制。", error);
                }
                if (payload == null || string.IsNullOrWhiteSpace(payload.Name))
                {
                    throw new FormatException("邀请码缺少网络名称。");
                }
                return new MeshRoom
                {
                    Title = string.IsNullOrWhiteSpace(payload.Title) ? payload.Name : payload.Title,
                    NetworkName = payload.Name,
                    NetworkSecret = payload.Secret ?? string.Empty,
                    Peers = payload.Peers ?? new List<string>(),
                    IsOwner = false,
                };
            }

            string[] parts = text.Split(new[] { '/', ' ', '\t', '\n', '\r', '|' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 1 && parts.Length <= 2 && parts[0].Length >= 2)
            {
                return new MeshRoom
                {
                    Title = parts[0],
                    NetworkName = parts[0],
                    NetworkSecret = parts.Length == 2 ? parts[1] : string.Empty,
                    IsOwner = false,
                };
            }
            throw new FormatException("无法识别的邀请码。请粘贴以 NXM1- 开头的邀请码，或输入「网络名/密码」。");
        }
    }
}
