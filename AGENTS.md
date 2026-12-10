# PureTune (suma-bot 分支) 开发约束

## 刻意移除的上游功能（请勿加回）
- **每日推荐（Daily Recommend）** 与 **歌曲漫游（Song Roaming / Personal FM / QQ Radar Roam）** 已在本仓库中**刻意彻底移除**（含侧边栏 `NavDailyBtn` / `NavRoamBtn`、首页 `DailyBannerCard` 横幅及对应 API 方法）。
- 尽管上游仓库 `i-han9/PureTune` 仍包含上述两项功能，**后续开发、重构或合并上游改动时，禁止重新加回「每日推荐」或「歌曲漫游」**，除非用户明确提出恢复需求。
