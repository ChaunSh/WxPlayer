# NewPlayer · 轻量级 WinUI 3 + .NET 10 网易云音乐第三方客户端

基于 **WinUI 3 (Windows App SDK 1.7) + .NET 10 + Microsoft.Graphics.Win2D** 构建的轻量级网易云音乐桌面客户端：
- **内核**：直接复用 [HyPlayer/HyPlayer](https://github.com/HyPlayer/HyPlayer) 的 `HyPlayer.NeteaseApi`（纯 `.NET 10` 实现，支持 EAPI/WeAPI/LinuxAPI、二维码登录 `type=3`、自动匿名凭证、设备声明与 `AdditionalParameters` 风控热配置）；
- **UI 与动效**：借鉴 LyricEase 的暗色 Fluent/Mica 视觉骨架、底部磨砂播放条与沉浸式播放页，使用 Win2D 实现 60fps 逐字卡拉OK扫光、弹簧阻尼滚动与封面高斯模糊流体背景；
- **内置桌面歌词**：对齐 [cnbluefire/HotLyric](https://github.com/cnbluefire/HotLyric) 的 WinUI 3 + Win2D 桌面歌词窗（独立透明置顶、卡拉OK逐字、描边阴影、5 套主题预设 + 自定义 ARGB 配色、鼠标穿透锁定、低功耗/自动帧率、全屏自动隐藏）；
- **音频引擎**：Windows 原生 `MediaPlayer`（MediaFoundation 流式解码 MP3/FLAC/AAC + 系统 SMTC 媒体栏 + 音频输出设备实时切换）。

> 历史归档：此前的 LyricEase UWP 复活版补丁与安装包源码已归档至 `Archive_Revived/`，并已发布至 [ChaunSh/LyricEase-Revived](https://github.com/ChaunSh/LyricEase-Revived)。

## 功能亮点

- **账号与风控**：二维码扫码登录、手机号登录、自动匿名游客态、设备注册与 `AdditionalParameters`（Cookies/Headers/EApiHeaders/DataTokens）可视化配置；
- **浏览与播放**：为你推荐（日推/推荐歌单/排行榜）、私人漫游 FM（含垃圾桶/模式切换）、我的音乐库（创建/收藏歌单 + 心动模式）、搜索发现（单曲/歌单/专辑/歌手）、歌单/专辑/歌手详情、网易云盘、最近播放历史；
- **桌面体验**：Unpackaged 非打包绿色运行、系统托盘驻留、全局快捷键（`Ctrl+Alt+P` 播放/暂停、`Ctrl+Alt+←/→` 切歌、`Ctrl+Alt+D` 桌面歌词、`Ctrl+Alt+L` 锁定/解锁桌面歌词）；
- **轻量缓存**：配置/会话/队列/历史存为 `%LOCALAPPDATA%\NewPlayer\*.json`，封面与歌词带容量上限 LRU 磁盘缓存，音频临播取链流式播放。

## 构建与运行

需要 `.NET 10 SDK` 与 Windows 10 19041+ / Windows 11（已安装 Windows App Runtime 1.7）：

```powershell
dotnet build NewPlayer.sln -c Release -p:Platform=x64
```

运行产物位于 `NewPlayer\bin\x64\Release\net10.0-windows10.0.22621.0\win-x64\NewPlayer.exe`。
