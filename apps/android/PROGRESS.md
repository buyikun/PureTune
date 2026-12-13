
## 本轮功能补齐（2026-12-11）

- [x] 歌单导入支持网易云与 QQ 音乐分享链接：调用平台详情接口取得元数据和曲目，提供预览，并将曲目快照写入本地偏好存储；不支持的平台明确报错。
- [x] 下载入口使用已配置的 LX 脚本解析播放地址，将文件写入应用专属音乐目录并呈现成功/失败状态；在线解析不可用时不会伪标完成。
- [x] 私人曲库连接支持 HTTPS WebDAV PROPFIND；URL、用户名和令牌以 AES-GCM 加密，密钥保存在 Android Keystore。
- [x] 播放服务将 Android `Equalizer` 绑定播放器 audio session；提供启停、设备预设和频段滑杆（具体频段由设备决定）。
- [x] 两轮自查修复 Compose 页面分支/状态接线，增加平台识别错误测试并验证本地下载和歌单预览路径。
- [ ] 仍需 MuMu 运行时逐页截图验收。网易云/QQ 外部歌单接口、用户配置的 LX 音源、WebDAV 服务以及设备 DSP 实现属于运行时外部条件；当前单测不能覆盖在线服务可用性或设备均衡器效果。
- [x] `ANDROID_HOME=/data/android-sdk ./gradlew testDebugUnitTest assembleDebug` 通过；APK：`apps/android/app/build/outputs/apk/debug/app-debug.apk`。
- [x] `git diff --check` 通过。

## 安卓验收清单续跑（2026-12-13）

- [x] QQ 匿名搜索改为 Windows 版同路径 `smartbox_new.fcg`，解析歌曲 mid/name/singer；修正了酷狗 mobilecdn 搜索字段与结构，并保留旧 Kugou 响应的映射兼容。
- [x] LX 音源管理支持粘贴脚本全文导入；已有链接导入继续解析 metadata 并加密存储，列表增加按来源 URL 更新和删除操作。
- [x] LX 播放直链使用 Range 探活，HTTP 错误或非音频响应会进入已有多音源与音质降级流程；质量顺序仍为 flac → 320k → 128k。
- [x] 默认外观改为设计原则指定的雅致红白（#FA2D48 主色），保留六个既有主题选项。
- [x] 真实接口自查（curl/urllib，关键词《晴天》）：网易云、QQ smartbox、酷我、酷狗 mobilecdn、咪咕均返回歌曲列表；QQ 结果含 mid `0039MnYb0qxYhV`，酷狗含 hash 与歌名/歌手字段。服务端响应可能随地区、限流与版权状态变化。
- [x] 逻辑自查：稳定曲库键维持 `lx:{source}:{id}`；脚本和来源 URL 仍通过 SourceVault AES-GCM/Android Keystore 加密；更新失败保留旧记录并显示原因。
- [x] `ANDROID_HOME=/data/android-sdk ./gradlew testDebugUnitTest assembleDebug` 通过；APK：`apps/android/app/build/outputs/apk/debug/app-debug.apk`。
- [x] `git -c core.whitespace=cr-at-eol diff --check` 通过。
- [ ] MuMu 实机播放、通知栏/锁屏控制及视觉截图尚未在本环境验证；这是本轮无法替代的设备验收项。

## 续跑复核（2026-12-13）

- [x] 对照 BRIEF-ANDROID.md、此前进度和 `git log -- apps/android` 复核；截至 `e72c2e9`，代码侧清单条目均已有对应提交，未发现应重做的已完成项。
- [x] 复跑 `ANDROID_HOME=/data/android-sdk ./gradlew testDebugUnitTest assembleDebug`：BUILD SUCCESSFUL（41 actionable tasks，均为 up-to-date）。
- [x] APK 产物：`apps/android/app/build/outputs/apk/debug/app-debug.apk`。
- [ ] MuMu 实机播放、通知栏/锁屏控制和设计原则要求的截图对照仍未执行；当前环境未连接 Android 设备或模拟器，须由 MuMu 验收后才能写 DONE。

## 续跑修整（2026-12-13）

