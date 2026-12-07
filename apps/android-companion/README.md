# NexDesk Android Companion

NexDesk 原生 Android 主控端（Kotlin + Jetpack Compose + OkHttp），与 `packages/protocol` 协议保持一致。

## 核心能力

- **内置触控远程桌面**：无需额外客户端即可实时查看并触控操作 Windows 桌面，支持双指缩放拖拽、单击/双击/长按右键、滚轮、文字输入、快捷键、远程剪贴板同步、隐私防窥、多屏切换与远程终端。
- **极速直连与固定设备**：单框粘贴 9 位识别码与 6 位验证码即可发起协助；支持“记住此设备”，下次在固定设备列表一键免码直连。
- **高刷游戏串流**：支持调用 `stream.prepare` 一键拉起 Artemis / Moonlight 进行高帧率串流。
- **异地联机桥接**：支持解析与创建 `NXM1-` 邀请码、保存联机房间参数并一键跳转 EasyTier Android 客户端。

## 构建

- **环境要求**：JDK 17、Android SDK Platform 35、Gradle 8.11.1（AGP 8.7.3 / Kotlin 2.1.0）。
- **本地构建**：在本目录运行 `gradle :app:testDebugUnitTest :app:assembleDebug --no-daemon`。
- **云端构建**：GitHub Actions 工作流 `.github/workflows/android-release.yml` 会自动执行单元测试、构建并签名发布 `NexDesk-Android.apk`。
