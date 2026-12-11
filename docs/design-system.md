# PureTune 双端设计令牌

按 `/data/home/puretune-win/UI-BRIEF.md` 与 `/data/home/pkq-apk/REPORT.md` 当前可核验内容整理；完整 APK 交互规格尚未由逆向报告提供，不能据此宣称逐页复刻已完成。

PureTune Android 与 Windows 共用这组语义令牌。平台只负责把令牌映射到原生控件，不改变层级、密度和状态语义。

## 色彩

| 令牌 | 深色 | 浅色 | 用途 |
|---|---|---|---|
| `color.background` | `#182216` | `#F8FAF2` | 页面底色 |
| `color.surface` | `#202923` | `#FFFEF9` | 卡片、弹层 |
| `color.surfaceElevated` | `#263629` | `#E6EDE0` | 悬停、选中 |
| `color.accent` | `#7ADFD2` | `#2F857B` | 主操作、播放态、收藏 |
| `color.text.primary` | `#F8FAF2` | `#182216` | 标题、主信息 |
| `color.text.secondary` | `#AAB6A3` | `#637257` | 歌手、辅助信息 |
| `color.text.muted` | `#7F8C78` | `#8D998A` | 占位、时间 |
| `color.border` | `#4B5B46` | `#CBD5C2` | 细边框 |
| `color.source.netease` | `#FA6B70` | `#A53535` | 网易云徽标 |
| `color.source.qq` | `#31C27C` | `#159A5A` | QQ 音乐徽标 |

## 尺寸与排版

- 圆角：`radius.sm = 8dp`，`radius.md = 12dp`，`radius.lg = 18dp`，`radius.xl = 22dp`，胶囊为 `999dp`。
- 间距基线为 4dp：`space.1/2/3/4/5/6 = 4/8/12/16/20/24dp`，页面边距 24dp，侧栏内容起始偏移 292dp（Windows 浮动侧栏）。
- 字体使用系统无衬线：页面标题 24/600，分区标题 18/600，歌曲标题 16/600，正文 13–14/500，辅助 11.5–13/400，徽标 9.5/600。
- 封面：列表 38dp、播放栏 44dp、歌单卡 166dp、每日推荐拼贴主封面 114dp；全部使用 `radius.md` 以上裁切。
- 列表行高 54dp，行内信息顺序固定为歌名、歌手、专辑、音源徽标、时长、收藏/播放。

## 组件状态

主按钮使用 accent 填充和白色文字；次按钮使用透明底和 `color.border`。悬停提高 surface 一层，按下透明度降至 0.76，禁用透明度 0.42。播放中行使用 accent 低透明度背景和三条等化器动效。音源徽标始终展示来源，账号选择不会改变搜索或播放路由。

## 动效

页面切换 260ms `EaseOutCubic`，卡片进入 220ms，按钮反馈 120ms。列表使用虚拟化和回收，动效只作用于可见容器；减少动效时关闭位移和缩放，仅保留颜色状态变化。
