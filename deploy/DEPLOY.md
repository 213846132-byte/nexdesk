# NexDesk 信令服务部署

本目录提供 Docker Compose、systemd 与 Windows WMI 脱离启动方式。生产环境必须配置随机 `NEXDESK_OWNER_TOKEN`；该 token 能注册自有 Agent、查看设备与审计记录，并触发 WOL，不能继续使用开发默认值。

## 1. DNS 与网络

建议为自有域名配置：

- `AAAA`：指向信令服务器的公网 IPv6 地址。
- `A`：可选，指向公网 IPv4 地址，供没有 IPv6 的网络连接；服务会在 IPv6 双栈不可用时退回 IPv4 监听。
- 将 `ctrl.example.com` 替换为你的域名，并确认 AAAA/A 记录指向同一台反代入口。

云防火墙和主机防火墙至少放行反代入口的 TCP 443；信令服务默认监听 TCP 18790，若反代与服务不在同机，需限制来源后放行该端口。远程桌面直连由 Agent 自己的端口和网络策略管理，不能把它误当成信令服务的监听端口。

生成强随机 token：

```sh
openssl rand -hex 32
```

不要把 token 写进仓库或提交 `.env`。如有泄漏，立即替换并重新部署。

## 2. Docker Compose

在服务器上从仓库根目录使用本目录的 Compose 文件：

```sh
cd /path/to/nexdesk/deploy
umask 077
printf 'NEXDESK_OWNER_TOKEN=%s\n' "$(openssl rand -hex 32)" > .env
docker compose up -d --build
docker compose logs -f signaling
```

`network_mode: host` 让 Node 直接使用宿主机网络栈，保留原生双栈 IPv6 行为，不做 Docker 端口映射。`deploy/data/` 持久保存设备历史与最近 500 条审计记录；生产备份应包含该目录。

检查健康状态：

```sh
curl -fsS http://[::1]:18790/health
```

## 3. Linux systemd

将仓库部署到 `/opt/nexdesk`，并按生产方式构建：

```sh
pnpm --filter @nexdesk/protocol build
pnpm --filter @nexdesk/signaling-server build
sudo useradd --system --home /nonexistent --shell /usr/sbin/nologin nexdesk
sudo install -d -m 0750 -o root -g nexdesk /etc/nexdesk
sudo sh -c 'umask 077; printf "NEXDESK_OWNER_TOKEN=%s\n" "'"$(openssl rand -hex 32)"'" > /etc/nexdesk/signaling.env'
sudo install -m 0644 deploy/nexdesk-signaling.service /etc/systemd/system/
sudo systemctl daemon-reload
sudo systemctl enable --now nexdesk-signaling
sudo systemctl status nexdesk-signaling
```

若项目放置路径不同，调整 service 中的 `WorkingDirectory` 与 `ExecStart`。信令状态由 systemd 写入 `/var/lib/nexdesk-signaling/state.json`。

## 4. Windows 脱离启动

先在仓库根目录完成 protocol 与 signaling-server 的构建。使用管理员 PowerShell 或具备所需防火墙配置权限的账户设置 token 后运行：

```powershell
$env:NEXDESK_OWNER_TOKEN = [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(32)).ToLowerInvariant()
.\deploy\start-signaling-detached.ps1
```

脚本通过 `Invoke-CimMethod Win32_Process.Create` 创建独立进程，服务不会随启动它的终端或 T3 Code 会话结束；日志写入 `deploy\logs\signaling.log`，状态写入 `deploy\data\state.json`。请安全保存生成的 token，并通过 Windows Defender 防火墙仅向必要网络开放 TCP 443/18790。

## 5. HTTPS / WSS 反向代理

反代必须启用 WebSocket Upgrade，并将 `/ws` 代理到 `127.0.0.1:18790`（同机部署）或信令服务的受限内网地址。将 `ctrl.example.com` 替换为真实域名。

### Caddy

```caddyfile
ctrl.example.com {
    reverse_proxy [::1]:18790
}
```

Caddy 会自动申请与续期 HTTPS 证书。项目内的 `Caddyfile.example` 可作为起点。

### Lucky

在 Lucky 中创建 HTTPS 反向代理：

1. 监听域名 `ctrl.example.com` 的 TCP 443，证书使用 ACME 自动签发。
2. 上游设为 `http://[::1]:18790`，开启 WebSocket/Upgrade 转发。
3. 保留客户端 `Host`，设置 `X-Forwarded-For` 与 `X-Real-IP`；不要把 18790 暴露给公网。
4. 如 Lucky 在另一台机器上，将上游改为服务内网 IPv6/IPv4 地址，并由防火墙限制仅 Lucky 可访问。

客户端使用 `wss://ctrl.example.com/ws`。上线后通过 `https://ctrl.example.com/health` 检查反代与健康接口。
