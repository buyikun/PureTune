# PureTune Agent Guide

## Product boundaries

- Keep the existing native WPF visual system; make catalog/source changes within the current layout and styles.
- Treat the GDStudio/LX-compatible catalog as the primary search and playback catalog. The search selector and `AppSettings.LxCatalogSource` choose catalog sources; NetEase and QQ account selection is an account/favorite context and does not select the catalog.
- Preserve the catalog identity fields `TrackItem.LXSourceId`, `LXTrackId`, and `GDSourceId` through search results, queues, recent-play data, and favorite matching. Use `CatalogTrackKey` when a catalog-scoped stable key is needed.
- Keep account favorite synchronization separate from playback routing. Match by title, artist, and duration; retain the match map and remove a favorite only when the map records that PureTune added it.
- Keep external resolver credentials out of source code and release packages. Store the user-provided key through `LocalSecretProtector` and avoid logging it.
- Treat catalog endpoints as external dependencies: exercise the per-source test before declaring a source available; surface service failures without silently switching the selected catalog.

## Build and verification

- The app targets Windows x64 and .NET 10 WPF. Build with `dotnet build CloudLitePlayer/CloudLitePlayer.csproj -c Release` from the repository root.
- For publish verification, use `dotnet publish CloudLitePlayer/CloudLitePlayer.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true`.
- Verify source diffs with `git diff --check`; on Windows CRLF files, use `git -c core.whitespace=cr-at-eol diff --check`.
