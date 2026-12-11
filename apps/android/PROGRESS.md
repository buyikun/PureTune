
## 本轮功能补齐（2026-12-11）

- [x] 歌单导入支持网易云与 QQ 音乐分享链接：调用平台详情接口取得元数据和曲目，提供预览，并将曲目快照写入本地偏好存储；不支持的平台明确报错。
- [x] 下载入口使用已配置的 LX 脚本解析播放地址，将文件写入应用专属音乐目录并呈现成功/失败状态；在线解析不可用时不会伪标完成。
- [x] 私人曲库连接支持 HTTPS WebDAV PROPFIND；URL、用户名和令牌以 AES-GCM 加密，密钥保存在 Android Keystore。
- [x] 播放服务将 Android `Equalizer` 绑定播放器 audio session；提供启停、设备预设和频段滑杆（具体频段由设备决定）。
- [x] 两轮自查修复 Compose 页面分支/状态接线，增加平台识别错误测试并验证本地下载和歌单预览路径。
- [ ] 仍需 MuMu 运行时逐页截图验收。网易云/QQ 外部歌单接口、用户配置的 LX 音源、WebDAV 服务以及设备 DSP 实现属于运行时外部条件；当前单测不能覆盖在线服务可用性或设备均衡器效果。
- [x] `ANDROID_HOME=/data/android-sdk ./gradlew testDebugUnitTest assembleDebug` 通过；APK：`apps/android/app/build/outputs/apk/debug/app-debug.apk`。
- [x] `git diff --check` 通过。
