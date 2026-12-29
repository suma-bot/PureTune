# PureTune (suma-bot 分支) 开发约束

## 刻意移除的上游功能（请勿加回）
- **每日推荐（Daily Recommend）** 与 **歌曲漫游（Song Roaming / Personal FM / QQ Radar Roam）** 已在本仓库中**刻意彻底移除**（含侧边栏 `daily` / `roam` 入口、首页每日推荐与私人漫游卡片、`PureTuneBridge` 中的 `daily.load` / `roam.start` RPC，以及 `NeteaseApiClient.GetDailyRecommendSongsAsync` / `GetPersonalFmAsync` 与 `QQMusicApiClient.GetDailyRecommendAsync`）。
- 尽管上游仓库 `i-han9/PureTune` 仍包含上述两项功能，**后续开发、重构或合并上游改动时，禁止重新加回「每日推荐」或「歌曲漫游」**，除非用户明确提出恢复需求。
- 注意：`QQMusicApiClient.GetRadarSongsAsync` 仅保留用于「我喜欢的音乐」中的 **QQ 心动模式**，不得作为独立「歌曲漫游」入口暴露。

## 必须长期保留的分支特性
- **网易云音乐云盘完整功能**（`NeteaseCloudDrive.cs` + `NeteaseCloudUpload.cs`）：浏览分页、原始上传文件播放、分块上传（可取消，上限 1 GiB，允许 `nosup-hz1.127.net` 与 `nosup-jd1.127.net`）及二次确认删除。
- **本机跨平台混合歌单**（`MixedPlaylistStore.cs` + `TrackKey.cs`）：数据保存在 `%APPDATA%\CloudLitePlayer\mixed-playlists.json`（支持 `PURETUNE_DATA_DIR` 覆盖），必须保持 v1 JSON 格式向后兼容。
- **关闭窗口最小化到系统托盘偏好**（`AppSettings.CloseToTray`，默认开启，可在设置中关闭）。
- **歌曲右键菜单、批量选择、批量下一首播放、平台歌单右键/多选导入混合歌单**。
- **更新源**：`AppUpdateService.RepoOwner` 必须指向 `suma-bot`。
