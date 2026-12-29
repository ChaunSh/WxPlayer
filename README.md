# WxPlayer

<img src="NewPlayer/Assets/app.png" width="84" height="84" alt="WxPlayer" />

> 轻量级、原生流畅的 **WinUI 3 + .NET 10** 第三方网易云音乐桌面客户端。

`WxPlayer` 结合了 **HyPlayer** 的网易云音乐接口内核、**LyricEase** 的 Fluent Design 界面美学与动效体验，以及 **HotLyric（热词）** 同款桌面歌词引擎，面向 Windows 10 / 11 提供低内存占用、开箱即用的本地听歌、歌词欣赏、云盘管理与高音质下载体验。

---

## 核心特性

### 界面与播放体验

- **随机播放**会打乱一次播放队列，之后按队列显示的顺序循环。播放中开启时保留当前歌曲与进度，退出随机播放时恢复原顺序。可以在队列中点歌、移除歌曲或插入下一首，原歌单顺序不变。
- **红心收藏**参考 [HyPlayer 的红心操作](https://github.com/HyPlayer/HyPlayer/blob/ddda9f49d42221a5d96667bfa4e1a5e7926b4168/HyPlayer/Features/Account/Services/AuthService.cs#L262-L332) 和[网易云接口实现](https://github.com/HyPlayer/HyPlayer.NeteaseProvider/blob/c11cd1278ed0b3a232242eded7e6d14d1c9f8683/HyPlayer.NeteaseProvider/NeteaseProvider.ProviderContracts.cs#L219-L258)。同一账号的操作依次提交，成功后同步更新播放栏、沉浸页、歌曲列表和私人 FM。打开「我喜欢的音乐」时会根据红心列表核对歌曲，并保留已有歌曲的相对顺序。
- **Fluent Design / Mica 视觉**：严格遵循 WinUI 3 设计规范与 LyricEase 布局风格，支持浅色 / 深色 / 跟随系统主题、实心 Fluent UI System 矢量图标、左侧可折叠导航栏与底部磨砂播放条。
- **沉浸全屏播放页**从底部滑入，背景由模糊的专辑封面缓慢流动形成。歌词随演唱节奏逐行错开滚动，连续短句会接续上一句的滚动速度。当前句带有柔和辉光，有逐字时间信息时，辉光随演唱进度推进。可切换翻译和罗马音，歌词大小支持自适应或按 60% 至 180% 缩放。
- **音质选择**支持从标准音质到超清母带的八个档位。在「设置 → 音频与播放」和「设置 → 下载」中可分别勾选要忽略的音质。先请求首选音质，首选不可用时逐档向下查找。如果实际返回的音质被忽略，则从它的下一档继续查找。预加载下一首时沿用播放设置。单曲和批量下载都遵循下载设置。
- **音频输出**可在「设置 → 音频与播放」中选择设备和模式。系统共享允许其他应用同时发声。音频直通使用 WASAPI 独占输出解码后的 PCM，保持音源采样率和声道数，位深按设备支持的格式协商。播放时可在设置中查看实际的 WASAPI 输出格式。
- **响度均衡**使用网易云播放链接随音源返回的增益和峰值，按歌曲应用固定增益，保留曲内动态。参考 [HyPlayer 的增益计算](https://github.com/HyPlayer/HyPlayer/blob/ddda9f49d42221a5d96667bfa4e1a5e7926b4168/HyPlayer/Platform/Playback/AudioServices/AudioGainCalculator.cs) 和 [适用音质](https://github.com/HyPlayer/HyPlayer.NeteaseProvider/blob/6af16957d6903d33919e82cb2e34185617745a81/HyPlayer.NeteaseProvider/Models/NeteaseMusicResource.cs)，环绕声、未知音质或缺少增益时保持原音量。缺少可靠峰值时只允许衰减。无需分析音频，预加载可独立关闭。
- **使用直通前请先调低耳放或音箱音量。** 直通绕过应用音量和响度均衡，不改写系统音量或静音状态。部分设备在独占模式下无法通过系统调节音量，详见[微软的音量控制说明](https://learn.microsoft.com/en-us/windows/win32/api/endpointvolume/nn-endpointvolume-iaudioendpointvolume)。暂停会释放独占设备，继续播放时重新打开。独占输出失败时会提示并将本曲切到共享模式，下一首重新尝试直通。
- **系统集成**支持 SMTC 系统媒体控制、音频输出设备切换、系统托盘驻留与全局快捷键。
- **内存管理**支持列表虚拟化、歌单内复用艺人和专辑信息、流式读写队列和封面。离开歌单或切歌时取消未完成的加载。手动翻阅歌词时会保留较多相邻行，恢复跟随后逐步释放远处的旧行。
- **HDR 歌词高亮**可在「设置 → 外观与常规」中开启。目标亮度默认为 600 尼特，可调范围为 100 至 2000 尼特。播放页和桌面歌词分别跟随所在屏幕的 Windows HDR 状态。目标高于屏幕报告的峰值时会限制亮度，低于系统 SDR 白色亮度时保留原有显示。桌面歌词沿用所选配色和卡拉 OK 开关。

### 热词同款桌面歌词

- 基于 `BlueFire.Toolkit.WinUI3` `TransparentBackdrop` 与真 HostBackdrop 亚克力悬浮，支持 8 方向自由拖动缩放与边界吸附重置。
- 支持双行策略（优先翻译 / 仅下一句 / 仅翻译 / 单行）、逐字卡拉 OK 扫光、边缘淡出、文字描边与阴影、歌词时间偏移微调。
- 内置 **8 套经典 6 色主题预设**与全自定义 `#AARRGGBB` 配色，支持主要字体及西文 / 日语假名 / 朝鲜谚文独立字体回退。
- 支持鼠标穿透锁定、暂停自动隐藏、全屏游戏/视频自动隐藏与低功耗帧率策略。

### 下载管理与音乐标签内嵌

- **独立「下载管理」页面**：侧边栏实时显示活跃下载数量角标，支持每首歌的下载进度条、字节数、音质与状态徽章、分类筛选（全部 / 下载中 / 已完成 / 已跳过或失败）、单曲取消/重试/资源管理器定位文件及历史持久化。
- **自定义命名与音质**：独立于在线播放音质的下载音质设置；支持 `{title}`、`{artist}`、`{album}`、`{index}` 命名模板与实时预览。
- **双重查重与重复文件策略**：下载队列防重复 + 本地目录跨格式（`.flac` / `.mp3` / `.m4a` / `.wav` / `.aac` / `.ogg` / `.opus`）查重，内置 4 种策略：
  - 跳过已存在文件（推荐）
  - 覆盖已有文件
  - 自动重命名保留副本
  - 仅当新音质更高时覆盖
- **纯流式元数据标签与专辑封面内嵌**：
  - **FLAC**：流式写入标准 `VORBIS_COMMENT`（歌名、歌手、唱片集艺术家、专辑、音轨号、歌词）与 `PICTURE` 前置高清专辑封面块 + `PADDING`。
  - **MP3**：流式写入标准 `ID3v2.3`（UTF-16LE BOM 编码的 `TIT2` / `TPE1` / `TPE2` / `TALB` / `TRCK`、`USLT` 歌词帧与 `APIC` 前置专辑封面帧）。
  - 80KB 分块流式处理，Hi-Res 无损大文件亦不暴涨内存；可选同步导出同目录 `.lrc` 歌词文件（含翻译）。

### 账号、发现与云盘

- **账号与风控**：仅提供二维码登录，过期自动刷新。登录后侧栏显示圆形头像。保留随机设备 ID、自动匿名游客态、设备声明以及 `X-Real-IP` / 代理 / `AdditionalParameters` 可视化配置。
- **歌单与曲目**支持宽窄布局、滚动吸顶、排序与筛选。点击艺人或专辑可前往对应页面，合作艺人可逐个打开。
- **搜索与浏览**支持热搜、输入联想、最近 12 次本地搜索和分类结果。浏览页的叠放横幅支持方向键、滑动、点击左右侧图和分页点切换。
- **完整音乐发现**：个性推荐（每日推荐 / 推荐歌单 / 排行榜）、浏览发现、私人漫游 FM、我的收藏、我的歌单（含心动模式）、聚合搜索（单曲 / 歌单 / 专辑 / 歌手）、最近播放历史。
- **网易云盘管理**：在「云盘歌曲」和「上传管理」之间切换。上传按文件排队，显示传输进度，支持取消、重试和清除已结束的记录。切换页面不中断上传，退出应用或切换账号会停止当前队列。

---

## 全局快捷键

| 快捷键           | 功能                            |
| ---------------- | ------------------------------- |
| `Ctrl + Alt + P` | 播放 / 暂停                     |
| `Ctrl + Alt + ←` | 上一首                          |
| `Ctrl + Alt + →` | 下一首                          |
| `Ctrl + Alt + D` | 显示 / 隐藏桌面歌词             |
| `Ctrl + Alt + L` | 锁定 / 解锁桌面歌词（鼠标穿透） |

---

## 安装与使用

### 方式一：直接下载安装程序（推荐）

前往 [Releases](https://github.com/ChaunSh/WxPlayer/releases) 页面下载最新版 **`WxPlayer-Setup-x.y.z-x64.exe`**。

WxPlayer 自 v1.2.0 起独立安装，可与 NewPlayer 共存。首次使用需要重新登录，旧版设置、队列和缓存不会自动迁移。

- 支持 **Windows 10 (19041+) / Windows 11 x64**；
- 已完整自包含 `.NET 10` 与 `Windows App SDK 1.7` 运行时，**无需额外安装任何运行库**；
- 支持仅当前用户安装（无需管理员权限）或为所有用户安装。

### 方式二：从源码构建

**环境要求**：

- Windows 10 (19041+) / Windows 11 x64
- [.NET 10 SDK](https://dotnet.microsoft.com/)
- 如需打包安装程序：安装 [Inno Setup 6](https://jrsoftware.org/isinfo.php)（`winget install JRSoftware.InnoSetup`）

**编译运行**：

```powershell
# 编译 Release x64
.\Build-NewPlayer.ps1

# 或直接使用 dotnet CLI
dotnet build NewPlayer.sln -c Release -p:Platform=x64
```

**发布完全自包含版本并打包安装程序**：

```powershell
.\installer\build-installer.ps1 -Version "1.2.0"
```

生成的安装包位于 `installer\Output\WxPlayer-Setup-1.2.0-x64.exe`。

---

## 项目结构

```text
WxPlayer/
├── NewPlayer/                    # WinUI 3 主程序源码
│   ├── Assets/                   # 图标、FluentUISystemIcons 字体与占位图
│   ├── Controls/                 # Win2D 歌词画布、流体封面背景、播放控制栏、热词桌面歌词控件
│   ├── Models/                   # 曲目、歌单、歌词、下载任务与应用配置模型
│   ├── Resources/                # 全局图标字典与资源定义
│   ├── Services/                 # 网易云接口封装、音频播放、下载管理、流式标签写入、缓存与托盘服务
│   └── Views/                    # 主窗口、沉浸播放页、桌面歌词窗、下载管理页、设置页与各内容页
├── libs/
│   └── HyPlayer.NeteaseApi/      # 网易云音乐 API 请求与加解密内核
├── installer/                    # Inno Setup 简体中文打包脚本与构建脚本
├── Build-NewPlayer.ps1           # 快速构建脚本
└── NewPlayer.sln                 # Visual Studio / dotnet 解决方案
```

---

## 数据与缓存路径

所有用户配置、会话、队列、下载历史与磁盘缓存均保存在本地用户目录（不写注册表配置）：

- `%LOCALAPPDATA%\WxPlayer\settings.json`：应用与桌面歌词设置
- `%LOCALAPPDATA%\WxPlayer\downloads.json`：下载历史记录
- `%LOCALAPPDATA%\WxPlayer\Cache\`：专辑封面与歌词 LRU 磁盘缓存（默认上限 256 MB，可在设置页一键清理）
- 默认歌曲下载目录：`%USERPROFILE%\Music\WxPlayer`（可在「设置 → 下载设置」自定义）

---

## 致谢与声明

- 感谢 [HyPlayer/HyPlayer](https://github.com/HyPlayer/HyPlayer) 提供的 `HyPlayer.NeteaseApi` 接口实现；
- 感谢 [cnbluefire/HotLyric](https://github.com/cnbluefire/HotLyric) 与 `BlueFire.Toolkit.WinUI3` 提供的 WinUI 3 透明桌面歌词设计参考与底层支撑；
- 界面设计与动效风格参考了 LyricEase。

> **免责声明**：本项目仅供个人学习与技术交流使用，所有音乐数据与版权均归网易云音乐及相关版权方所有。请支持正版音乐，严禁将本项目用于任何商业用途或侵权行为。
