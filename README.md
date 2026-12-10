# PureTune

> 轻量级 Windows 原生桌面音乐播放器 · 基于 **.NET 10 WPF** 与 **BASS 0ms 无缝连播引擎**  
> 原作者：[i-han9](https://github.com/i-han9)

**[下载 Windows 64 位播放器](https://github.com/suma-bot/PureTune/releases/latest/download/PureTune-Windows-x64.zip)** · [查看发布说明](https://github.com/suma-bot/PureTune/releases/latest)

适用于 Windows 10 / 11。完整解压后双击 `PureTune.exe`，无需另装 .NET。

PureTune 是一款专为追求**极致低资源占用、流畅动效与原生质感**的 Windows 用户打造的第三方桌面音乐播放器，支持 **网易云音乐** 与 **QQ 音乐** 双平台自有账号接入。相比传统的 Chromium / Electron 套壳客户端，PureTune 基于 .NET 10 原生 WPF 构建，无内置浏览器内核开销，支持最小化及全屏游戏/视频场景下的自动低功耗瘦身模式。

---

## 界面预览

### 雅致红白主页
![PureTune 主页](docs/screenshots/home.jpg)

| 沉浸式双语歌词页 | 纯享封面模式 |
| :---: | :---: |
| ![沉浸式双语歌词页](docs/screenshots/lyrics.jpg) | ![纯享封面模式](docs/screenshots/cover-focus.jpg) |

---

## 核心特性

- **极低系统资源占用**
  - 原生 .NET 10 WPF 渲染，零 Electron / Chromium 内存包袱；
  - 歌曲列表启用虚拟化，封面分大小缓存，歌词按需更新；
  - **游戏与全屏场景自动低功耗**：最小化或被其他全屏窗口遮住时，降低界面更新频率，释放大封面与部分缓存，音频继续播放。前台活动播放不再定时强制回收整个托管堆。
- **采样级 0ms 无缝连播（Gapless Playback）**
  - 基于 `BASS + BASSmix + BASSFLAC` 单一常开 48kHz Float32 混音管线，切歌不断流、不重开声卡；
  - 正常串流在临近曲尾时按需预热下一首解码流，不将音频写入磁盘；
  - 支持可调节的**暂停柔和淡出**（关闭 / 0.4s / 0.65s / 1.0s）。
- **高颜值原生界面与 6 套纯中性配色**
  - 内置 6 套高对比配色：**雅致红白（默认） / 极简纯白 / 暖纸素白 / 石墨深灰 / 纯粹极黑 / 流光沉浸**；
  - 沉浸式歌词页支持封面主色动态氛围背景、逐句平滑居中滚动、景深模糊、外文双语歌词切换（`译`）以及点击封面进入**纯享封面模式**；
  - 内置**桌面顶层悬浮歌词**（支持多行滚动与传统单行双模式、透明度与字号调节、以及 Win32 `WS_EX_TRANSPARENT` 鼠标穿透纯展示模式）。
- **关闭到系统托盘**
  - 默认点击主窗口的关闭按钮时，音乐继续播放。单击托盘图标可恢复窗口，右键选择「退出 PureTune」可完全退出；在「偏好设置 → 窗口行为」中可关闭此选项。
- **丝滑流畅交互**
  - 60 / 120 / 144 Hz 刷新率自适应，封面异步解码并发限流与按帧分批上屏，列表滚动与封面加载不掉帧。
- **网易云音乐 & QQ 音乐双平台自有账号接入**
  - 支持用户通过本人合法账号扫码登录 **网易云音乐** 与 **QQ 音乐**，并在两套音源间一键无缝切换；
  - 严格按各自平台官方权益同步个人歌单、红心、收藏专辑与对应音质挡位。

### 与上游仓库的功能差异说明（重要）
- **本仓库已刻意移除「每日推荐」与「歌曲漫游」功能**（包括侧边栏入口、首页每日推荐横幅及相关接口调用）。上游仓库（`i-han9/PureTune`）保留了这两项功能，但本分支不提供、也不应重新加回，以免同步上游或后续开发时误恢复。

---

## 音乐云盘和混合歌单

**音乐云盘是本人网易云音乐账号的云盘。** 点左侧「音乐云盘」，登录上传这些歌曲的网易云账号，即可浏览、播放、刷新和加载更多。未匹配公共曲库的文件按上传记录播放。点「上传音乐」可选一个本地 MP3、FLAC 或 M4A（本客户端每个文件上限 1 GiB）；上传过程中可取消。歌曲右侧「⋯ → 从网易云盘删除」须再次确认，会同步删除网易云上的文件。

**混合歌单保存在这台电脑，不会改动两边的线上歌单。**

1. 在「偏好设置」分别登录网易云音乐和 QQ 音乐。
2. 在左侧「混合歌单」点「新建歌单」，取一个名字。
3. 在一个平台搜索或打开歌单，点歌曲右侧「⋯」，选择刚才的歌单。切到另一个平台，按同样的方法加歌。也可直接从「⋯ → 新建歌单并加入」开始。
4. 回到「混合歌单」点「播放全部」。歌曲下方标有来源；播放器按每首歌所属的平台和账号权益取播放地址，不需要边听边切平台。云盘歌曲要使用原上传账号。

「切换歌单」可打开其他本地歌单，「管理歌单」可改名或删除；从混合歌单移除歌曲不等于从云盘删除文件。歌单数据位于 `%APPDATA%\CloudLitePlayer\mixed-playlists.json`，不包含账号凭证或音频文件。

界面预览（离线测试数据）：[混合歌单 · 雅致红白](docs/screenshots/mixed-library.png) ｜ [音乐云盘 · 石墨深灰](docs/screenshots/cloud-drive.png)。

开发与验收：[方案复核、实测性能和代码量变化](docs/engineering-review.md)。

## 快捷键

| 快捷键 | 功能 |
| :--- | :--- |
| `Space` | 播放 / 暂停 |
| `←` / `→` | 上一首 / 下一首 |
| `↑` / `↓` | 调节音量 |
| `Esc` | 收起歌词页 / 关闭设置弹窗 |
| `Ctrl + 滚轮` | 调节桌面悬浮歌词字号 |

---

## 从源码构建

### 环境要求
- Windows 10 / Windows 11 (x64)
- [.NET 10 SDK](https://dotnet.microsoft.com/)

### 编译与运行
从下面的仓库克隆即可获得包含云盘和混合歌单的源码。如果已经从发布页下载了源码压缩包，解压后进入含 `CloudLitePlayer` 的目录，从 `dotnet build` 这一步开始。

```powershell
git clone https://github.com/suma-bot/PureTune.git
cd PureTune
dotnet build CloudLitePlayer/CloudLitePlayer.csproj -c Release
dotnet run --project CloudLitePlayer/CloudLitePlayer.csproj -c Release
```

### 发布单文件可执行程序
```powershell
# 依赖本机 .NET 10 运行时（约 1.2 MB）
dotnet publish CloudLitePlayer/CloudLitePlayer.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o dist

# 独立自包含单文件版（无需目标机器安装 .NET）
dotnet publish CloudLitePlayer/CloudLitePlayer.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o release
```

---

## 免责声明、版权与合规说明（请务必阅读）

在下载、编译、分发或使用本项目前，请仔细阅读并确认遵守以下全部条款：

1. **项目性质与非商业用途**
   - PureTune 原版由个人开发者 **i-han9** 出于技术学习与开源交流目的独立编写，聚焦 Windows 原生 WPF 渲染优化、内存管理与音频播放管线技术研究。
   - 本项目为完全免费的开源软件，**不用于任何商业盈利目的**，不提供任何付费功能、广告或赞助解锁服务。

2. **不托管、不存储、不分发任何版权内容**
   - 本项目不附带、托管或分发音乐。音乐云盘使用用户本人的网易云空间；上传只发送用户明确选择的本地文件。正常播放直接串流，在设备不能打开网络流时可能使用临时文件作同源兼容播放。
   - 软件运行期间展示的所有曲目信息、封面、歌词及音频流均由用户本地客户端直接访问第三方平台原有网络接口获取，不经过任何作者自建或第三方中转服务器。

3. **严禁破解与绕过平台版权及会员权限**
   - 本项目**绝不提供**任何形式的 VIP 权限破解、无版权歌曲解锁、加密音频逆向解密、灰色曲目替换或第三方音源劫持功能。
   - 用户须使用本人合法注册并拥有相应会员或数字专辑权益的账号登录使用；对于账号无权播放的曲目或音质挡位，软件严格遵循原平台接口返回的权限结果进行提示或自动回退，不进行任何越权访问。

4. **第三方商标、图标与内容权利归属**
   - 软件中出现的第三方音乐平台名称及用于区分当前音源状态的平台标识（包括但不限于「网易云音乐 / NetEase Cloud Music」、「QQ 音乐 / QQ Music」及相关文字与图形标识），其商标权、著作权及全部相关知识产权均归各自权利人（网易公司、腾讯音乐娱乐集团等）所有。
   - 本项目与上述任何音乐平台、唱片公司或版权机构均**无任何官方合作、隶属、授权或背书关系**。
   - 音频作品、歌词文本、专辑封面、艺人资料及用户歌单数据的知识产权均归原版权方及对应平台所有。
   - **侵权通知与快速处理通道**：如任何版权方、平台方或权利人认为本项目中的任何代码、标识、文字或功能存在不当之处或侵犯了您的合法权益，请通过 GitHub Issue 联系作者 **i-han9**，作者在核实后将第一时间配合修改、移除相关内容或下架仓库。

5. **第三方开源组件与原生音频库许可说明**
   - 本项目自身源代码采用 [MIT License](LICENSE) 开源（`Copyright (c) 2026 i-han9`）。
   - 本项目使用并依赖以下第三方组件，其各自遵循对应的独立许可协议：
     - **BASS / BASSmix / BASSFLAC**（© Un4seen Developments Ltd.）：原生音频解码与混音动态库，遵循 [Un4seen BASS 许可条款](https://www.un4seen.com/bass.html)，**仅限免费、非商业用途使用**。MIT 协议仅覆盖本项目自研代码，不包含 BASS 原生库的商业授权；任何商业用途均须另行向 Un4seen Developments 购买正式许可。
     - **ManagedBass / ManagedBass.Mix**：MIT License
     - **QRCoder**：MIT License
     - **.NET 10 / WPF**（Microsoft）：MIT License

6. **隐私与用户责任**
   - 本项目**不含任何数据采集、行为遥测或第三方统计上报**；用户登录凭证（Session / Cookie）、本地设置与封面缩略图缓存仅保存在用户本机 `%AppData%\CloudLitePlayer\` 目录中，作者无法也不会获取您的任何账号信息。
   - 用户在使用本项目时，应自觉遵守所在国家或地区的法律法规及所接入音乐平台的用户服务协议。下载、编译或使用本项目即视为您已充分理解并同意上述全部声明，因违反相关法律法规或平台协议所产生的一切后果由使用者本人承担。

---

## 作者与贡献者

- 原作者：[i-han9](https://github.com/i-han9) · [PureTune 原项目](https://github.com/i-han9/PureTune)
- 贡献者：**huaibot（[@huai-bot](https://github.com/huai-bot)）** · 音乐云盘与混合歌单
