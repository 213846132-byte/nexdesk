using System.Collections.Generic;

namespace NexDesk.Mesh.Core
{
    public sealed record GameGuide(string Name, string Mode, string Host, string Join, string Ports);

    /// <summary>Built-in cheat sheet for popular LAN-capable games.</summary>
    public static class GameGuides
    {
        public static IReadOnlyList<GameGuide> All { get; } = new List<GameGuide>
        {
            new("Minecraft Java 版", "直连 IP / 局域网",
                "进入单人世界 → Esc → 对局域网开放 → 记下聊天栏里的端口号",
                "多人游戏 → 直接连接 → 输入「房主虚拟IP:端口」；开启广播转发后也常会自动出现在局域网列表",
                "TCP 随机端口"),
            new("Minecraft 基岩版", "局域网广播",
                "设置 → 多人游戏 → 打开「对局域网玩家可见」",
                "游戏 → 好友 → 局域网游戏；搜不到时：服务器 → 添加服务器，地址填房主虚拟IP，端口 19132",
                "UDP 19132"),
            new("泰拉瑞亚 Terraria", "直连 IP",
                "多人模式 → 主持并游玩 → 选择角色与世界（默认端口 7777）",
                "多人模式 → 通过 IP 加入 → 输入房主虚拟IP → 端口 7777",
                "TCP 7777"),
            new("星露谷物语 Stardew Valley", "直连 IP",
                "合作 → 主持 → 新建/载入合作农场",
                "合作 → 加入 LAN 游戏 → 输入房主虚拟IP",
                "UDP 24642"),
            new("饥荒联机版 Don't Starve Together", "局域网广播",
                "主机 → 创建世界时服务器模式选择「局域网」",
                "浏览游戏 → 筛选器切到「局域网」即可看到房间",
                "UDP 10999-11000"),
            new("帝国时代 2 / 3（经典版）", "局域网广播",
                "多人游戏 → 局域网（TCP/IP）→ 创建游戏",
                "多人游戏 → 局域网 → 刷新房间列表；搜不到时可在游戏里使用房主的虚拟 IPv4 和实际监听端口直连",
                "UDP/TCP 2300-2400, 47624"),
            new("魔兽争霸 3（1.27 等经典版本）", "局域网广播",
                "局域网 → 创建游戏",
                "局域网 → 等待房间出现（依赖 UDP 6112 广播，需开启广播转发 + 网卡优先级）",
                "UDP/TCP 6112"),
            new("求生之路 2 / CS 1.6 / 起源引擎游戏", "控制台直连",
                "开启控制台，建图：map <地图名>，并确保 sv_lan 1",
                "控制台输入：connect 房主虚拟IP:27015",
                "UDP 27015"),
            new("英灵神殿 Valheim", "直连 IP",
                "开始游戏 → 选择世界 → 勾选「开启服务器」",
                "加入游戏 → 加入 IP → 房主虚拟IP:2456",
                "UDP 2456-2458"),
            new("幻兽帕鲁 Palworld", "专用服务器",
                "运行 PalServer 专用服务器（默认端口 8211）",
                "加入多人游戏（专用服务器）→ 底部输入 房主虚拟IP:8211",
                "UDP 8211"),
            new("Steam 好友联机游戏", "无需组网",
                "大多数 Steam 好友邀请（如双人成行、雾锁王国）走 Steam 网络",
                "直接用 Steam 邀请；只有游戏内提供「局域网 / IP 直连」选项时才需要 NexDesk 联机",
                "-"),
        };
    }
}