- [x] 对首页横幅、歌单卡片、迷你播放器与播放页残留深色/低对比颜色做雅致红白令牌收敛，搜索与音源错误文字改为浅底可读的错误色。
- [x] `ANDROID_HOME=/data/android-sdk ./gradlew :app:testDebugUnitTest :app:assembleDebug` 通过；APK：`apps/android/app/build/outputs/apk/debug/app-debug.apk`。
- [x] `git diff --check` 通过。
- [ ] MuMu 实机播放、通知栏/锁屏控制及设计原则截图验收仍未完成；`/data/android-sdk/platform-tools/adb devices -l` 显示无已连接设备，不能据此写 DONE。

## 续跑复核（2026-12-13）

- [x] 按 `BRIEF-ANDROID.md` 与 `git log -- apps/android` 续跑；代码侧验收项已有提交，本轮不重复实现。
- [x] 复跑 `ANDROID_HOME=/data/android-sdk ./gradlew :app:testDebugUnitTest :app:assembleDebug`：BUILD SUCCESSFUL（41 actionable tasks，均为 up-to-date）。
- [x] APK：`apps/android/app/build/outputs/apk/debug/app-debug.apk`（约 17.2 MB）。
- [x] 设备探测：`/data/android-sdk/platform-tools/adb devices -l` 当前无已连接设备。
- [ ] MuMu 实机播放、通知栏/锁屏控制与设计原则截图对照仍未完成；需要连接 MuMu 后验收，故本文件暂不写 DONE。

## 续跑设备检查（2026-12-13）

- [x] 检查 `/data/android-sdk/platform-tools/adb devices -l`：当前没有连接设备。
- [x] 尝试启动本地 `PureTuneHeadless` Android 35 AVD：模拟器因数据分区需要约 7.3 GB、当前磁盘仅余约 2.9 GB 而无法创建 userdata；未能进入应用进行设备侧验收。
- [x] `ANDROID_HOME=/data/android-sdk ./gradlew :app:testDebugUnitTest :app:assembleDebug`：BUILD SUCCESSFUL（41 actionable tasks，均为 up-to-date）。APK：`apps/android/app/build/outputs/apk/debug/app-debug.apk`。
- [x] 代码与提交复核：此前的五平台搜索、LX 导入/解析、播放控制和红白界面均已有对应实现与提交，本次未重复修改。
- [ ] MuMu 实机播放、通知栏/锁屏控制及设计原则截图对照仍待执行；需连接 MuMu（或提供足够磁盘空间启动 AVD）后完成，当前不写 DONE。

## 续跑复核（2026-12-13）

- [x] 对照本文件、`BRIEF-ANDROID.md` 与近期 `git log`：代码侧验收项已有对应实现和提交，不重复开发。
- [x] `ANDROID_HOME=/data/android-sdk ./gradlew :app:testDebugUnitTest :app:assembleDebug`：BUILD SUCCESSFUL（41 actionable tasks，均为 up-to-date）。
- [x] APK：`apps/android/app/build/outputs/apk/debug/app-debug.apk`。
- [x] `/data/android-sdk/platform-tools/adb devices -l` 无已连接设备；本机 `/data` 可用空间约 2.9 GB，低于此前 AVD 创建 userdata 所需约 7.3 GB。
- [ ] MuMu/模拟器上的实际播放、通知栏/锁屏控制及设计原则截图对照仍未验收。该设备验收是 BRIEF-ANDROID 的必要项，完成前不写 DONE。

## 续跑复核（2026-12-13，当前会话）

- [x] 阅读 `BRIEF-ANDROID.md`、`PROGRESS.md` 和近期 `git log`；已有实现和真实接口自查均有提交记录，本轮没有重做代码侧条目。
- [x] 复核设计令牌 `docs/design-principles.md`、关键实现（五平台搜索、LX `musicUrl`、Media3 `MediaSession`）及稳定键相关代码。
- [x] `ANDROID_HOME=/data/android-sdk ./gradlew :app:testDebugUnitTest :app:assembleDebug`：BUILD SUCCESSFUL（41 actionable tasks，均为 up-to-date）。
- [x] `git -c core.whitespace=cr-at-eol diff --check` 通过；APK：`apps/android/app/build/outputs/apk/debug/app-debug.apk`（18 MB）。
- [x] `/data/android-sdk/platform-tools/adb devices -l` 无已连接设备；`/data` 可用空间 2.9 GB，低于 Android 35 AVD userdata 所需约 7.3 GB。
- [ ] MuMu/模拟器实际播放、后台与通知栏/锁屏控制、设计原则截图验收仍未完成。设备验收是 BRIEF-ANDROID 的必要项，故不写 DONE；接入 MuMu 或提供足够空间后继续。
