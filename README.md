# BingWallpaper

Sets the daily Bing wallpaper on macOS and Windows: automatic daily fetch, local archive, one-click set/refresh from the menu bar or system tray. Both editions update themselves from this repository's releases.

在 macOS 与 Windows 上设置每日 Bing 壁纸：自动抓取、本地归档，从菜单栏或系统托盘一键设置/刷新。两端都从本仓库的 Release 自行更新。

## Editions / 版本

- `macOS/` — Swift menu-bar app (Xcode project, `build.sh` builds an ad-hoc signed Release app; releases ship a `.pkg` installer)
- `Windows/` — single-file C# tray app (`BingWallpaper.cs`, built by `build.cmd` with the in-box .NET Framework compiler; releases ship a `.zip` containing `BingWallpaper.exe` and its `.config`)

Both editions share one version number. Every release carries both platforms' assets; each app downloads only its own.

两端共用一个版本号。每个 Release 同时带两个平台的资产，各端只下载自己那份。

## History / 沿革

Versions before 2.0.0 were published from the per-platform repositories `BingWallpaper-for-Mac` and `BingWallpaper-for-Windows` (now archived). The two editions were merged into this single repository at v2.0.0.

2.0.0 之前的版本发布在按平台分开的仓库 `BingWallpaper-for-Mac` 与 `BingWallpaper-for-Windows`（已归档）。自 v2.0.0 起两端合并到本仓库。

Idea: Otakun · Coding: Dash
