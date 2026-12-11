# PureTune 回归检查

环境要求：Windows、.NET 10 SDK。应用及 `UiChecks` 使用 `net10.0-windows10.0.19041.0`，还原时需要对应的 Windows SDK 引用包。以下命令在仓库根目录执行。

```powershell
dotnet build CloudLitePlayer/CloudLitePlayer.csproj -c Release
dotnet run --project tests/ProtocolChecks/ProtocolChecks.csproj -c Release
dotnet run --project tests/PlaybackChecks/PlaybackChecks.csproj -c Release
dotnet run --project tests/UiChecks/UiChecks.csproj -c Release
dotnet run --project tests/TaskbarChecks/TaskbarChecks.csproj -c Release
```

`ProtocolChecks` 使用内存 HTTP 处理器及注入的 DNS、连接工厂，覆盖七档网易云音质、EAPI 加密载荷和 PC 身份、经典接口实际发送的码率顺序、服务端降档、试听与限流、5xx 有限回退、超时与主动取消、二维码候选会话隔离及登录票据、资料刷新与会话轮换，以及音频域名、地址、连接与逐跳重定向校验。重连检查确认强制取链只失效目标曲目的全部档位，刷新前的在途响应不会回填缓存，QQ 直链每次重新申请 vkey。二维码检查还覆盖后台票据轮换与建码、轮询、资料提交交错，并确认退出登录或新建二维码仍使旧候选失效。检查不访问真实音乐服务或账号。

`PlaybackChecks` 复用生产代码中的播放准备流程、缓存键、播放器服务和 BASS 引擎，仅替换 BASS 原生边界，并以屏障控制并发与 Dispatcher 事件。覆盖首播下载或原生开流期间的音质/会话变化及重新取链、按来源隔离同编号歌曲、缓存失效、等待引擎锁时取消或释放、过期 EOF 事件、模式/队列变化期间的在途预加载，以及换音质开流时最新暂停/恢复意图。上游合并检查另覆盖跨源下一首插入、心动模式、恢复进度、频谱、弱网提前 EOF 重连、过期重连与正常曲尾晋升。恢复交错检查覆盖断流后的退避期暂停/恢复、默认暂停淡出期再次播放、开流/定位期间切换音质对播放意图与断点的接管、用户定位替换旧重连、失败/取消保留最新断点，以及换曲、停止和无缝晋升时清除断点。这类检查验证状态和并发契约，真实设备的解码与声音表现仍需实机试听。

`UiChecks` 加载生产 WPF 资源、XAML 控件和真实窗口方法，通过受控窗口夹具检查跨来源同编号歌曲的主标题、迷你标题和播放行高亮，以及同一身份的重复通知，并执行真实重连方法验证待开流意图、退避期暂停退出和拖动定位取消旧重连、使用新断点。它跳过应用启动、主窗口业务构造、Loaded 和 Closing，不创建 API、图片缓存或访问用户状态文件。

`TaskbarChecks` 会打开并关闭临时 WPF 窗口，需要已解锁的 Windows 桌面及 DWM。它读取应用真实的播放/暂停图标资源并比较渲染像素，通过真实 HWND 消息观察原生 DWM 调用结果，覆盖封面切换、旧封面回调、三个按钮的回调、可见与最小化状态的缩略图和实时预览、100 次消息提交后的 GDI 句柄释放、重复释放和销毁后消息。缩略图尺寸按当前机器的 DWM 限制动态探测；实时预览窗口为 600px，以容纳生产服务提交的 400px 位图。统计 GDI 前会等待 WPF 延迟绘图资源完成释放。

这些检查尚未验证真实账号登录、账号对应的音质权益或 Explorer 悬停预览的视觉效果。视觉验收时，播放歌曲并悬停 PureTune 的任务栏图标，确认封面下方显示上一首、播放/暂停、下一首；再最小化主窗口，重复切歌和暂停，确认封面、图标与播放状态同步。

网易云下载传输会固定连接到已验证的公网 DNS 地址，并逐跳检查重定向；原生 BASS 网络流使用自己的网络栈，当前只在交付播放地址时验证域名与 DNS，不等同于下载传输的连接固定能力。
