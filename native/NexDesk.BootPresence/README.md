# NexDesk 登录前在线服务

服务通过 Windows 服务控制管理器，在系统启动后以 `NT AUTHORITY\LocalService` 运行。信令的设备列表会显示独立的 `(boot presence)` 条目。服务负责注册和心跳，收到控制会话授权便关闭该会话。登录并打开 NexDesk 后，使用桌面 Agent 的设备条目开始新会话。重启会结束之前的控制会话。

服务仅创建到管理员指定的 `wss://` 信令地址的出站连接。需使用服务账号启动后可达的网络和可信 TLS 证书，个人用户会话的代理配置无法用于这里。服务进程没有桌面、输入、屏幕、命令执行或文件传输接口。

## 登录 Windows

开机在线的自有设备卡可以打开 Windows 远程桌面。目标机须已提供可用的远程桌面服务。填写自己确认过的主机名或 IP，在本机原生窗口核对地址，再通过 Windows 的凭据提示登录。此连接使用 Windows 自带的 [mstsc](https://learn.microsoft.com/windows-server/administration/windows-commands/mstsc)，需要网络直达，NexDesk 不接收 Windows 密码。未开通此服务或网络不可达时，仍需等待用户登录桌面。

## 管理员授权与启停

1. 在受保护的 Program Files 子目录下部署此项目的发布产物，且只允许管理员和 SYSTEM 修改。Windows 服务注册命令中的二进制绝对路径应加引号，参数为 `--service`。
2. 在启用前创建 `%ProgramData%\NexDeskBootPresence`，检查该目录没有重解析点，禁用继承并限制目录和 `presence.json` 的 ACL。SYSTEM 和 Administrators 有完全控制权，LocalService 有读取和遍历权。检查 ACL 后再配置凭据。
3. 在该目录放置 UTF-8 编码的 `presence.json`。使用管理员明确授权给该服务的令牌、独立的随机设备 ID 和 32 字节随机身份密钥。

   ```json
   {
     "enabled": true,
     "serverUrl": "wss://signaling.example.com/ws",
     "ownerToken": "<管理员明确为服务配置的信令令牌>",
     "deviceId": "boot-<随机 GUID，带连字符>",
     "trustIdentity": "<独立的 64 位小写十六进制随机密钥>",
     "label": "书房电脑"
   }
   ```

4. 配置文件与 ACL 就绪后，在管理员命令提示符注册并启动服务。示例路径以实际安装目录为准。网络断线由服务自身以 2–60 秒的退避间隔重连。

   ```cmd
   sc.exe create NexDeskBootPresence binPath= "\"C:\Program Files\NexDeskBootPresence\NexDesk.BootPresence.exe\" --service" obj= "NT AUTHORITY\LocalService" start= delayed-auto DisplayName= "NexDesk Boot Presence"
   sc.exe failure NexDeskBootPresence reset= 86400 actions= restart/5000/restart/30000/none/0
   sc.exe start NexDeskBootPresence
   ```

   可在 Windows 服务的「恢复」页查看和调整故障动作。[Windows 服务注册语法](https://learn.microsoft.com/en-us/windows-server/administration/windows-commands/sc-create)
5. 在 NexDesk 托盘点「本机远控诊断 → 管理开机在线服务」，即可打开 Windows 服务管理器。停用时先将该服务的启动类型改为「禁用」，再点「停止」。长期撤销授权可删除配置文件并在信令中心吊销对应令牌。桌面端有自己的授权和启动方式。

部署验收应在隔离测试机完成。测试在登录前用另一台机器确认设备条目在线、控制会话立即关闭，断网重连后在线状态恢复，服务停止并禁用后跨重启保持离线。
