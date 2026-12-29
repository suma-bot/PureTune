# PureTune

> 当前版本：**v1.7.0** · Windows 桌面音乐播放器 · **WebView2 GPU 渲染前端** + **.NET 10 原生 BASS 0ms 无缝连播引擎**<br>
> 原作者：[i-han9](https://github.com/i-han9) · 分支维护：[@suma-bot](https://github.com/suma-bot) / [@huai-bot](https://github.com/huai-bot)

**[下载 Windows 64 位便携版](https://github.com/suma-bot/PureTune/releases/latest/download/PureTune-Windows-x64.zip)** · [查看发布说明](https://github.com/suma-bot/PureTune/releases/latest)

适用于 Windows 10 / 11 (x64)。完整解压后双击 `PureTune.exe` 即可运行，已自包含 .NET 10 运行时（依赖系统自带 Microsoft Edge WebView2 Runtime）。

PureTune 是一款专为追求**精致桌面质感、丝滑高帧率动效、发烧级音质与极低后台占用**的 Windows 用户打造的第三方桌面音乐播放器，支持 **网易云音乐**、**QQ 音乐** 双平台自有账号接入与 **本地开放格式音乐** 播放。v1.7.0 同步上游 `v1.4.0–v1.4.1` 架构升级为 **WebView2（Chromium Skia / DirectComposition GPU 合成）+ 原生 C# BASS/WASAPI 音频内核**，同时完整保留本分支的 **网易云音乐云盘上传/删除、本机跨平台混合歌单、批量选择、歌单导入、关闭到托盘偏好**，并继续移除每日推荐与歌曲漫游。

---

## 界面预览

| 纯质极简主页 | 沉浸式逐词歌词页 |
| :---: | :---: |
| ![PureTune 主页](docs/screenshots/home.jpg) | ![沉浸式逐词歌词页](docs/screenshots/lyrics.jpg) |

---

## 更新日志

### v1.7.0（2026-12-29 · 同步上游 v1.4.0–v1.4.1）

- **全新 WebView2 GPU 渲染前端与视觉体系**：
  - 界面升级为 **WebView2 + React + DirectComposition 独立 GPU 合成**，高 DPI 字体与封面全程锐利；优先适配 `SF Pro` / `PingFang SC` / `HarmonyOS Sans SC` 并内置 `Inter Variable`；
  - 侧边栏支持点击左上角图标展开/收起、极简窄栏模式，以及可选「**鼠标悬停自动展开侧边栏**」；全局滚动条升级为 macOS 风格自动渐隐胶囊；
  - 歌手页升级居中舞台与自动分页拉取（上限 500 张专辑）+ 独立全部歌曲/全部专辑二级页；搜索页重构为最佳结果 / 艺人 / 专辑 / 歌曲 / 歌单五大模块；
  - 沉浸歌词页恢复双层频谱海浪与纯黑封面防偏蓝保护；桌面歌词页模式新增上下渐隐开关与 60fps 纯白逐词扫色；
  - 待播队列支持拖拽排序、单曲移除、清空二次确认与重启顺序持久化。
- **QQ 歌单、本地音乐、一键更新与底层修复**：
  - 修复 QQ 音乐自建歌单写入与大歌单分页；
  - 扩展本地音频封面与内嵌歌词原生解析至 MP3 / FLAC / M4A / AAC / OGG / Opus / WAV / WMA，外挂 `.lrc` 支持 UTF-8 / UTF-16 / GB18030 自动编码探测；
  - 接通软件内「**一键覆盖更新**」（指向 `suma-bot/PureTune` 最新 Release `.zip` 便携包，自动保留账号、设置与混合歌单）；
  - 临时音频缓冲隔离至平台专属子目录、修复切歌秒拖进度条竞态、细分音源报错、修复网易云逐字歌词署名与 QQ 换号隔离。
- **完整保留的分支特性**：
  - **网易云音乐云盘**：浏览分页、原始上传文件播放、分块上传（支持取消，单文件上限 1 GiB）及二次确认永久删除；
  - **本机跨平台混合歌单**：跨平台自由混排网易云、云盘、QQ 音乐与本地曲目，支持右键/多选整张平台歌单导入、按曲目来源自动路由播放，完整兼容既有 `%APPDATA%\CloudLitePlayer\mixed-playlists.json`；
  - **右键菜单、批量选择、批量下一首播放与关闭到托盘偏好**（默认开启，可在「设置 → 系统与存储」中开关）；
  - 继续彻底移除「每日推荐」与「歌曲漫游」。

### v1.6.0（2026-12-27 · 同步上游 v1.3.0）
- 新增默认无玻璃模式、10 段双精度均衡器、3D 丽音、智能响度平衡、睡眠定时器与桌面歌词罗马音/柔焦描边。

### v1.1.0 – v1.5.0
- 新增默认开启的关闭到托盘偏好、网易云音乐云盘及上传/删除、本机跨平台混合歌单、右键菜单、批量选择、下一首播放与歌单导入，并持续同步上游 `v1.1.0–v1.2.4` 更新。

---

## 与上游仓库的功能差异说明（重要）

- **本仓库已刻意移除「每日推荐」与「歌曲漫游」功能**（包括侧边栏入口、首页卡片及相关接口调用）。上游仓库（`i-han9/PureTune`）保留了这两项功能，但本分支不提供、也不应重新加回。
- **本仓库长期保留并维护**：网易云音乐云盘完整上传/删除、本机跨平台混合歌单、批量选择与多选导入、关闭窗口最小化到托盘开关，以及指向 `suma-bot/PureTune` 的应用内更新源。

---

## 音乐云盘和混合歌单

**音乐云盘是本人网易云音乐账号的云盘。** 点左侧「音乐云盘」，登录上传这些歌曲的网易云账号，即可浏览、播放、刷新和加载更多。未匹配公共曲库的文件按原始上传记录播放。点「上传音乐」可选一个本地 MP3、FLAC 或 M4A（本客户端单文件上限 1 GiB）；上传过程中可随时取消。歌曲菜单中的「从网易云盘删除」须二次确认，会同步删除网易云上的文件。

**混合歌单保存在这台电脑，不会改动两边的线上歌单。**

1. 在「偏好设置 → 账号管理」分别登录网易云音乐和 QQ 音乐。
2. 在左侧「混合歌单」点「新建歌单」，取一个名字。
3. 在任一平台搜索或打开歌单，右键歌曲或点右侧「⋯」（或开启「批量选择」），即可加入目标混合歌单；也可在侧边栏右键或多选平台歌单整批导入。
4. 回到「混合歌单」点「播放全部」。每首歌曲带有来源标识；播放器按歌曲所属平台和账号权益自动获取播放地址，不需要边听边切平台。云盘歌曲需使用原上传账号。

歌单数据位于 `%APPDATA%\CloudLitePlayer\mixed-playlists.json`，不包含账号凭证或音频文件。从混合歌单移除歌曲或删除混合歌单不会影响线上平台或云盘文件。

---

## 快捷键

| 快捷键 | 功能 |
| :--- | :--- |
| `Space` | 播放 / 暂停 |
| `Ctrl + F` | 展开侧边栏并聚焦搜索框 |
| `Alt + ←` / `鼠标侧键` | 返回上一页 / 关闭顶层浮层 |
| `Esc` | 收起歌词页 / 关闭弹窗 / 退出全屏 |
| `Ctrl + 滚轮` | 调节桌面悬浮歌词字号 |

---

## 从源码构建

### 环境要求
- Windows 10 / Windows 11 (x64)
- [.NET 10 SDK](https://dotnet.microsoft.com/)（或兼容 SDK）
- [Node.js 20+](https://nodejs.org/)

### 编译与运行
```powershell
git clone https://github.com/suma-bot/PureTune.git
cd PureTune

# 1. 构建前端资源到 PureTune/wwwroot
cd web
npm ci
npm run build
cd ..

# 2. 编译并运行桌面宿主
dotnet build PureTune/PureTune.csproj -c Release
dotnet run --project PureTune/PureTune.csproj -c Release
```

### 发布自包含便携版
```powershell
dotnet publish PureTune/PureTune.csproj -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=false -p:PublishReadyToRun=false -p:DebugType=none -p:DebugSymbols=false -o release
```

---

## 免责声明、版权与合规说明（请务必阅读）

1. **项目性质与非商业用途**：PureTune 原版由个人开发者 **i-han9** 编写，为免费开源软件，不用于任何商业盈利目的。
2. **不托管、不存储、不分发任何版权内容**：软件仅由用户本地客户端直接访问第三方平台原有接口，不经过作者自建或第三方中转服务器。
3. **严禁破解与绕过平台版权及会员权限**：绝不提供 VIP 破解、无版权解锁、加密格式解密或音源劫持功能，用户须使用本人合法账号。
4. **第三方商标与开源许可**：
   - 本项目自身源代码采用 [MIT License](LICENSE) 开源（`Copyright (c) 2026 i-han9`）。
   - **BASS / BASSmix / BASSFLAC**（© Un4seen Developments Ltd.）：遵循 [Un4seen BASS 许可条款](https://www.un4seen.com/bass.html)，**仅限免费、非商业用途使用**。
   - **ManagedBass / ManagedBass.Mix / NAudio.Wasapi / QRCoder / Microsoft.Web.WebView2 / .NET 10**：各自遵循对应开源或运行时许可协议。
5. **隐私与用户责任**：不含任何遥测统计上报；账号凭证、设置与混合歌单仅保存在本机 `%AppData%\CloudLitePlayer\` 目录中。

---

## 作者与贡献者

- 原作者：[i-han9](https://github.com/i-han9) · [PureTune 原项目](https://github.com/i-han9/PureTune)
- 分支维护与贡献：**[@suma-bot](https://github.com/suma-bot)** / **huaibot（[@huai-bot](https://github.com/huai-bot)）** · 音乐云盘、混合歌单、批量选择与关闭到托盘
