# BingWallpaper

Sets the daily Bing wallpaper on macOS and Windows: automatic daily fetch, local archive, one-click set/refresh from the menu bar or system tray. Both editions update themselves from this repository's releases.

在 macOS 与 Windows 上设置每日 Bing 壁纸：自动抓取、本地归档，从菜单栏或系统托盘一键设置/刷新。两端都从本仓库的 Release 自行更新。

## Screenshots / 截图

![BingWallpaper on macOS](docs/images/bingwallpaper-macos.png)

![BingWallpaper on Windows](docs/images/bingwallpaper-windows.png)

The menu with the preview card on macOS and on Windows — flip through the archive and stick with a picture from either end.

macOS 与 Windows 两端的菜单预览卡——翻看归档、固定喜欢的那一张，两端一致。

## Editions / 版本

- `macOS/` — Swift menu-bar app (Xcode project, `build.sh` builds an ad-hoc signed Release app; releases ship a `.pkg` installer)
- `Windows/` — single-file C# tray app (`BingWallpaper.cs`, built by `build.cmd` with the in-box .NET Framework compiler; releases ship a `.zip` containing `BingWallpaper.exe` and its `.config`)

Both editions share one version number. Every release carries both platforms' assets; each app downloads only its own.

两端共用一个版本号。每个 Release 同时带两个平台的资产，各端只下载自己那份。

## File naming / 文件命名

A picture's file name is decided once, at the moment it is downloaded, and never changes afterwards: the name is the picture's identity in the archive, and Bing only serves recent days, so an old picture's name could not be recomputed later anyway. The file-name format setting therefore only affects pictures downloaded after the change — pictures already in the folder keep the names they arrived with.

One exception: if the market data needed to form a proper name cannot be fetched at download time, the picture is saved under a bare-date placeholder name (such as 20261130.jpg). A placeholder is not a name — a later update renames the file to its proper name as soon as the markets can be matched. Proper names are never changed.

图片的文件名在下载那一刻定死、之后永不改名：名字是图片在档案里的身份，而且必应只提供最近几天的图片，旧图的名字事后也无从重算。因此「文件名格式」设置只影响更改之后新下载的图片；文件夹里已有的图片，保持它们下载时的名字。

唯一的例外：若下载那一刻取不到拼正式名所需的市场数据，图片会先以裸日期占位名保存（如 20261130.jpg）。占位名不算定名——日后某次更新市场配得上，就会把文件改成正式名。正式名永不更改。

## History / 沿革

Versions before 2.0.0 were published from the per-platform repositories `BingWallpaper-for-Mac` and `BingWallpaper-for-Windows` (now archived). The two editions were merged into this single repository at v2.0.0.

2.0.0 之前的版本发布在按平台分开的仓库 `BingWallpaper-for-Mac` 与 `BingWallpaper-for-Windows`（已归档）。自 v2.0.0 起两端合并到本仓库。

Idea: Otakun · Coding: Dash
