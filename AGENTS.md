# PureTune Agent Guide

## Product boundaries

- Keep the existing native WPF visual system and layout; implement catalog and source changes within its styles.
- The built-in anonymous search catalogs are wy (NetEase), tx (QQ), kw (Kuwo), kg (Kugou), and mg (Migu). The search selector chooses one catalog or all five; account selection never changes search or playback routing.
- Preserve `TrackItem.LXSourceId`, `LXTrackId`, and `CatalogTrackKey` through search results, queues, recent-play data, and favorite matching. Use the stable key format `lx:{source}:{id}`.
- Playback URLs for kw/kg/mg and the default wy/tx modes come from user-added LX scripts. Keep each script and its source URL encrypted with `LocalSecretProtector`/Windows DPAPI in the local user profile. Never put script contents, source URLs, or credentials in logs or the repository.
- NetEase and QQ login is only for favorite synchronization, daily recommendations, optional official playback, and playback reporting. Preserve favorite matching by title, artist, and duration; remove favorites only when the match map records that PureTune added them.
- Catalog endpoints and user scripts are external dependencies: report source failures clearly, do not silently change the selected catalog, and never substitute an unrelated aggregation API.
- This repository runs in an instabox Linux VM. Browsers launched from a shell are headed on `DISPLAY=:1`; use `INSTABOX_HEADLESS=1` for headless runs. See `~/MACHINE.md` only when machine-specific details are needed.

## Build and verification

- The app targets Windows x64 and .NET 10 WPF. Build with `dotnet build CloudLitePlayer/CloudLitePlayer.csproj -c Release` from the repository root.
- On Linux, install .NET 10 under `/data/home/.dotnet` and use `-p:EnableWindowsTargeting=true`; WPF runtime verification still requires Windows.
- For publish verification, use `dotnet publish CloudLitePlayer/CloudLitePlayer.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true`.
- Verify source diffs with `git diff --check`; for Windows CRLF files, use `git -c core.whitespace=cr-at-eol diff --check`.

## 设计原则
界面遵循 docs/design-principles.md（雅致红白基准），不得跑偏；新功能在此设计上推进。
