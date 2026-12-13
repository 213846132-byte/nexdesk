# NexDesk Android Companion

NexDesk 原生 Android 主控端（Kotlin + Jetpack Compose + OkHttp），与 `packages/protocol` 协议保持一致。

## 核心能力

- **内置触控远程桌面**：无需额外客户端即可实时查看并触控操作 Windows 桌面，支持双指缩放拖拽、单击/双击/长按右键、滚轮、文字输入、快捷键、远程剪贴板同步、请求 Windows 显示器熄屏或唤醒（键鼠输入可能唤醒显示器）、多屏切换与远程终端。
- Windows 内置视频通过硬件 H.264 解码，直连请求 60 FPS，中继请求 30 FPS。桌面静止时主机会减少发帧，工具栏按实际绘制统计 FPS。首帧解码最多等待 5 秒。出画后如果画面停滞，直连约 350 毫秒、中继约 550 毫秒会请求关键帧。若持续没有新画面，直连 1.25 秒、中继 1.8 秒后触发重启，实际恢复时间还包括重新建流和解码。连续恢复失败会切换 JPEG。暂停再继续可重新尝试 H.264。远程桌面会定期刷新显示器列表，正在查看的显示器移除后会切到主屏或第一个可用屏幕。
- 默认网络变更或从长时间后台返回时会重新鉴权。已建立的自有和信任会话按此前授权范围恢复，临时协助需要重新发起。旧版保存项缺少信令地址时，需要重新协助并保存设备。
- 首次使用时在设置中填写信令地址，例如 `wss://signaling.example.com/ws`。升级会读取设备上已有的保存地址。
- **极速直连与固定设备**：单框粘贴 9 位识别码与 6 位验证码即可发起协助；支持“记住此设备”，下次在固定设备列表一键免码直连。
- **高刷游戏串流**：支持调用 `stream.prepare` 一键拉起 Artemis / Moonlight 进行高帧率串流。
- **异地联机桥接**：支持解析与创建 `NXM1-` 邀请码、保存联机房间参数并一键跳转 EasyTier Android 客户端。

## 构建

- **环境要求**：JDK 17、Android SDK Platform 35、Gradle 8.11.1（AGP 8.7.3 / Kotlin 2.1.0）。
- **本地构建**：在本目录运行 `gradle :app:testDebugUnitTest :app:assembleDebug --no-daemon`。
- **云端构建**：GitHub Actions 工作流 `.github/workflows/android-release.yml` 会自动执行单元测试、构建并签名发布 `NexDesk-Android.apk`。
