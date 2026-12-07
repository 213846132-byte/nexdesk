# NexDesk Android Companion

NexDesk 的 Android 主控端原生工程，使用 Kotlin、Jetpack Compose、OkHttp WebSocket，与 `packages/protocol` 的 JSON wire frame 对齐。信令连接支持 `controller.auth`、`devices.list`、`session.connect_owned`、`session.connect_assist` 与 `rpc.request`；内置 `shell.exec`、`stream.prepare`、`power.wol`、`screen.capture` 等方法调用入口。离线设备 WOL 通过信令服 `/api/wol` 使用在线自有设备作为中继，并要求 Owner token。

## 构建

- Android Studio：打开 `apps/android-companion/`，安装 Android SDK Platform 37 与 JDK 17，然后在 Gradle 面板运行 `app > Tasks > build > assembleDebug`。
- 命令行：安装 Gradle 9.6 或兼容版本，并设置 `ANDROID_HOME`，在本目录运行 `gradle :app:assembleDebug`（AGP 9.5.3 需要 Gradle 9.6）。
- APK：`app/build/outputs/apk/debug/app-debug.apk`。
- ADB 安装：`adb install -r app/build/outputs/apk/debug/app-debug.apk`。

此目录不携带 Gradle Wrapper；可在 Android Studio 中由 IDE 管理 Gradle，或使用本机已安装的 Gradle。

## 连接与权限

1. 在信令地址中填写自己的 `wss://域名/ws`。只有受信任的开发环境才使用 `ws://`。
2. 自有设备输入 Owner token 后连接并刷新设备；临时协助可留空 token，填写目标端显示的 9 位协助码与 PIN。
3. 目标端仍须确认临时协助请求。获得会话后，快捷命令由 NexDesk Agent 的权限与安全护栏执行。
4. PowerShell 快捷框发送 `shell.exec`。标为 AI 的入口使用 `ai:android` actor，需要目标会话授予 `ai_automation` 范围。

## Artemis / Moonlight

在目标设备已安装 Apollo 且会话成功后，点“Artemis 串流”。客户端读取 `stream.prepare` 返回的 `artemisProfile`，优先使用其 `artemis://connect?...` 或 `art://` 深链，并尝试启动 Artemis (`com.limelight.noir`) 或 Moonlight (`com.limelight`)。两者均未安装或无法处理链接时，会提示安装指引并把 IPv6 主机地址复制到剪贴板。Android 端无法代替目标机安装 Apollo 或虚拟显示驱动。

串流推荐参数为 1920×1080、144 FPS、4:4:4 与虚拟屏；最终能力受 Apollo、GPU、驱动和链路影响。




