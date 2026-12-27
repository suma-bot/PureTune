# 网易云本人云盘服务检查

源码直接链接到独立检查项目，不引用主应用项目；编译产物全部写在本目录的 `bin` / `obj`。所有 HTTP 请求由内存中的替代处理器接管，仍走实际生产代码和 WEAPI / EAPI 加密入口；不访问网易云，不读取真实账号文件。测试会话目录位于本目录的 `artifacts/sessions`。

从仓库根目录运行：

```powershell
dotnet build tests/CloudChecks/CloudChecks.csproj -c Release
dotnet --roll-forward Major tests/CloudChecks/bin/Release/net10.0-windows/CloudChecks.dll
```

当前检查机装有 .NET 11，第二条命令明确允许测试使用该运行时。主应用的目标仍是 .NET 10。若已安装 .NET 10 Desktop Runtime，也可直接 `dotnet run --project tests/CloudChecks/CloudChecks.csproj -c Release`。

可对接 API（命名空间 `CloudLitePlayer.Services`）：

```csharp
Task<CloudDrivePage> GetCloudDrivePageAsync(
    int offset = 0, int limit = 100, CancellationToken ct = default);
Task<(string? Url, string? Level, long Size)> GetCloudSongUrlAsync(
    TrackItem track, CancellationToken ct = default);
Task DeleteCloudTrackAsync(TrackItem track, CancellationToken ct = default);
void ClearPlaybackUrlCache();

public sealed record CloudDrivePage(
    IReadOnlyList<TrackItem> Tracks, int? NextOffset, int? Total,
    long? UsedBytes = null, long? CapacityBytes = null);
```

- `Tracks` 可以直接进入现有歌曲列表和播放队列。`Id` 只取上传记录 `songId`，`CloudOwnerId` 是加载该页时的网易云账号；`0` 表示普通曲目。未匹配曲库的记录仍有文件名、歌手和专辑等原始信息。
- 缺失、非正数或超出 `long` 范围的 `songId` 被跳过，公共 `simpleSong.id` 不会被当作可播放或可删除的上传记录。分页仍按上游原始数组长度推进，允许整页无有效记录但有 `NextOffset`。
- `NextOffset == null` 表示末页。分页以明确的 `hasMore` 优先，其次总数；两者都缺失时以完整页长做保守探测。空原始页总会停止。`limit` 范围是 1–1000。
- 原始文件播放必须调用 `GetCloudSongUrlAsync`，请求路径为 `/weapi/cloud/dowonload`（上游拼写）。上游通过当前 Cookie 判定所属账号，客户端还核对 `CloudOwnerId`；不需要向上游传 owner。返回 `Level = null` 表示用户原文件，未声称进行了音质转换。
- 删除只使用当前登录 Cookie 调 `/weapi/cloud/del`，载荷是单条 `songIds`；同样先核对平台、所有者及有效上传 ID。UI 在调用前确认，成功后重取当前页；上游 `failIds` 或与请求不符的 `succIds` 作为失败处理。
- `NeteaseCloudException` 提供 `Code`（可空）和 `RequiresLogin`。登录、上游业务失败和无法识别的响应均显式报错。网络故障保持 `HttpRequestException`；取消或请求期间切换账号保持 `OperationCanceledException`。空云盘是成功的空页。
- 普通歌曲的地址缓存保留 ReplayGain 和峰值，按账号及会话代次隔离，退出、扫码成功、账号变化和显式清缓存都会失效。`GetSongUrlDetailedAsync` 通过 `FailureReason` 区分网络故障和歌曲不可用，调用方取消仍抛出 `OperationCanceledException`。返回编号不符、缺失编号、试听片段和非 HTTP(S) 地址被拒绝。

覆盖：分页边界与溢出、原始 ID 与匹配 ID 分离、整页失效记录、未匹配文件、原始文件路由、所有者保护、失败/登录状态、HTTP/JSON 错误、删除确认结果、取消、退出时的迟到响应、签名缓存和写入竞态、错曲与试听片段拒绝。

接口证据：

- 本地参考 `../reference-netease/index.js` 的 `cloudPage` 使用 `/api/v1/cloud/get`；`models.js` 的 `cloudTrack` 保留上传 `songId`，不以公共曲库下架判断私人文件可用性。
- [已锁定的成熟 Go 实现 v0.8.1](https://github.com/chaunsin/netease-cloud-music/blob/v0.8.1/api/weapi/cloud.go)：`CloudList`、`CloudDownload`（根 `url/name/size`）、`CloudDel`（`songIds` 及 `failIds/succIds`）。
- [已锁定的 Node 删除实现](https://github.com/yanranxiaoxi/NeteaseCloudMusicApi/blob/77a0dcda/module/user_cloud_del.js)：通过登录 Cookie 向 `/weapi/cloud/del` POST `songIds`。

这些离线检查证明客户端映射、请求选择及错误/会话处理。真实账号访问由主应用登录后使用当前 Cookie 完成；本检查没有发起账号实测。
