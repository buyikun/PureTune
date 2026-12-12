using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Microsoft.Win32;
using CloudLitePlayer.Helpers;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;
using CloudLitePlayer.Views;

namespace CloudLitePlayer;

public partial class MainWindow : Window
{
    private enum HomeSourceFilter { All, Netease, QQ }
    private sealed record DiscoverSnapshot(
        List<PlaylistItem> Playlists,
        List<PlaylistItem> Featured,
        List<PlaylistItem> TopLists,
        List<TrackItem> NewSongs,
        string? Error = null);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessWorkingSetSize(IntPtr hProcess, nint dwMinimumWorkingSetSize, nint dwMaximumWorkingSetSize);

    [DllImport("shell32.dll")]
    private static extern int SHQueryUserNotificationState(out int pquns);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, char[] lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern bool IsZoomed(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    private readonly NeteaseApiClient _api = new();
    private readonly AudioPlayerService _player = new();
    private readonly ImageCacheService _imageCache = new();
    private readonly QQMusicApiClient _qq = new();
    private readonly CatalogSearchService _catalogSearch;
    private readonly LxScriptStore _lxScripts = new();
    private readonly ReleaseUpdateService _releaseUpdates = new();
    private readonly LxPlaybackService _lxPlayback;
    private readonly LibraryWorkspaceService _library = new();
    private readonly Dictionary<string, FavoriteSyncRecord> _favoriteSyncMap =
        FavoriteSyncMapService.Load().Where(record => !string.IsNullOrWhiteSpace(record.TrackKey))
            .GroupBy(record => record.TrackKey, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Last(), StringComparer.Ordinal);
    // 当前播放/账号音源；首页来源筛选独立，不再要求整套界面同时只服务一个平台。
    private MusicSource _activeSource = MusicSource.Netease;
    private HomeSourceFilter _homeSourceFilter = HomeSourceFilter.All;
    private readonly Dictionary<MusicSource, DiscoverSnapshot> _homeDiscoverSnapshots = new();
    private readonly DispatcherTimer _memoryTrimTimer;
    private readonly DispatcherTimer _idleTrimTimer;
    private readonly DispatcherTimer _fullscreenWatchTimer;
    private readonly char[] _fgClassBuf = new char[64];
    private bool _isOccludedByFullscreenApp;
    private bool _isInLowPowerBackground;
    private DateTime _lastUserInputUtc = DateTime.UtcNow;
    private DateTime _lastIdleTrimUtc = DateTime.MinValue;
    private AppSettings _settings = new();
    private bool _settingsLoaded;
    private AmbientPalette _lastCoverPalette = new();
    private bool _initializingSettings = true;

    private readonly ObservableCollection<PlaylistItem> _userPlaylists = [];
    private readonly ObservableCollection<PlaylistItem> _createdPlaylists = [];
    private readonly ObservableCollection<PlaylistItem> _favPlaylists = [];
    private readonly ObservableCollection<AlbumItem> _collectedAlbums = [];
    private readonly ObservableCollection<PlaylistItem> _discoverPlaylists = [];
    private readonly ObservableCollection<PlaylistItem> _discoverPlaylistsRow2 = [];
    private readonly ObservableCollection<PlaylistItem> _topLists = [];
    private readonly ObservableCollection<TrackItem> _newSongs = [];
    private readonly ObservableCollection<TrackItem> _artistTopSongs9 = [];
    private readonly ObservableCollection<AlbumItem> _artistAlbums = [];
    // 曲目列表整批替换（List + 重新赋 ItemsSource），而不是对 ObservableCollection 逐个 Add：
    // 上千首歌逐个 Add 会触发上千次 CollectionChanged，切页时肉眼可见地卡。
    private List<TrackItem> _currentTracks = [];
    private List<TrackItem> _allTracksInView = [];
    private List<TrackItem> _dailyPreviewTracks = [];
    private DateOnly? _dailyCacheDate;
    private string _dailySourceSummary = string.Empty;
    private string _dailyRecommendationError = string.Empty;
    private List<TrackItem> _currentArtistAllHotSongs = [];
    private AlbumItem? _currentArtistLatestAlbum;
    private long _currentArtistId;
    private bool _currentArtistFollowed;
    private string _currentArtistMid = string.Empty;
    private bool _currentArtistIsQQ;
    private string _currentArtistBrief = string.Empty;
    private string _currentArtistName = string.Empty;
    private string _currentArtistAvatar = string.Empty;

    // 最近播放记录（持久化到本地 JSON，0ms 秒开，支持跨音源）
    private List<TrackItem> _recentTracks = [];
    private static string RecentTracksPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "CloudLitePlayer",
        "recent_tracks.json");

    // QQ 音乐"我喜欢"的曲目 mid 集合，用来点亮收藏红心（网易云的 _likedSongIds 只对网易云有效）
    private readonly HashSet<string> _qqLikedExternalIds = [];
    private readonly List<PersonalFavorite> _personalFavorites = [];
    private bool _personalFavoritesLoaded;

    // Navigation history stack & collapsible sidebar state
    private readonly Stack<Func<Task>> _navHistory = new();
    private Func<Task>? _currentNavAction;
    private bool _isNavigatingBack;
    private bool _isSidebarDrawerOpen;
    private int _sidebarLoadingGen;
    private bool _isSidebarLoading;
    private bool _isRoamingMode;
    private bool _isFetchingRoamBatch;
    private List<LyricLine> _lyrics = [];
    private bool _lyricsBound;
    private long _lastUiTrackId;
    private readonly Dictionary<string, List<TrackItem>> _playlistMemoryCache = new();
    private HashSet<long> _likedSongIds = [];
    private readonly SemaphoreSlim _crossPlatformLikeSyncGate = new(1, 1);
    private bool _qqLikedIdsLoaded;
    private bool _neteaseLikedIdsLoaded;
    private string _lastLikeSyncStatus = string.Empty;
    private string _activeViewKey = string.Empty;
    private long _currentSourcePlaylistId;
    private string _queueSourceName = string.Empty;
    private (string TrackKey, TimeSpan Position)? _pendingResume;
    private SmtcService? _smtc;
    private long _scrobbledTrackId;

    private bool _isDraggingSlider;
    private double _currentProgressRatio;
    private bool _isLyricsViewOpen;
    private bool _isImmersiveIdle;
    private int _activeLyricIndex = -1;
    private DesktopLyricsWindow? _desktopLyricsWindow;
    private int _desktopLyricIndex = -1;
    private readonly DispatcherTimer _idleHideTimer;
    private Point _lastMousePos;

    // 60fps damped smooth scrolling for Apple Music-like lyric motion
    private double _targetLyricOffset;
    private double _currentLyricOffset;
    private bool _isSmoothScrolling;
    private bool _isRenderHooked;
    private long _lastRenderTicks;
    private DateTime _manualScrollUntil = DateTime.MinValue;

    private CancellationTokenSource? _toastCts;
    private CancellationTokenSource? _playTrackCts;

    // 共享冻结缓动函数：避免每次动画在 UI 线程分配新对象，同时允许 WPF 合成线程走零拷贝快速路径
    private static readonly CubicEase SharedEaseOutCubic = FreezeEase(new CubicEase { EasingMode = EasingMode.EaseOut });
    private static readonly CubicEase SharedEaseInOutCubic = FreezeEase(new CubicEase { EasingMode = EasingMode.EaseInOut });
    private static readonly CubicEase SharedEaseInCubic = FreezeEase(new CubicEase { EasingMode = EasingMode.EaseIn });
    private static readonly QuarticEase SharedEaseOutQuart = FreezeEase(new QuarticEase { EasingMode = EasingMode.EaseOut });
    private static readonly ExponentialEase SharedEaseOutExpo = FreezeEase(new ExponentialEase { EasingMode = EasingMode.EaseOut, Exponent = 4.5 });
    private static readonly BackEase SharedBackEaseOut = FreezeEase(new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.25 });

    // 冻结画刷单例：消除高频交互/切歌/弹窗时的非冻结 Freezable 堆分配与合成器订阅开销
    private static readonly SolidColorBrush BrushLikeRed = FreezeBrush(Color.FromRgb(255, 55, 95));
    private static readonly SolidColorBrush BrushLikeIdleWhite = FreezeBrush(Color.FromArgb(165, 255, 255, 255));
    private static readonly SolidColorBrush BrushGlassPillOnBg = FreezeBrush(Color.FromArgb(62, 255, 255, 255));
    private static readonly SolidColorBrush BrushGlassPillOnBorder = FreezeBrush(Color.FromArgb(135, 255, 255, 255));
    private static readonly SolidColorBrush BrushGlassPillOffBg = FreezeBrush(Color.FromArgb(20, 255, 255, 255));
    private static readonly SolidColorBrush BrushGlassPillOffBorder = FreezeBrush(Color.FromArgb(44, 255, 255, 255));
    private static readonly SolidColorBrush BrushGlassPillOffFg = FreezeBrush(Color.FromArgb(148, 255, 255, 255));
    private static readonly SolidColorBrush BrushNeteaseRed = FreezeBrush(Color.FromRgb(250, 45, 72));
    private static readonly SolidColorBrush BrushNeteaseRedBg = FreezeBrush(Color.FromArgb(40, 250, 45, 72));
    private static readonly SolidColorBrush BrushQQGreen = FreezeBrush(Color.FromRgb(49, 194, 124));
    private static readonly SolidColorBrush BrushQQGreenBg = FreezeBrush(Color.FromArgb(42, 49, 194, 124));
    private static readonly SolidColorBrush BrushVipGold = FreezeBrush(Color.FromRgb(229, 181, 92));
    private static readonly SolidColorBrush BrushVipGoldBg = FreezeBrush(Color.FromArgb(42, 229, 181, 92));

    private static SolidColorBrush FreezeBrush(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private static T FreezeEase<T>(T ease) where T : Freezable
    {
        ease.Freeze();
        return ease;
    }

    // --- 2026-12 优化：内存裁剪 / 并发导航 / 过滤防抖 / 上报收尾 ---
    private int _memoryTrimming;                 // 0 = 空闲，1 = 已有一个裁剪任务在跑
    private int _loadingGeneration;              // LoadingOverlay 代际，防止旧请求关掉新请求的遮罩
    private CancellationTokenSource? _filterCts; // 过滤框防抖
    private CancellationTokenSource? _searchCts; // 搜索请求取消（防止连续回车旧结果覆盖）
    private bool _skeletonActive;                // 骨架屏是否正在展示
    private int _neteaseDiscoverOffset = (DateTime.Now.DayOfYear * 12) % 120;
    private int _qqDiscoverOffset = (DateTime.Now.DayOfYear * 12) % 84;
    private bool _refreshingDiscoverRow2;
    private readonly List<Task> _pendingReports = [];
    private int _lastProgressSecond = -1;
    private string _lastTotalTimeText = string.Empty;
    private bool _ambientPaused;

    public MainWindow()
    {
        AsyncImage.CacheService = _imageCache;
        InitializeComponent();
        _catalogSearch = new CatalogSearchService(_api, _qq);
        _lxPlayback = new LxPlaybackService(_lxScripts);

        UserPlaylistsList.ItemsSource = _createdPlaylists;
        FavPlaylistsList.ItemsSource = _favPlaylists;
        FavAlbumsList.ItemsSource = _collectedAlbums;
        DiscoverPlaylistsGrid.ItemsSource = _discoverPlaylists;
        DiscoverPlaylistsRow2Grid.ItemsSource = _discoverPlaylistsRow2;
        TopListsGrid.ItemsSource = _topLists;
        NewSongsGrid.ItemsSource = _newSongs;
        ArtistTopSongsGrid.ItemsSource = _artistTopSongs9;
        ArtistAlbumsGrid.ItemsSource = _artistAlbums;
        TracksListBox.ItemsSource = _currentTracks;
        WorkspaceList.ItemsSource = _library.LocalTracks;
        LyricsItemsControl.ItemsSource = null;

        ApplyAntiBandingDither();
        UpdateDiscoverGreeting(null);
        UpdateSourceVisuals();
        UpdateLyricsTranslationVisual();
        if (QQCookieStatusText != null)
            QQCookieStatusText.Text = _qq.HasCookie ? "QQ 音乐：Cookie 已保存" : "QQ 音乐：尚未配置 Cookie";

        SourceInitialized += (_, _) =>
        {
            if (PresentationSource.FromVisual(this) is HwndSource src)
                src.AddHook(WndProcHook);
        };

        SearchBox.TextChanged += async (_, _) =>
        {
            var kw = SearchBox.Text;
            bool empty = string.IsNullOrEmpty(kw);
            SearchPlaceholder.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
            SearchClearBtn.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
            await TriggerSearchSuggestAsync(kw);
        };

        _player.TrackChanged += OnTrackChanged;
        try
        {
            _smtc = new SmtcService();
            _smtc.PlayRequested += () => Dispatcher.Invoke(() => { if (!_player.IsPlaying) PlayPauseBtn_Click(this, new RoutedEventArgs()); });
            _smtc.PauseRequested += () => Dispatcher.Invoke(() => { if (_player.IsPlaying) PlayPauseBtn_Click(this, new RoutedEventArgs()); });
            _smtc.NextRequested += () => Dispatcher.Invoke(() => NextBtn_Click(this, new RoutedEventArgs()));
            _smtc.PreviousRequested += () => Dispatcher.Invoke(() => PrevBtn_Click(this, new RoutedEventArgs()));
        }
        catch { _smtc = null; }
        _player.TrackFinished += OnTrackFinished;
        _player.PlayStateChanged += OnPlayStateChanged;
        _player.PositionUpdated += OnPositionUpdated;
        _player.PlaybackError += msg => Dispatcher.Invoke(() => ShowToast($"播放失败：{msg}"));
        _player.RequestPlayTrack += track => Dispatcher.Invoke(async () => await PlayTrackAsync(track));
        _player.GaplessTrackAdvanced += track => Dispatcher.Invoke(async () => await OnGaplessTrackAdvancedAsync(track));
        _player.RequestNextPrefetch += next => Dispatcher.Invoke(async () => await PrefetchNextTrackWithSkipAsync(next));
        _player.StreamPlaybackFailed += (track, failedUrl) => Dispatcher.Invoke(async () => await FallbackPlayViaLocalDownloadAsync(track, failedUrl));

        Loaded += MainWindow_Loaded;

        _idleHideTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(3.5)
        };
        _idleHideTimer.Tick += (_, _) =>
        {
            _idleHideTimer.Stop();
            if (_isLyricsViewOpen && !_isDraggingSlider)
            {
                SetImmersiveIdleState(true);
            }
        };

        // Periodic gentle memory trim keeps long-running footprint ultra low.
        // 最小化时连工作集一起回收（用户认可“关掉一些东西、内存变小”）；
        // 前台使用时只做后台 GC，不动工作集，免得引起周期性掉帧。
        _memoryTrimTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(45)
        };
        _memoryTrimTimer.Tick += (_, _) => TrimIdleMemory(trimWorkingSet: _isInLowPowerBackground);
        _memoryTrimTimer.Start();

        _idleTrimTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(30)
        };
        _idleTrimTimer.Tick += (_, _) => TryTrimWhenIdle();
        _idleTrimTimer.Start();

        // 每 2 秒极轻量检测一次前台是否有游戏/浏览器进入全屏（<0.02ms，零分配），
        // 只要全屏应用遮挡了播放器，即使未手动点最小化也自动切入低功耗瘦身模式（8-20MB / <0.5% CPU）
        _fullscreenWatchTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(2)
        };
        _fullscreenWatchTimer.Tick += (_, _) => CheckFullscreenOcclusion();
        _fullscreenWatchTimer.Start();

        PreviewMouseDown += Window_PreviewMouseDown;
        PreviewMouseWheel += Window_PreviewMouseWheel;
        PreviewKeyDown += Window_PreviewKeyDown;

        LoadAndApplySettings();
    }

    private void LoadAndApplySettings()
    {
        _initializingSettings = true;
        _settings = AppSettingsService.Load();
        _settings.EqualizerBands ??= [0, 0, 0, 0, 0];
        if (_settings.EqualizerBands.Length < 5) _settings.EqualizerBands = _settings.EqualizerBands.Concat(Enumerable.Repeat(0d, 5 - _settings.EqualizerBands.Length)).ToArray();
        for (int band = 0; band < 5; band++) _player.SetEqualizerBand(band, _settings.EqualizerBands[band]);
        bool migratedSettings = false;
        if (!_settings.FavoriteSyncConfigured)
        {
            _settings.CrossPlatformLikeSync = true;
            _settings.FavoriteSyncConfigured = true;
            migratedSettings = true;
        }
        if (migratedSettings) AppSettingsService.Save(_settings);
        _settings.LxCatalogSource = _settings.LxCatalogSource == "all" ||
                                    CatalogSearchService.Sources.Contains(_settings.LxCatalogSource, StringComparer.Ordinal)
            ? _settings.LxCatalogSource
            : "wy";
        _settings.LxScripts = _lxScripts.Scripts.Select(x => x.Metadata).ToList();
        _homeSourceFilter = Enum.TryParse<HomeSourceFilter>(_settings.DiscoverSourceFilter, out var savedHomeFilter)
            ? savedHomeFilter
            : HomeSourceFilter.All;
        CrossPlatformLikeSyncCheckBox.IsChecked = _settings.CrossPlatformLikeSync;
        LxCatalogSourceCombo.SelectedValue = _settings.LxCatalogSource;
        NeteasePlaybackCombo.SelectedValue = _settings.NeteasePlaybackMode;
        QQPlaybackCombo.SelectedValue = _settings.QQPlaybackMode;
        ReportPlaybackCheckBox.IsChecked = _settings.ReportPlaybackToSource;
        PlaybackStrategyCombo.SelectedValue = _settings.PlaybackSwitchStrategy;
        if (DefaultQualityCombo != null) DefaultQualityCombo.SelectedValue = _settings.Quality.ToString();
        AutoSwitchSourceCheckBox.IsChecked = _settings.AutoSwitchSource;
        AutoSwitchPlatformCheckBox.IsChecked = _settings.AutoSwitchPlatform;
        RefreshPlaybackPlatformOrder();
        LxScriptsList.ItemsSource = _lxScripts.Scripts.Select(x => x.Metadata).ToList();
        UpdateHomeFilterVisuals();
        _player.Quality = _settings.Quality;
        _player.PauseFadeMs = _settings.PauseFadeMs;
        _player.Volume = Math.Clamp(_settings.Volume, 0.0, 1.0);
        _syncingVolume = true;
        VolumeSlider.Value = _player.Volume;
        BigVolumeSlider.Value = _player.Volume;
        _syncingVolume = false;
        if (Enum.TryParse<PlayMode>(_settings.PlayMode, out var savedPlayMode))
        {
            _player.Mode = savedPlayMode;
            ApplyPlayModeVisual(savedPlayMode);
        }

        _settings.UltraLowMemoryMode = false;
        _settings.EnableAmbientMotion = true;
        ChkLyricBlur.IsChecked = _settings.EnableLyricBlur;
        DesktopLyricsToggleBtn.Visibility = Visibility.Visible;
        UpdateDesktopLyricsToggleVisual();

        UpdateQualityBadgeTexts();
        CurrentFpsText.Text = $"当前刷新率：{_settings.TargetFps} Hz";
        ApplyAmbientFrameRate(_settings.TargetFps);
        ApplyThemePreset(_settings.ThemePreset, save: false);
        UpdateFadePresetVisuals();
        UpdateFpsPresetVisuals();
        _initializingSettings = false;
        _settingsLoaded = true;
    }

    private void ShowWorkspace(string title, string subtitle, params (string Label, RoutedEventHandler Handler)[] actions)
    {
        WorkspaceTitle.Text = title;
        WorkspaceSubtitle.Text = subtitle;
        WorkspaceActions.Children.Clear();
        foreach (var (label, handler) in actions)
        {
            var button = new Button { Content = label, Margin = new Thickness(0, 0, 8, 0), Padding = new Thickness(16, 7, 16, 7),
                Style = (Style)FindResource("AccentButtonStyle") };
            button.Click += handler; WorkspaceActions.Children.Add(button);
        }
        TrackHeaderPanel.Visibility = Visibility.Collapsed;
        TrackListView.Visibility = Visibility.Collapsed;
        DiscoverView.Visibility = Visibility.Collapsed;
        WorkspacePanel.Visibility = Visibility.Visible;
    }

    private void HideWorkspace() => WorkspacePanel.Visibility = Visibility.Collapsed;

    private void NavLocalLibrary_Click(object sender, RoutedEventArgs e)
    {
        WorkspaceList.ItemsSource = _library.LocalTracks;
        WorkspaceList.DisplayMemberPath = nameof(LocalAudioEntry.Display);
        ShowWorkspace("本地曲库", $"已索引 {_library.LocalTracks.Count} 首 · 文件仍保留在原位置。",
            ("扫描音乐文件夹", ScanLocalLibrary_Click), ("添加音频文件", AddLocalFiles_Click), ("仅移除索引", RemoveLocalEntry_Click));
    }

    private void NavDownloads_Click(object sender, RoutedEventArgs e)
    {
        WorkspaceList.ItemsSource = _library.Downloads; WorkspaceList.DisplayMemberPath = nameof(DownloadEntry.Display);
        ShowWorkspace("下载管理", $"下载文件保存在本机 PureTune/Downloads，共 {_library.Downloads.Count} 首。",
            ("暂停/继续", ToggleDownload_Click), ("失败重试", RetryDownload_Click), ("删除下载", DeleteDownload_Click), ("播放选中", PlayDownloaded_Click));
    }

    private void NavImportPlaylist_Click(object sender, RoutedEventArgs e)
    {
        WorkspaceList.ItemsSource = LibraryWorkspaceService.LoadImportedPlaylists(); WorkspaceList.DisplayMemberPath = nameof(SavedPlaylistEntry.Display);
        ShowWorkspace("导入歌单", "导入的歌单保存在本机，可随时打开；网易云 / QQ 曲目仍使用原目录来源标识。",
            ("从链接导入", ImportPlaylist_Click), ("打开所选歌单", OpenImportedPlaylist_Click));
    }

    private void NavLyrics_Click(object sender, RoutedEventArgs e)
    {
        if (_player.CurrentTrack == null) { ShowToast("请先播放一首歌曲"); return; }
        OpenLyricsView_Click(sender, e);
    }

    private void NavEffects_Click(object sender, RoutedEventArgs e)
    {
        WorkspaceList.ItemsSource = null; WorkspaceList.DisplayMemberPath = null; WorkspaceList.Items.Clear();
        ShowWorkspace("音效", "五段参数均衡器 · 实时作用于 BASS 主混音 · ±12 dB", ("恢复默认", (_, _) =>
        {
            _settings.EqualizerBands = [0, 0, 0, 0, 0];
            for (int i = 0; i < 5; i++) _player.SetEqualizerBand(i, 0);
            RenderEqualizerControls(); AppSettingsService.Save(_settings);
        }));
        RenderEqualizerControls();
    }

    private void RenderEqualizerControls()
    {
        WorkspaceList.Items.Clear();
        string[] labels = ["低频 80 Hz", "低中频 250 Hz", "中频 1 kHz", "高中频 4 kHz", "高频 12 kHz"];
        for (int i = 0; i < labels.Length; i++)
        {
            int band = i;
            var panel = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(4, 9, 12, 9), VerticalAlignment = VerticalAlignment.Center };
            panel.Children.Add(new TextBlock { Text = labels[i], Width = 128, VerticalAlignment = VerticalAlignment.Center, Foreground = (Brush)FindResource("ThemeTextPrimary") });
            var slider = new Slider { Minimum = -12, Maximum = 12, Width = 300, TickFrequency = 1, Value = _settings.EqualizerBands.ElementAtOrDefault(i) };
            var value = new TextBlock { Width = 54, Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, Foreground = (Brush)FindResource("ThemeTextSecondary"), Text = $"{slider.Value:+0.0;-0.0;0.0} dB" };
            slider.ValueChanged += (_, e) => { _player.SetEqualizerBand(band, e.NewValue); value.Text = $"{e.NewValue:+0.0;-0.0;0.0} dB"; _settings.EqualizerBands[band] = e.NewValue; AppSettingsService.Save(_settings); };
            panel.Children.Add(slider); panel.Children.Add(value); WorkspaceList.Items.Add(panel);
        }
        WorkspaceList.Items.Add("拖动滑杆后立即生效；tx/QQ 曲目与其他来源共用同一输出均衡器。");
    }

    private void NavPrivateLibrary_Click(object sender, RoutedEventArgs e)
    {
        WorkspaceList.ItemsSource = _library.ImportedPlaylists; WorkspaceList.DisplayMemberPath = nameof(SavedPlaylistEntry.Display);
        ShowWorkspace("私人曲库", "连接你自己的 WebDAV 文件空间，同步导入歌单索引；凭证仅保存在本机 DPAPI。",
            ("连接设置", ConfigurePrivateLibrary_Click), ("同步远端", SyncPrivateLibrary_Click), ("扫描本地曲库", ScanLocalLibrary_Click));
    }

    private void ConfigurePrivateLibrary_Click(object sender, RoutedEventArgs e)
    {
        var endpoint = new System.Windows.Controls.TextBox { Text = _settings.PrivateLibraryEndpoint, Width = 440, Margin = new Thickness(0, 8, 0, 6), Padding = new Thickness(8) };
        var user = new System.Windows.Controls.TextBox { Text = _settings.PrivateLibraryUsername, Width = 440, Margin = new Thickness(0, 0, 0, 6), Padding = new Thickness(8) };
        var password = new System.Windows.Controls.PasswordBox { Width = 440, Padding = new Thickness(8) };
        var stack = new StackPanel { Margin = new Thickness(20) };
        foreach (var (label, control) in new (string, UIElement)[] { ("WebDAV 地址（账号根目录）", endpoint), ("用户名", user), ("密码 / 应用密码", password) }) { stack.Children.Add(new TextBlock { Text = label, Foreground = (Brush)FindResource("ThemeTextSecondary") }); stack.Children.Add(control); }
        var dialog = new Window { Title = "私人曲库连接", Owner = this, Content = stack, SizeToContent = SizeToContent.WidthAndHeight, WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = (Brush)FindResource("BgWindowBrush") };
        var save = new Button { Content = "保存连接", IsDefault = true, HorizontalAlignment = HorizontalAlignment.Right, Padding = new Thickness(14, 7, 14, 7), Margin = new Thickness(0, 8, 0, 0) };
        save.Click += (_, _) => dialog.DialogResult = true; stack.Children.Add(save);
        if (dialog.ShowDialog() != true) return;
        if (!Uri.TryCreate(endpoint.Text.Trim(), UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)) { ShowToast("请输入有效的 HTTP(S) WebDAV 地址"); return; }
        _settings.PrivateLibraryEndpoint = uri.ToString().TrimEnd('/'); _settings.PrivateLibraryUsername = user.Text.Trim();
        if (!string.IsNullOrEmpty(password.Password)) _settings.PrivateLibraryPasswordProtected = LocalSecretProtector.Protect(password.Password);
        AppSettingsService.Save(_settings); ShowToast("私人曲库连接信息已安全保存");
    }

    private async void SyncPrivateLibrary_Click(object sender, RoutedEventArgs e)
    {
        if (!Uri.TryCreate(_settings.PrivateLibraryEndpoint, UriKind.Absolute, out var uri)) { ConfigurePrivateLibrary_Click(sender, e); return; }
        try
        {
            var secret = LocalSecretProtector.UnprotectOrLegacy(_settings.PrivateLibraryPasswordProtected);
            await _library.SyncWebDavAsync(uri, _settings.PrivateLibraryUsername, secret);
            NavPrivateLibrary_Click(sender, e); ShowToast("私人曲库索引同步完成");
        }
        catch (Exception ex) { ShowToast($"远端同步失败：{ex.Message}"); }
    }

    private void ScanLocalLibrary_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "选择要扫描的音乐文件夹", Multiselect = false };
        if (dialog.ShowDialog(this) != true) return;
        var count = _library.Scan([dialog.FolderName]); NavLocalLibrary_Click(sender, e); ShowToast($"扫描完成，新增 {count} 首");
    }

    private void AddLocalFiles_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter = "音频文件|*.mp3;*.flac;*.wav;*.m4a;*.aac;*.ogg;*.opus;*.wma", Multiselect = true };
        if (dialog.ShowDialog() != true) return;
        foreach (var file in dialog.FileNames) _library.AddLocalFile(file);
        NavLocalLibrary_Click(sender, e);
    }

    private void RemoveLocalEntry_Click(object sender, RoutedEventArgs e)
    {
        if (WorkspaceList.SelectedItem is not LocalAudioEntry item) { ShowToast("请选择本地曲目"); return; }
        _library.RemoveLocal(item, deleteFile: false); NavLocalLibrary_Click(sender, e);
    }

    private async void ImportPlaylist_Click(object sender, RoutedEventArgs e)
    {
        var input = new System.Windows.Controls.TextBox { Text = Clipboard.ContainsText() ? Clipboard.GetText() : "", Margin = new Thickness(0, 12, 0, 12), MinWidth = 420, Padding = new Thickness(9) };
        var promptContent = new StackPanel { Margin = new Thickness(22) };
        promptContent.Children.Add(new TextBlock { Text = "粘贴分享链接、含链接的分享口令，或输入歌单 ID", Foreground = (Brush)FindResource("ThemeTextPrimary") });
        promptContent.Children.Add(input);
        var prompt = new Window { Title = "导入歌单", Owner = this, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            SizeToContent = SizeToContent.WidthAndHeight, ResizeMode = ResizeMode.NoResize, Background = (Brush)FindResource("BgWindowBrush"), Content = promptContent };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var cancel = new Button { Content = "取消", Padding = new Thickness(14, 7, 14, 7), Margin = new Thickness(0, 0, 8, 0) };
        var import = new Button { Content = "读取并预览", Padding = new Thickness(14, 7, 14, 7), IsDefault = true };
        cancel.Click += (_, _) => prompt.DialogResult = false; import.Click += (_, _) => prompt.DialogResult = true;
        buttons.Children.Add(cancel); buttons.Children.Add(import); promptContent.Children.Add(buttons);
        if (prompt.ShowDialog() != true) return;
        var data = input.Text;
        var parsed = LibraryWorkspaceService.ParsePlaylistReference(data);
        if (parsed == null) { MessageBox.Show("未能从口令中提取网易云或 QQ 歌单链接/ID；请粘贴完整分享文本。", "无法解析", MessageBoxButton.OK, MessageBoxImage.Warning); return; }
        try
        {
            var tracks = parsed.Value.Platform == "QQ 音乐"
                ? await _qq.GetPlaylistSongsAsync(parsed.Value.Id)
                : await _api.GetPlaylistTracksAsync(long.Parse(parsed.Value.Id));
            if (tracks.Count == 0) { MessageBox.Show("歌单没有可导入曲目，或服务暂时无法访问。", "导入歌单", MessageBoxButton.OK, MessageBoxImage.Information); return; }
            WorkspaceList.ItemsSource = tracks; WorkspaceList.DisplayMemberPath = nameof(TrackItem.Name);
            WorkspaceSubtitle.Text = $"预览：{parsed.Value.Platform} · {tracks.Count} 首 · 按来源稳定 ID 去重";
            if (MessageBox.Show($"已读取 {tracks.Count} 首。保存为本地歌单？", "确认导入", MessageBoxButton.YesNo) == MessageBoxResult.Yes)
            {
                var name = $"导入歌单 {DateTime.Now:yyyyMMdd-HHmm}"; LibraryWorkspaceService.SaveImportedPlaylist(name, tracks);
                ShowToast($"已导入 {tracks.Count} 首到“{name}”"); NavImportPlaylist_Click(sender, e);
            }
        }
        catch (Exception ex) { MessageBox.Show($"歌单读取失败：{ex.Message}", "导入失败", MessageBoxButton.OK, MessageBoxImage.Error); }
    }

    private void OpenImportedPlaylist_Click(object sender, RoutedEventArgs e)
    {
        if (WorkspaceList.SelectedItem is not SavedPlaylistEntry playlist) { ShowToast("请选择已导入歌单"); return; }
        WorkspaceList.ItemsSource = playlist.Tracks; WorkspaceList.DisplayMemberPath = nameof(TrackItem.Name);
        WorkspaceSubtitle.Text = $"{playlist.Name} · {playlist.Tracks.Count} 首 · 双击曲目播放";
    }

    private async void DownloadCurrentTrack_Click(object sender, RoutedEventArgs e)
    {
        if (_player.CurrentTrack is not TrackItem track) { ShowToast("当前没有正在播放的歌曲"); return; }
        try
        {
            var (url, _, error) = await ResolvePlayUrlAsync(track, GetPreferredQuality(track.Source), CancellationToken.None);
            if (string.IsNullOrWhiteSpace(url)) { ShowToast(error ?? "当前音源未能解析下载地址"); return; }
            var entry = new DownloadEntry { TrackName = track.Name, Artist = track.Artists, Source = track.SourceName, LXSourceId = track.LXSourceId, LXTrackId = track.LXTrackId, ExternalId = track.ExternalId, ExternalSongId = track.ExternalSongId, MediaMid = track.MediaMid, ExternalAlbumId = track.ExternalAlbumId, TrackId = track.Id, DurationMs = track.DurationMs, Url = url };
            var progress = new Progress<long>(bytes => entry.Bytes = bytes);
            var result = await _library.StartDownloadAsync(track, url, entry, progress);
            ShowToast($"已下载：{result.TrackName}"); NavDownloads_Click(sender, e);
        }
        catch (Exception ex) { MessageBox.Show($"下载失败：{ex.Message}", "下载管理", MessageBoxButton.OK, MessageBoxImage.Error); }
    }

    private async void RetryDownload_Click(object sender, RoutedEventArgs e)
    {
        if (WorkspaceList.SelectedItem is not DownloadEntry entry) { ShowToast("请选择下载任务"); return; }
        try { entry.State = "下载中"; _library.UpsertDownload(entry); var track = TrackFromDownload(entry); var (url, _, error) = await ResolvePlayUrlAsync(track, GetPreferredQuality(track.Source), CancellationToken.None); if (string.IsNullOrWhiteSpace(url)) throw new InvalidOperationException(error ?? "无法重新解析下载地址"); entry.Url = url; await _library.StartDownloadAsync(track, url, entry, new Progress<long>(bytes => entry.Bytes = bytes)); NavDownloads_Click(sender, e); ShowToast("下载完成"); }
        catch (OperationCanceledException) { NavDownloads_Click(sender, e); }
        catch (Exception ex) { entry.State = "失败"; _library.UpsertDownload(entry); ShowToast($"重试失败：{ex.Message}"); }
    }

    private static TrackItem TrackFromDownload(DownloadEntry entry) => new() { Id = entry.TrackId, Name = entry.TrackName, Artists = entry.Artist, LXSourceId = entry.LXSourceId, LXTrackId = entry.LXTrackId, ExternalId = entry.ExternalId, ExternalSongId = entry.ExternalSongId, MediaMid = entry.MediaMid, ExternalAlbumId = entry.ExternalAlbumId, DurationMs = entry.DurationMs, Source = entry.LXSourceId == "tx" ? MusicSource.QQ : MusicSource.Netease };

    private void ToggleDownload_Click(object sender, RoutedEventArgs e)
    {
        if (WorkspaceList.SelectedItem is not DownloadEntry entry) { ShowToast("请选择下载任务"); return; }
        if (entry.State == "下载中") { if (_library.PauseDownload(entry)) ShowToast("正在暂停并保留已下载内容…"); else ShowToast("任务当前不在运行"); }
        else _ = RetryDownloadTaskAsync(entry);
    }

    private async Task RetryDownloadTaskAsync(DownloadEntry entry)
    {
        try { entry.State = "下载中"; _library.UpsertDownload(entry); var track = TrackFromDownload(entry); var (url, _, error) = await ResolvePlayUrlAsync(track, GetPreferredQuality(track.Source), CancellationToken.None); if (string.IsNullOrWhiteSpace(url)) throw new InvalidOperationException(error ?? "无法重新解析下载地址"); entry.Url = url; await _library.StartDownloadAsync(track, url, entry, new Progress<long>(bytes => entry.Bytes = bytes)); Dispatcher.Invoke(() => NavDownloads_Click(this, new RoutedEventArgs())); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { entry.State = "失败"; _library.UpsertDownload(entry); Dispatcher.Invoke(() => ShowToast($"下载失败：{ex.Message}")); }
    }

    private void PlayDownloaded_Click(object sender, RoutedEventArgs e)
    {
        if (WorkspaceList.SelectedItem is not DownloadEntry entry || !File.Exists(entry.FilePath)) { ShowToast("请选择已完成的下载"); return; }
        var track = new TrackItem { Id = DateTime.UtcNow.Ticks, Name = entry.TrackName, Artists = entry.Artist, DurationMs = 0 };
        _player.SetQueueAndSelect([track], track); _player.PlayUrl(track, entry.FilePath, isLocalFile: true);
    }

    private void DeleteDownload_Click(object sender, RoutedEventArgs e)
    {
        if (WorkspaceList.SelectedItem is not DownloadEntry entry) { ShowToast("请选择下载项"); return; }
        if (MessageBox.Show("删除本地下载文件？", "确认删除", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        try { if (File.Exists(entry.FilePath)) File.Delete(entry.FilePath); _library.Downloads.Remove(entry); NavDownloads_Click(sender, e); } catch (Exception ex) { ShowToast($"删除失败：{ex.Message}"); }
    }

    private void WorkspaceList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (WorkspaceList.SelectedItem is LocalAudioEntry local && File.Exists(local.Path))
        {
            var track = new TrackItem { Id = DateTime.UtcNow.Ticks, Name = local.Name, Artists = local.Artist, DurationMs = local.DurationMs };
            _player.SetQueueAndSelect([track], track); _player.PlayUrl(track, local.Path, isLocalFile: true); return;
        }
        if (WorkspaceList.SelectedItem is DownloadEntry download && File.Exists(download.FilePath))
        {
            PlayDownloaded_Click(sender, e); return;
        }
        if (WorkspaceList.SelectedItem is TrackItem trackItem)
        {
            _player.SetQueueAndSelect([trackItem], trackItem); _ = PlayTrackAsync(trackItem);
        }
    }

    private void ApplyAmbientFrameRate(int fps)
    {
        if (Resources["AmbientGlowStoryboard"] is Storyboard sb)
        {
            // Ambient slow drift runs smoothly at half display refresh (capped at 60) so GPU stays cool
            Timeline.SetDesiredFrameRate(sb, Math.Clamp(fps / 2, 30, 60));
        }
    }

    private void ApplyAntiBandingDither()
    {
        // 128x128 monochrome noise tile (~64KB RAM) eliminates 8-bit dark gradient banding / ripples
        const int size = 128;
        var bmp = new System.Windows.Media.Imaging.WriteableBitmap(size, size, 96, 96, PixelFormats.Bgra32, null);
        var pixels = new byte[size * size * 4];
        var rng = new Random(2026);
        for (int i = 0; i < pixels.Length; i += 4)
        {
            byte v = (byte)rng.Next(0, 256);
            pixels[i] = v;
            pixels[i + 1] = v;
            pixels[i + 2] = v;
            pixels[i + 3] = 255;
        }
        bmp.WritePixels(new Int32Rect(0, 0, size, size), pixels, size * 4, 0);
        bmp.Freeze();

        var tile = new ImageBrush(bmp)
        {
            TileMode = TileMode.Tile,
            Viewport = new Rect(0, 0, size, size),
            ViewportUnits = BrushMappingMode.Absolute,
            Stretch = Stretch.None
        };
        tile.Freeze();

        ShellDitherLayer.Background = tile;
        LyricsDitherLayer.Background = tile;
    }

    private void UpdateDiscoverGreeting(string? nickname)
    {
        var now = DateTime.Now;
        string[] weekDays = ["星期日", "星期一", "星期二", "星期三", "星期四", "星期五", "星期六"];
        string dateLabel = $"{now.Month}月{now.Day}日 {weekDays[(int)now.DayOfWeek]}";
        DiscoverDateText.Text = dateLabel;
        DailyBannerDateLabel.Text = $"{dateLabel} · 每天 6:00 更新";
        DailyWatermarkDay.Text = $"{now.Month}/{now.Day}";

        string hello = now.Hour switch
        {
            < 6 => "夜深了",
            < 11 => "早上好",
            < 14 => "中午好",
            < 18 => "下午好",
            _ => "晚上好"
        };
        DiscoverGreetingText.Text = string.IsNullOrWhiteSpace(nickname) ? $"{hello}，音乐探索者" : $"{hello}，{nickname}";
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        UpdateTopBarCompactLayout();
        try
        {
            await LoadInitialDataAsync();
        }
        catch (Exception ex)
        {
            ShowToast($"启动加载失败：{ex.Message}");
        }
    }

    private async Task LoadInitialDataAsync()
    {
        // 启动即首页：这里不走 LoadDiscoverAsync（只刷新数据），所以要自己声明视图 key，
        // 否则侧栏的指南针打开时没有高亮。
        _activeViewKey = "discover";
        _currentSourcePlaylistId = 0;
        UpdateNavIndicators();

        // 1. Instant 0ms render from local startup cache
        var cached = LocalCacheService.Load();

        // QQ 音乐如果留着登录票据，启动时先把昵称/头像准备好（本地有缓存就零网络）
        if (_qq.HasCookie)
            _ = _qq.LoadProfileAsync();

        if (cached != null)
        {
            _userPlaylists.Clear();
            foreach (var playlist in cached.UserPlaylists)
                _userPlaylists.Add(playlist);
            _collectedAlbums.Clear();
            SyncSidebarPlaylistGroups();
            SyncSidebarAlbumGroup();
            if (cached.User is { IsLoggedIn: true } cachedUser)
            {
                RenderUserHeader(cachedUser);
                _ = LoadUserAvatarAsync(cachedUser.AvatarUrl);
            }
            if (cached.LikedSongIds.Count > 0)
                _likedSongIds = [.. cached.LikedSongIds];
            // 主页推荐先用缓存即时渲染，启动后自动刷新覆盖
            _discoverPlaylists.Clear();
            foreach (var pl in cached.DiscoverPlaylists.Take(12)) _discoverPlaylists.Add(pl);
            _discoverPlaylistsRow2.Clear();
            foreach (var pl in cached.DiscoverPlaylists.Skip(12).Take(12)) _discoverPlaylistsRow2.Add(pl);
            DiscoverRow2Section.Visibility = _discoverPlaylistsRow2.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            _topLists.Clear();
            foreach (var top in cached.TopLists.Take(12)) _topLists.Add(top);
            TopListsSection.Visibility = _topLists.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            _newSongs.Clear();
            foreach (var song in cached.NewSongs.Take(12)) _newSongs.Add(song);
        }

        // 恢复上次退出前播放栏显示的歌曲与队列（保持暂停状态、零音频流开销，点播放即可直接续听）
        RestoreLastPlayedTrack(cached);
        if (IsDesktopLyricsEnabled)
            ShowDesktopLyricsWindow();

        // Accounts initialize independently from the LX/GD catalog and do not block catalog browse/search.
        _currentNavAction = LoadDiscoverAsync;
        if (_api.CurrentUser.IsLoggedIn || _qq.HasCookie)
            _ = LoadDailyBannerPreviewAsync();
        else
            await LoadDailyBannerPreviewAsync();
        if (_qq.HasCookie)
            _ = LoadQQLibraryAsync(quiet: true);
        _ = RefreshUserAndPlaylistsAsync();
        // 启动即自动刷新主页推荐，不用手动点刷新
        _ = RefreshHomeDiscoverAsync(showSpinner: false);
        SaveStartupCache();

        // 3. 启动数据与首屏封面落稳后做一次一次性启动页回收（仅启动后执行一次，日常前台使用绝不触发缺页卡顿）
        _ = Task.Delay(1500).ContinueWith(_ => TrimIdleMemory(trimWorkingSet: true));
    }

    /// <summary>
    /// 并发导航时，旧请求的 finally 不能关掉新请求刚打开的遮罩，所以用代际号配对。
    /// 悬浮玻璃药丸平滑淡入/微缩放/下浮，并按需启停旋转弧线动画（隐藏后零开销）。
    /// </summary>
    private int BeginLoading(string? message = null)
    {
        int gen = ++_loadingGeneration;
        LoadingOverlayText.Text = string.IsNullOrWhiteSpace(message) ? "正在加载..." : message;

        bool alreadyVisible = LoadingOverlay.Visibility == Visibility.Visible;
        LoadingOverlay.Visibility = Visibility.Visible;

        var dur = TimeSpan.FromMilliseconds(180);

        if (!alreadyVisible || LoadingOverlay.Opacity < 0.95)
        {
            LoadingOverlay.BeginAnimation(OpacityProperty, new DoubleAnimation(LoadingOverlay.Opacity, 1.0, dur) { EasingFunction = SharedEaseOutCubic });
            LoadingPillTranslate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(-8, 0, dur) { EasingFunction = SharedEaseOutCubic });
            LoadingPillScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.95, 1.0, dur) { EasingFunction = SharedEaseOutCubic });
            LoadingPillScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.95, 1.0, dur) { EasingFunction = SharedEaseOutCubic });
        }

        if (Resources["LoadingSpinnerStoryboard"] is Storyboard sb)
            sb.Begin(this, true);

        return gen;
    }

    private void EndLoading(int generation)
    {
        if (generation != _loadingGeneration)
            return;

        var dur = TimeSpan.FromMilliseconds(150);

        var fadeOut = new DoubleAnimation(LoadingOverlay.Opacity, 0.0, dur) { EasingFunction = SharedEaseInOutCubic };
        fadeOut.Completed += (_, _) =>
        {
            if (generation == _loadingGeneration)
            {
                LoadingOverlay.Visibility = Visibility.Collapsed;
                if (Resources["LoadingSpinnerStoryboard"] is Storyboard sb)
                    sb.Stop(this);
            }
        };

        LoadingOverlay.BeginAnimation(OpacityProperty, fadeOut);
        LoadingPillTranslate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0, -6, dur) { EasingFunction = SharedEaseInOutCubic });
        LoadingPillScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1.0, 0.96, dur) { EasingFunction = SharedEaseInOutCubic });
        LoadingPillScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1.0, 0.96, dur) { EasingFunction = SharedEaseInOutCubic });
    }

    /// <summary>进入异步加载（搜索/未缓存歌单/专辑）时，隐藏旧列表并展示轻量呼吸骨架屏，避免旧数据闪烁与布局跳动。</summary>
    private void BeginTrackListSkeleton(bool includeArtistStrip = false)
    {
        _skeletonActive = true;
        TracksListBox.BeginAnimation(OpacityProperty, null);
        TracksListBox.Opacity = 0;
        TracksListBox.IsHitTestVisible = false;

        SearchArtistsSection.Visibility = Visibility.Collapsed;
        SearchArtistsList.ItemsSource = null;

        SearchArtistsSkeleton.Visibility = includeArtistStrip ? Visibility.Visible : Visibility.Collapsed;
        TrackListSkeleton.BeginAnimation(OpacityProperty, null);
        TrackListSkeleton.Visibility = Visibility.Visible;
        TrackListSkeleton.Opacity = 0.65;

        if (Resources["SkeletonPulseStoryboard"] is Storyboard sb)
            sb.Begin(this, true);
    }

    /// <summary>加载完成或取消时收起骨架屏，并可选触发列表与艺人卡片的丝滑上浮淡入。</summary>
    private void EndTrackListSkeleton(bool animateReveal = false)
    {
        if (_skeletonActive)
        {
            _skeletonActive = false;
            if (Resources["SkeletonPulseStoryboard"] is Storyboard sb)
                sb.Stop(this);
            TrackListSkeleton.BeginAnimation(OpacityProperty, null);
            TrackListSkeleton.Visibility = Visibility.Collapsed;
            SearchArtistsSkeleton.Visibility = Visibility.Collapsed;
        }

        TracksListBox.IsHitTestVisible = true;
        if (animateReveal)
        {
            AnimateTrackListReveal();
        }
        else
        {
            TracksListBox.BeginAnimation(OpacityProperty, null);
            TracksListBox.Opacity = 1.0;
            TracksListTranslate.BeginAnimation(TranslateTransform.YProperty, null);
            TracksListTranslate.Y = 0;
        }
    }

    private void AnimateTrackListReveal()
    {
        var dur = TimeSpan.FromMilliseconds(260);

        TracksListBox.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, 1.0, dur) { EasingFunction = SharedEaseOutQuart });
        TracksListTranslate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(14.0, 0.0, dur) { EasingFunction = SharedEaseOutQuart });

        if (SearchArtistsSection.Visibility == Visibility.Visible)
        {
            var artistDur = TimeSpan.FromMilliseconds(240);
            SearchArtistsSection.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, 1.0, artistDur) { EasingFunction = SharedEaseOutQuart });
            SearchArtistsTranslate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(10.0, 0.0, artistDur) { EasingFunction = SharedEaseOutQuart });
        }
    }

    private void ResetTracksScrollToTop()
    {
        if (FindDescendant<ScrollViewer>(TracksListBox) is ScrollViewer sv)
            sv.ScrollToTop();
    }

    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match)
                return match;
            var nested = FindDescendant<T>(child);
            if (nested != null)
                return nested;
        }
        return null;
    }

    private static T? FindDescendant<T>(DependencyObject root, Func<T, bool> predicate) where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match && predicate(match)) return match;
            var nested = FindDescendant(child, predicate);
            if (nested != null) return nested;
        }
        return null;
    }

    /// <summary>
    /// 内存裁剪（全代 GC + 工作集裁剪）很重，放在 UI 线程会卡住动画和 20Hz 进度 tick。
    /// 改到后台线程执行；_memoryTrimming 防止多次请求排队互相踩踏。
    /// 工作集裁剪只在最小化/需要时做，避免使用中频繁缺页反而变卡。
    /// </summary>
    private void TrimIdleMemory(bool trimWorkingSet = true)
    {
        if (Interlocked.CompareExchange(ref _memoryTrimming, 1, 0) != 0) return;

        _ = Task.Run(() =>
        {
            try
            {
                System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: false, compacting: true);
                if (trimWorkingSet)
                {
                    using var proc = Process.GetCurrentProcess();
                    SetProcessWorkingSetSize(proc.Handle, -1, -1);
                }
            }
            catch { }
            finally
            {
                Volatile.Write(ref _memoryTrimming, 0);
            }
        });
    }

    private void MarkUserActivity()
    {
        _lastUserInputUtc = DateTime.UtcNow;
        ResumeAmbientMotion();
    }

    private void TryTrimWhenIdle()
    {
        if (WindowState == WindowState.Minimized)
            return;

        var now = DateTime.UtcNow;
        // 前台使用时绝不调用 SetProcessWorkingSetSize 驱逐渲染页（防缺页卡顿）；
        // 闲置 45 秒且物理内存超过 120 MB 时，在后台线程做一次非阻塞 Gen2 + LOH 压缩回收。
        if ((now - _lastUserInputUtc).TotalSeconds < 45)
            return;

        if ((now - _lastIdleTrimUtc).TotalSeconds < 45)
            return;

        _lastIdleTrimUtc = now;
        long workingSet;
        using (var proc = Process.GetCurrentProcess())
            workingSet = proc.WorkingSet64;
        if (workingSet < 120L * 1024 * 1024)
            return;

        TrimIdleMemory(trimWorkingSet: false);
    }

    private void CachePlaylistInMemory(string key, List<TrackItem> tracks)
    {
        // 保留最近访问的 3 个歌单在内存（最小化/全屏自动清空），快速来回切换零磁盘反序列化卡顿
        if (!_playlistMemoryCache.ContainsKey(key) && _playlistMemoryCache.Count >= 3)
        {
            var oldestKey = _playlistMemoryCache.Keys.FirstOrDefault(k => k != _activeViewKey);
            if (oldestKey != null)
                _playlistMemoryCache.Remove(oldestKey);
        }
        _playlistMemoryCache[key] = tracks;
    }

    private void ReleaseHiddenArtistVisuals()
    {
        if (ArtistProfileView.Visibility == Visibility.Visible)
            return;
        if (_artistAlbums.Count == 0 && _artistTopSongs9.Count == 0 && ArtistHeroAvatarBrush.ImageSource == null)
            return;

        ArtistHeroAvatarBrush.ImageSource = null;
        ArtistLatestCover.Source = null;
        ArtistBioBlurBg.Source = null;
        _artistTopSongs9.Clear();
        _artistAlbums.Clear();
    }

    private async Task PrewarmTopPlaylistsAsync()
    {
        var topIds = _userPlaylists.Take(2).Select(p => p.Id).ToList();
        foreach (var id in topIds)
        {
            var key = $"pl_{id}";
            if (!_playlistMemoryCache.ContainsKey(key))
            {
                var disk = await Task.Run(() => LocalCacheService.LoadPlaylistTracks(key));
                if (disk != null && disk.Count > 0)
                {
                    CachePlaylistInMemory(key, disk);
                }
                else
                {
                    try
                    {
                        var tracks = await _api.GetPlaylistTracksAsync(id);
                        if (tracks.Count > 0)
                        {
                            CachePlaylistInMemory(key, tracks);
                            _ = Task.Run(() => LocalCacheService.SavePlaylistTracks(key, tracks));
                        }
                    }
                    catch { }
                }
            }
        }
    }

    private async Task RefreshUserAndPlaylistsAsync()
    {
        var user = await _api.RefreshUserProfileAsync();
        await ApplyUserProfileAsync(user);
    }

    private async void LxCatalogSource_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_initializingSettings || LxCatalogSourceCombo?.SelectedValue is not string source)
            return;
        if (source != "all" && !CatalogSearchService.Sources.Contains(source, StringComparer.Ordinal))
            return;
        _settings.LxCatalogSource = source;
        _settings.LxCatalogModeConfigured = true;
        AppSettingsService.Save(_settings);
        if (_activeViewKey.StartsWith("lx_search_", StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(SearchBox.Text))
            await ExecuteSearchKeywordAsync(SearchBox.Text.Trim());
    }

    private async void LxScriptAddUrl_Click(object sender, RoutedEventArgs e)
    {
        try { await _lxScripts.ImportUrlAsync(LxScriptUrlBox.Text.Trim()); RefreshLxScripts(); LxScriptUrlBox.Clear(); ShowToast("洛雪音源已添加并加密保存"); }
        catch (Exception ex) { ShowToast($"添加音源失败：{ex.Message}"); }
    }

    private void LxScriptAddFile_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter = "洛雪音源脚本 (*.js)|*.js", CheckFileExists = true };
        if (dialog.ShowDialog(this) != true) return;
        try { _lxScripts.ImportFile(dialog.FileName); RefreshLxScripts(); ShowToast("洛雪音源已添加并加密保存"); }
        catch (Exception ex) { ShowToast($"添加音源失败：{ex.Message}"); }
    }

    private void LxScriptAddFiles_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter = "洛雪音源脚本 (*.js;*.txt)|*.js;*.txt", CheckFileExists = true, Multiselect = true };
        if (dialog.ShowDialog(this) != true) return;
        var results = _lxScripts.ImportFiles(dialog.FileNames);
        RefreshLxScripts();
        var counts = BatchImportSummary.Count(results.Select(x => (x.Imported, x.Duplicate, x.Error)));
        LxScriptBatchResultsText.Text = $"批量导入：成功 {counts.Imported}，重复跳过 {counts.Duplicates}，错误 {counts.Errors}\n" + string.Join("\n", results.Select(x => $"{System.IO.Path.GetFileName(x.Path)}：{(x.Imported ? "已导入" : x.Duplicate ? "重复跳过" : "失败 — " + (x.Error ?? "未知原因"))}"));
        LxScriptBatchResultsText.Visibility = Visibility.Visible;
    }

    private async void TrackAddToPlaylist_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is TrackItem contextTrack) TracksListBox.SelectedItem = contextTrack;
        if (TracksListBox.SelectedItem is not TrackItem track) { ShowToast("请先选择一首歌曲"); return; }
        var platformNames = new List<string>();
        if (_api.CurrentUser.IsLoggedIn) platformNames.Add("网易云");
        if (_qq.HasCookie) platformNames.Add("QQ 音乐");
        if (platformNames.Count == 0) { ShowToast("请先登录网易云或 QQ 音乐账号"); return; }
        var platform = PromptChoice("选择平台", platformNames);
        if (platform is null) return;
        bool isQq = platform == "QQ 音乐";
        var playlists = isQq ? await _qq.GetUserPlaylistsAsync() : await _api.GetUserPlaylistsAsync(_api.CurrentUser.UserId);
        playlists = playlists.Where(p => p.IsMine && !(isQq && (p.ExternalId == "liked" || p.ExternalKind == 201))).ToList();
        if (playlists.Count == 0) { ShowToast("没有可用的自建歌单，请先在对应平台创建歌单"); return; }
        var name = PromptChoice("选择自建歌单", playlists.Select(p => p.Name).ToList());
        if (name is null) return;
        var target = playlists.First(p => p.Name == name);
        bool success = false;
        if (!isQq && track.LXSourceId == "wy" && long.TryParse(track.LXTrackId, out var wyId))
            success = await _api.AddSongToPlaylistAsync(target.Id, wyId);
        else if (isQq && track.LXSourceId == "tx" && long.TryParse(track.ExternalId, out var txId))
            success = await _qq.AddSongToPlaylistAsync(target.ExternalId, target.ExternalKind, txId, track.QqSongType);
        ShowToast(success ? $"已添加到「{target.Name}」" : $"云端添加失败，歌曲仍保留在本地。请确认歌曲与目标平台一致（{target.Name}）");
    }

    private string? PromptChoice(string title, List<string> choices)
    {
        var dialog = new Window { Owner = this, Title = title, Width = 340, Height = 170, WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.NoResize, Background = (System.Windows.Media.Brush)FindResource("ThemeSettingsBgBrush") };
        var combo = new ComboBox { ItemsSource = choices, SelectedIndex = 0, Margin = new Thickness(16) };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var ok = new Button { Content = "确定", IsDefault = true, Width = 76, Margin = new Thickness(8) }; ok.Click += (_, _) => dialog.DialogResult = true;
        var cancel = new Button { Content = "取消", IsCancel = true, Width = 76, Margin = new Thickness(8) };
        buttons.Children.Add(ok); buttons.Children.Add(cancel);
        var panel = new StackPanel(); panel.Children.Add(combo); panel.Children.Add(buttons); dialog.Content = panel;
        return dialog.ShowDialog() == true ? combo.SelectedItem?.ToString() : null;
    }

    private void LxScriptEnabled_Changed(object sender, RoutedEventArgs e)
    {
        if (_initializingSettings || sender is not CheckBox { Tag: string id, IsChecked: bool enabled }) return;
        try { _lxScripts.SetEnabled(id, enabled); RefreshLxScripts(); } catch { }
    }
    private void LxScriptUp_Click(object sender, RoutedEventArgs e) => MoveLxScript(sender, -1);
    private void LxScriptDown_Click(object sender, RoutedEventArgs e) => MoveLxScript(sender, 1);
    private async void LxScriptUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string id }) return;
        try { await _lxScripts.UpdateAsync(id); RefreshLxScripts(); ShowToast("音源已更新"); }
        catch (Exception ex) { ShowToast($"更新音源失败：{ex.Message}"); }
    }
    private async void LxScriptDetect_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string id } btn) return;
        var script = _lxScripts.Scripts.FirstOrDefault(x => x.Metadata.Id == id);
        if (script == null) return;
        btn.IsEnabled = false;
        LxDetectResultsText.Visibility = Visibility.Visible;
        var lines = new List<string> { $"检测「{script.Metadata.Name}」：逐平台取样本歌逐音质实测解析" };
        LxDetectResultsText.Text = string.Join("\n", lines);
        var qualityOrder = new[] { "128k", "320k", "flac", "flac24bit" };
        var qualityLabel = new Dictionary<string, string> { ["128k"] = "128k", ["320k"] = "320k", ["flac"] = "无损", ["flac24bit"] = "Hi-Res" };
        try
        {
            foreach (var source in script.Metadata.Sources)
            {
                var declared = script.Metadata.QualitysBySource.TryGetValue(source, out var bySource)
                    ? bySource : script.Metadata.Qualitys;
                var cells = new List<string>();
                TrackItem? sample = null;
                try
                {
                    var (tracks, _) = await _catalogSearch.SearchAsync(source, "晴天", 3);
                    sample = tracks.FirstOrDefault();
                }
                catch { }
                foreach (var quality in qualityOrder)
                {
                    if (!declared.Contains(quality, StringComparer.Ordinal)) { cells.Add($"{qualityLabel[quality]} —"); continue; }
                    if (sample == null) { cells.Add($"{qualityLabel[quality]} 无样本"); continue; }
                    try
                    {
                        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
                        var url = await _lxScripts.GetRuntime(id).ResolveAsync(sample, quality, cts.Token);
                        cells.Add($"{qualityLabel[quality]} {(string.IsNullOrWhiteSpace(url) ? "失败" : "通过")}");
                    }
                    catch { cells.Add($"{qualityLabel[quality]} 失败"); }
                    LxDetectResultsText.Text = string.Join("\n", lines.Concat([$"正在检测 {CatalogSearchService.DisplayName(source)}… " + string.Join(" · ", cells)]));
                }
                lines.Add($"{CatalogSearchService.DisplayName(source)}：{string.Join(" · ", cells)}");
                LxDetectResultsText.Text = string.Join("\n", lines);
            }
            lines.Add("检测完成（样本歌解析结果，不代表每首歌都可用）");
            LxDetectResultsText.Text = string.Join("\n", lines);
        }
        catch (Exception ex)
        {
            LxDetectResultsText.Text = string.Join("\n", lines) + $"\n检测中断：{ex.Message}";
        }
        finally { btn.IsEnabled = true; }
    }
    private void MoveLxScript(object sender, int delta)
    { if (sender is Button { Tag: string id }) { _lxScripts.Move(id, delta); RefreshLxScripts(); } }
    private void LxScriptRemove_Click(object sender, RoutedEventArgs e)
    { if (sender is Button { Tag: string id }) { _lxScripts.Remove(id); RefreshLxScripts(); } }
    private void RefreshLxScripts()
    {
        var items = _lxScripts.Scripts.Select(x => x.Metadata).ToList();
        LxScriptsList.ItemsSource = items;
        _settings.LxScripts = items;
        AppSettingsService.Save(_settings);
    }
    private void NeteasePlayback_Changed(object sender, SelectionChangedEventArgs e)
    { if (!_initializingSettings && NeteasePlaybackCombo?.SelectedValue is string value) { _settings.NeteasePlaybackMode = value; AppSettingsService.Save(_settings); } }
    private sealed record PlaybackPlatform(string Id, string Label);
    private static readonly PlaybackPlatform[] PlaybackPlatforms = [new("tx","QQ 音乐"),new("wy","网易云音乐"),new("kw","酷我音乐"),new("kg","酷狗音乐"),new("mg","咪咕音乐")];
    private void RefreshPlaybackPlatformOrder() { if (PlaybackPlatformOrderList == null) return; var order = _settings.PlaybackPlatformOrder.Where(x => PlaybackPlatforms.Any(p => p.Id == x)).Distinct().ToList(); order.AddRange(PlaybackPlatforms.Select(x => x.Id).Except(order)); _settings.PlaybackPlatformOrder = order; PlaybackPlatformOrderList.ItemsSource = order.Select(id => PlaybackPlatforms.First(x => x.Id == id)).ToList(); }
    private void DefaultQuality_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_settingsLoaded || DefaultQualityCombo?.SelectedValue is not string tag) return;
        if (!Enum.TryParse<AudioQuality>(tag, out var q)) return;
        _settings.Quality = q;
        _settings.QQQuality = q;
        AppSettingsService.Save(_settings);
    }
    private void PlaybackStrategy_Changed(object sender, SelectionChangedEventArgs e) { if (!_initializingSettings && PlaybackStrategyCombo?.SelectedValue is string value) { _settings.PlaybackSwitchStrategy = value; AppSettingsService.Save(_settings); } }
    private void PlaybackSwitch_Changed(object sender, RoutedEventArgs e) { if (!_initializingSettings && AutoSwitchSourceCheckBox != null) { _settings.AutoSwitchSource = AutoSwitchSourceCheckBox.IsChecked == true; _settings.AutoSwitchPlatform = AutoSwitchPlatformCheckBox.IsChecked == true; AppSettingsService.Save(_settings); } }
    private void MovePlaybackPlatform(object sender, int delta) { if (sender is not Button { Tag: string id }) return; var order = _settings.PlaybackPlatformOrder; int i = order.IndexOf(id), j = i + delta; if (i < 0 || j < 0 || j >= order.Count) return; (order[i], order[j]) = (order[j], order[i]); RefreshPlaybackPlatformOrder(); AppSettingsService.Save(_settings); }
    private void PlaybackPlatformUp_Click(object sender, RoutedEventArgs e) => MovePlaybackPlatform(sender, -1);
    private void PlaybackPlatformDown_Click(object sender, RoutedEventArgs e) => MovePlaybackPlatform(sender, 1);
    private void QQPlayback_Changed(object sender, SelectionChangedEventArgs e)
    { if (!_initializingSettings && QQPlaybackCombo?.SelectedValue is string value) { _settings.QQPlaybackMode = value; AppSettingsService.Save(_settings); } }
    private void ReportPlayback_Changed(object sender, RoutedEventArgs e)
    { if (!_initializingSettings && ReportPlaybackCheckBox != null) { _settings.ReportPlaybackToSource = ReportPlaybackCheckBox.IsChecked == true; AppSettingsService.Save(_settings); } }

    private async void HomeFilterAllBtn_Click(object sender, RoutedEventArgs e)
        => await SetHomeSourceFilterAsync(HomeSourceFilter.All);

    private async void HomeFilterNeteaseBtn_Click(object sender, RoutedEventArgs e)
        => await SetHomeSourceFilterAsync(HomeSourceFilter.Netease);

    private async void HomeFilterQQBtn_Click(object sender, RoutedEventArgs e)
        => await SetHomeSourceFilterAsync(HomeSourceFilter.QQ);

    private async Task SetHomeSourceFilterAsync(HomeSourceFilter filter)
    {
        _homeSourceFilter = filter;
        _settings.DiscoverSourceFilter = filter.ToString();
        AppSettingsService.Save(_settings);
        UpdateHomeFilterVisuals();

        if (_activeViewKey == "discover" || DiscoverView.Visibility == Visibility.Visible)
        {
            await Task.WhenAll(
                RefreshHomeDiscoverAsync(showSpinner: true),
                LoadDailyBannerPreviewAsync());
        }
    }

    private void UpdateHomeFilterVisuals()
    {
        if (HomeFilterAllBtn == null || HomeFilterNeteaseBtn == null || HomeFilterQQBtn == null)
            return;

        bool all = _homeSourceFilter == HomeSourceFilter.All;
        bool netease = _homeSourceFilter == HomeSourceFilter.Netease;
        bool qq = _homeSourceFilter == HomeSourceFilter.QQ;
        HomeFilterAllBtn.Opacity = all ? 1.0 : 0.62;
        HomeFilterNeteaseBtn.Opacity = netease ? 1.0 : 0.62;
        HomeFilterQQBtn.Opacity = qq ? 1.0 : 0.62;
        HomeFilterAllBtn.FontWeight = all ? FontWeights.SemiBold : FontWeights.Normal;
        HomeFilterNeteaseBtn.FontWeight = netease ? FontWeights.SemiBold : FontWeights.Normal;
        HomeFilterQQBtn.FontWeight = qq ? FontWeights.SemiBold : FontWeights.Normal;
    }

    private Task RefreshHomeDiscoverAsync(bool showSpinner)
    {
        HomeSourceFilterPanel.Visibility = Visibility.Visible;
        DiscoverPlaylistsScroll.Visibility = Visibility.Visible;
        DiscoverPlaylistsHeader.Visibility = Visibility.Visible;
        NewSongsHeader.Visibility = Visibility.Visible;
        DailyBannerCard.MouseLeftButtonUp -= DailyBanner_Click;
        DailyBannerCard.MouseLeftButtonUp += DailyBanner_Click;
        ViewTitleText.Text = "探索推荐";
        ViewSubtitleText.Text = "网易云与 QQ 音乐推荐歌单、新歌速递";
        return RefreshDiscoverForFilterAsync(showSpinner);
    }

    private async Task RefreshDiscoverForFilterAsync(bool showSpinner)
    {
        if (_homeSourceFilter != HomeSourceFilter.All)
        {
            if (_homeSourceFilter == HomeSourceFilter.QQ) await RefreshQQDiscoverAsync(showSpinner);
            else await RefreshNeteaseDiscoverAsync(showSpinner);
            return;
        }

        int loadingGen = showSpinner ? BeginLoading() : 0;
        try
        {
            var wyTask = FetchHomeDiscoverSnapshotAsync(MusicSource.Netease);
            var qqTask = FetchHomeDiscoverSnapshotAsync(MusicSource.QQ);
            await Task.WhenAll(wyTask, qqTask);
            var wy = wyTask.Result;
            var qq = qqTask.Result;
            var playlists = InterleaveDiscoverItems(wy?.Playlists ?? [], qq?.Playlists ?? []);
            var featured = InterleaveDiscoverItems(wy?.Featured ?? [], qq?.Featured ?? []);
            var songs = InterleaveDiscoverItems(wy?.NewSongs ?? [], qq?.NewSongs ?? []);

            _discoverPlaylists.Clear(); foreach (var p in playlists.Take(12)) _discoverPlaylists.Add(p);
            _discoverPlaylistsRow2.Clear(); foreach (var p in featured.Take(12)) _discoverPlaylistsRow2.Add(p);
            _newSongs.Clear(); foreach (var song in songs.Take(12)) _newSongs.Add(song);
            _ = LoadDailyBannerPreviewAsync();
            DiscoverRow2Section.Visibility = _discoverPlaylistsRow2.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            var tops = wy?.TopLists ?? [];
            _topLists.Clear(); foreach (var top in tops.Take(12)) _topLists.Add(top);
            TopListsSection.Visibility = _topLists.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            RetryDiscoverBtn.Visibility = _discoverPlaylists.Count == 0 && _newSongs.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            if (_topLists.Count > 0) _ = EnrichTopListCoversAsync(_topLists.ToList());
            if (RetryDiscoverBtn.Visibility == Visibility.Visible)
                DailyBannerSubText.Text = string.Join("；", new[] { wy?.Error, qq?.Error }.Where(x => !string.IsNullOrWhiteSpace(x))) is { Length: > 0 } errors
                    ? errors + "。点击重试。"
                    : "网易云与 QQ 音乐暂时没有返回推荐歌单或新歌，请检查网络后重试。";
            else if (_dailyPreviewTracks.Count == 0 && !_api.CurrentUser.IsLoggedIn && !_qq.HasCookie)
                DailyBannerSubText.Text = "登录网易云或 QQ 音乐账号以加载每日推荐。";
        }
        finally { if (loadingGen != 0) EndLoading(loadingGen); }
    }

    private async Task<DiscoverSnapshot?> FetchHomeDiscoverSnapshotAsync(MusicSource source)
    {
        try
        {
            if (source == MusicSource.QQ)
            {
                var playlistsTask = _qq.GetRecommendPlaylistsAsync(12, from: 0);
                var featuredTask = _qq.GetRecommendPlaylistsAsync(12, from: 12 + _qqDiscoverOffset);
                var songsTask = _qq.GetNewSongsAsync(12);
                await Task.WhenAll(playlistsTask, featuredTask, songsTask);
                return new DiscoverSnapshot(playlistsTask.Result, featuredTask.Result, [], songsTask.Result);
            }

            var neteasePlaylistsTask = _api.GetPersonalizedPlaylistsAsync(12);
            var neteaseFeaturedTask = _api.GetTopPlaylistsAsync(12, offset: _neteaseDiscoverOffset);
            var topListsTask = _api.GetTopListsAsync();
            var neteaseSongsTask = _api.GetPersonalizedNewSongsAsync(12);
            await Task.WhenAll(neteasePlaylistsTask, neteaseFeaturedTask, topListsTask, neteaseSongsTask);
            return new DiscoverSnapshot(
                neteasePlaylistsTask.Result,
                neteaseFeaturedTask.Result,
                topListsTask.Result,
                neteaseSongsTask.Result);
        }
        catch (Exception ex)
        {
            return new DiscoverSnapshot([], [], [], [], source == MusicSource.QQ
                ? "QQ 音乐：" + ex.Message
                : "网易云：" + ex.Message);
        }
    }

    private static List<T> InterleaveDiscoverItems<T>(IReadOnlyList<T> first, IReadOnlyList<T> second)
    {
        var merged = new List<T>(first.Count + second.Count);
        int count = Math.Max(first.Count, second.Count);
        for (int i = 0; i < count; i++)
        {
            if (i < first.Count) merged.Add(first[i]);
            if (i < second.Count) merged.Add(second[i]);
        }
        return merged;
    }

    private async Task RefreshDiscoverInBackgroundAsync(bool showSpinner)
    {
        if (_homeSourceFilter == HomeSourceFilter.QQ)
        {
            await RefreshQQDiscoverAsync(showSpinner);
            return;
        }

        if (_homeSourceFilter == HomeSourceFilter.Netease || (!_api.CurrentUser.IsLoggedIn && !_qq.HasCookie))
        {
            await RefreshNeteaseDiscoverAsync(showSpinner);
            return;
        }

        int allLoadingGen = showSpinner ? BeginLoading() : 0;
        try
        {
            var wyTask = FetchHomeDiscoverSnapshotAsync(MusicSource.Netease);
            var qqTask = FetchHomeDiscoverSnapshotAsync(MusicSource.QQ);
            await Task.WhenAll(wyTask, qqTask);
            var wy = wyTask.Result;
            var qq = qqTask.Result;
            if (wy == null && qq == null)
            {
                ShowToast("网易云与 QQ 音乐推荐均加载失败，请检查账号状态或网络后刷新");
                return;
            }
            _discoverPlaylists.Clear();
            foreach (var playlist in InterleaveDiscoverItems(wy?.Playlists ?? [], qq?.Playlists ?? []).Take(12)) _discoverPlaylists.Add(playlist);
            _discoverPlaylistsRow2.Clear();
            foreach (var playlist in InterleaveDiscoverItems(wy?.Featured ?? [], qq?.Featured ?? []).Take(12)) _discoverPlaylistsRow2.Add(playlist);
            DiscoverPlaylistsHeader.Visibility = _discoverPlaylists.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            DiscoverPlaylistsScroll.Visibility = _discoverPlaylists.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            DiscoverRow2Section.Visibility = _discoverPlaylistsRow2.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            _topLists.Clear();
            foreach (var list in (wy?.TopLists ?? []).Take(12)) _topLists.Add(list);
            TopListsSection.Visibility = _topLists.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            if (_topLists.Count > 0) _ = EnrichTopListCoversAsync(_topLists.ToList());
            _newSongs.Clear();
            foreach (var song in InterleaveDiscoverItems(wy?.NewSongs ?? [], qq?.NewSongs ?? []).Take(12)) _newSongs.Add(song);
            NewSongsHeader.Visibility = _newSongs.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            SaveStartupCache();
            if (wy == null || qq == null) ShowToast("部分推荐来源加载失败，已展示可用内容");
        }
        finally
        {
            if (allLoadingGen != 0) EndLoading(allLoadingGen);
        }
    }

    /// <summary>将官方排行榜封面替换为各榜第 1 首歌曲的高清专辑封面。</summary>
    private async Task EnrichTopListCoversAsync(List<PlaylistItem> charts)
    {
        var tasks = charts.Select(async chart =>
        {
            var firstCover = await _api.GetPlaylistFirstTrackCoverAsync(chart.Id);
            if (!string.IsNullOrEmpty(firstCover))
            {
                _ = Dispatcher.BeginInvoke(() => chart.CoverUrl = firstCover);
            }
        });
        await Task.WhenAll(tasks);
    }

    /// <summary>网易云音源的首页：个性化推荐歌单 + 精选歌单 + 排行榜 + 新歌速递。</summary>
    private async Task RefreshNeteaseDiscoverAsync(bool showSpinner)
    {
        int loadingGen = showSpinner ? BeginLoading() : 0;
        try
        {
            var snap = await FetchHomeDiscoverSnapshotAsync(MusicSource.Netease);
            _discoverPlaylists.Clear();
            foreach (var pl in (snap?.Playlists ?? []).Take(12)) _discoverPlaylists.Add(pl);
            DiscoverPlaylistsHeader.Visibility = _discoverPlaylists.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            DiscoverPlaylistsScroll.Visibility = _discoverPlaylists.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

            _discoverPlaylistsRow2.Clear();
            foreach (var pl in (snap?.Featured ?? []).Take(12)) _discoverPlaylistsRow2.Add(pl);
            DiscoverRow2Section.Visibility = _discoverPlaylistsRow2.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

            _topLists.Clear();
            foreach (var top in (snap?.TopLists ?? []).Take(12)) _topLists.Add(top);
            TopListsSection.Visibility = _topLists.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            if (_topLists.Count > 0) _ = EnrichTopListCoversAsync(_topLists.ToList());

            _newSongs.Clear();
            foreach (var song in (snap?.NewSongs ?? []).Take(12)) _newSongs.Add(song);
            NewSongsHeader.Visibility = _newSongs.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

            bool empty = _discoverPlaylists.Count == 0 && _newSongs.Count == 0;
            RetryDiscoverBtn.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
            if (empty)
                ShowToast(string.IsNullOrWhiteSpace(snap?.Error)
                    ? "网易云推荐内容暂时取不到，检查一下网络后重试"
                    : snap!.Error + "。点击重试。");
            _ = LoadDailyBannerPreviewAsync();
        }
        catch (Exception ex)
        {
            RetryDiscoverBtn.Visibility = Visibility.Visible;
            if (showSpinner) ShowToast($"加载网易云推荐失败：{ex.Message}");
        }
        finally
        {
            if (loadingGen != 0) EndLoading(loadingGen);
        }
    }

    /// <summary>QQ 音源的首页：公开推荐歌单 + 新歌速递（匿名即可用）。</summary>
    private async Task RefreshQQDiscoverAsync(bool showSpinner)
    {
        int loadingGen = showSpinner ? BeginLoading() : 0;
        try
        {
            var plTask = _qq.GetRecommendPlaylistsAsync(12, from: 0);
            var row2Task = _qq.GetRecommendPlaylistsAsync(12, from: 12 + _qqDiscoverOffset);
            var newTask = _qq.GetNewSongsAsync(5);
            await Task.WhenAll(plTask, row2Task, newTask);

            var list = plTask.Result;
            if (list.Count > 0)
            {
                _discoverPlaylists.Clear();
                foreach (var p in list.Take(12)) _discoverPlaylists.Add(p);
            }
            else _discoverPlaylists.Clear();
            DiscoverPlaylistsHeader.Visibility = _discoverPlaylists.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            DiscoverPlaylistsScroll.Visibility = _discoverPlaylists.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

            var row2 = row2Task.Result;
            if (row2.Count > 0)
            {
                _discoverPlaylistsRow2.Clear();
                foreach (var p in row2.Take(12)) _discoverPlaylistsRow2.Add(p);
                DiscoverRow2Section.Visibility = Visibility.Visible;
            }
            else
            {
                _discoverPlaylistsRow2.Clear();
                DiscoverRow2Section.Visibility = Visibility.Collapsed;
            }

            _topLists.Clear();
            TopListsSection.Visibility = Visibility.Collapsed;

            var news = newTask.Result;
            if (news.Count > 0)
            {
                _newSongs.Clear();
                foreach (var s in news.Take(12)) _newSongs.Add(s);
            }
            else _newSongs.Clear();
            NewSongsHeader.Visibility = _newSongs.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

            if (list.Count == 0 && news.Count == 0)
            {
                RetryDiscoverBtn.Visibility = Visibility.Visible;
                ShowToast("QQ 音乐推荐内容暂时取不到，检查一下网络");
            }
            else RetryDiscoverBtn.Visibility = Visibility.Collapsed;

            // 首页顶部的「每日推荐」横幅也要跟着换成 QQ 的数据
            _ = LoadDailyBannerPreviewAsync();
        }
        catch (Exception ex)
        {
            RetryDiscoverBtn.Visibility = Visibility.Visible;
            if (showSpinner) ShowToast($"加载 QQ 音乐推荐失败：{ex.Message}");
        }
        finally
        {
            if (loadingGen != 0) EndLoading(loadingGen);
        }
    }

    private async void RetryDiscoverBtn_Click(object sender, RoutedEventArgs e)
        => await RefreshHomeDiscoverAsync(showSpinner: true);

    /// <summary>点击「换一批」：按分页偏移拉取全新 12 个精选好歌单并平滑过渡呈现。</summary>
    private async void RefreshDiscoverRow2Btn_Click(object sender, RoutedEventArgs e)
    {
        if (_refreshingDiscoverRow2)
            return;
        _refreshingDiscoverRow2 = true;
        RefreshDiscoverRow2Btn.IsEnabled = false;

        try
        {
            var easeOut = new QuarticEase { EasingMode = EasingMode.EaseOut };
            DiscoverPlaylistsRow2Grid.BeginAnimation(OpacityProperty, new DoubleAnimation(1.0, 0.28, TimeSpan.FromMilliseconds(140)));

            List<PlaylistItem> nextBatch;
            if (_homeSourceFilter == HomeSourceFilter.All)
            {
                _neteaseDiscoverOffset = (_neteaseDiscoverOffset + 12) % 180;
                _qqDiscoverOffset = (_qqDiscoverOffset + 12) % 84;
                await RefreshHomeDiscoverAsync(showSpinner: false);
                nextBatch = _discoverPlaylistsRow2.ToList();
            }
            else if (_homeSourceFilter == HomeSourceFilter.QQ)
            {
                _qqDiscoverOffset = (_qqDiscoverOffset + 12) % 84;
                nextBatch = await _qq.GetRecommendPlaylistsAsync(12, from: 12 + _qqDiscoverOffset);
            }
            else
            {
                _neteaseDiscoverOffset = (_neteaseDiscoverOffset + 12) % 180;
                nextBatch = await _api.GetTopPlaylistsAsync(12, offset: _neteaseDiscoverOffset);
            }

            if (nextBatch.Count > 0)
            {
                _discoverPlaylistsRow2.Clear();
                foreach (var p in nextBatch.Take(12))
                    _discoverPlaylistsRow2.Add(p);
                DiscoverPlaylistsRow2Scroll.ScrollToHorizontalOffset(0);
                SaveStartupCache();
            }

            DiscoverPlaylistsRow2Grid.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(260)) { EasingFunction = easeOut });
            DiscoverRow2Translate.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(18.0, 0.0, TimeSpan.FromMilliseconds(260)) { EasingFunction = easeOut });
        }
        catch (Exception ex)
        {
            DiscoverPlaylistsRow2Grid.BeginAnimation(OpacityProperty, new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(160)));
            ShowToast($"刷新精选歌单失败：{ex.Message}");
        }
        finally
        {
            RefreshDiscoverRow2Btn.IsEnabled = true;
            _refreshingDiscoverRow2 = false;
        }
    }

    private void SaveStartupCache()
    {
        var curTrack = _player.CurrentTrack;
        var queue = _player.Queue;
        List<TrackItem> savedQueue = [];
        if (queue.Count > 0)
        {
            int curIdx = curTrack != null ? queue.ToList().FindIndex(t => t.Id == curTrack.Id) : 0;
            if (curIdx < 0) curIdx = 0;
            int start = Math.Max(0, curIdx - 15);
            savedQueue = queue.Skip(start).Take(50).ToList();
        }

        LocalCacheService.Save(new StartupCacheData
        {
            User = _api.CurrentUser,
            UserPlaylists = _userPlaylists.ToList(),
            DiscoverPlaylists = _discoverPlaylists.Concat(_discoverPlaylistsRow2).ToList(),
            TopLists = _topLists.ToList(),
            NewSongs = _newSongs.ToList(),
            LikedSongIds = _likedSongIds.ToList(),
            LastPlayedTrack = curTrack,
            LastQueue = savedQueue,
            LastQueueSourceName = _queueSourceName
        });
    }

    /// <summary>启动时将上次听到的歌曲恢复到播控栏与播放队列（仅展示与预备，不自动出声）。</summary>
    private void RestoreLastPlayedTrack(StartupCacheData? cached)
    {
        if (_player.CurrentTrack != null)
            return;

        TrackItem? lastTrack = cached?.LastPlayedTrack;
        if (lastTrack == null || string.IsNullOrWhiteSpace(lastTrack.LXSourceId))
            lastTrack = _recentTracks.FirstOrDefault(track => !string.IsNullOrWhiteSpace(track.LXSourceId));
        if (lastTrack == null)
            return;

        var restoredQueue = cached?.LastQueue is { Count: > 0 } q
            ? q.Where(track => !string.IsNullOrWhiteSpace(track.LXSourceId)).ToList()
            : _recentTracks.Where(track => !string.IsNullOrWhiteSpace(track.LXSourceId)).Take(50).ToList();

        if (!restoredQueue.Any(t => t.CatalogTrackKey == lastTrack.CatalogTrackKey))
            restoredQueue.Insert(0, lastTrack);

        SyncLikedFlags(restoredQueue);
        _queueSourceName = !string.IsNullOrWhiteSpace(cached?.LastQueueSourceName)
            ? cached.LastQueueSourceName
            : (_recentTracks.Count > 0 ? "最近播放" : string.Empty);
        _player.SetQueueAndSelect(restoredQueue, lastTrack);
        OnTrackChanged(lastTrack);
        if (_settings.LastPositionTrackKey == lastTrack.CatalogTrackKey
            && _settings.LastPositionSeconds > 5
            && (lastTrack.DurationMs <= 0 || _settings.LastPositionSeconds < lastTrack.DurationMs / 1000.0 - 10))
        {
            var resumePos = TimeSpan.FromSeconds(_settings.LastPositionSeconds);
            _pendingResume = (lastTrack.CatalogTrackKey, resumePos);
            CurrentTimeText.Text = FormatTime(resumePos);
            if (lastTrack.DurationMs > 0)
                UpdateProgressBarVisuals(resumePos.TotalSeconds / (lastTrack.DurationMs / 1000.0));
        }

        if (lastTrack.DurationMs > 0)
        {
            var durText = FormatTime(TimeSpan.FromMilliseconds(lastTrack.DurationMs));
            BigTotalTimeText.Text = durText;
            _lastTotalTimeText = durText;
        }

        _ = LoadArtworkAndAmbientAsync(lastTrack, CancellationToken.None);
        _ = LoadLyricsAsync(lastTrack, CancellationToken.None);
    }

    private void RenderUserHeader(UserProfile user)
    {
        UserNameText.Text = user.Nickname;
        UserSubText.Text = user.VipType > 0 ? "黑胶 VIP · 已登录" : "已登录网易云音乐";
        LogoutBtn.Visibility = Visibility.Visible;
        AvatarPlaceholder.Visibility = Visibility.Collapsed;
        UpdateDiscoverGreeting(user.Nickname);
        UpdateSourceVisuals();
    }

    private async Task LoadUserAvatarAsync(string avatarUrl)
    {
        var avatar = await _imageCache.GetImageAsync(avatarUrl, 96);
        if (avatar != null)
        {
            UserAvatarBrush.ImageSource = avatar;
        }
    }

    #region User Account & Navigation

    private async Task ApplyUserProfileAsync(UserProfile user)
    {
        if (user.IsLoggedIn)
        {
            RenderUserHeader(user);
            var avatarTask = LoadUserAvatarAsync(user.AvatarUrl);
            var likedTask = _api.GetLikedSongIdsAsync(user.UserId);
            // Keep both logged-in catalogs visible regardless of which account panel is selected.
            await LoadNeteasePlaylistsAsync(user.UserId);

            _likedSongIds = await likedTask;
            _neteaseLikedIdsLoaded = true;
            SyncLikedFlags(_allTracksInView);
            await avatarTask;
        }
        else
        {
            _neteasePlaylistLoadGeneration++;
            UserNameText.Text = "未登录";
            UserSubText.Text = "点击扫码登录网易云";
            LogoutBtn.Visibility = Visibility.Collapsed;
            AvatarPlaceholder.Visibility = Visibility.Visible;
            UserAvatarBrush.ImageSource = null;
            RemovePlaylistsFromSource(MusicSource.Netease);
            _collectedAlbums.Clear();
            SyncSidebarPlaylistGroups();
            SyncSidebarAlbumGroup();
            _likedSongIds.Clear();
            SyncLikedFlags(_allTracksInView);
            UpdateDiscoverGreeting(null);
        }
        _dailyCacheDate = null;
        _ = LoadDailyBannerPreviewAsync(refresh: true);
    }

    private async Task LoadNeteasePlaylistsAsync(long userId)
    {
        int requestGeneration = ++_neteasePlaylistLoadGeneration;
        try
        {
            var playlists = await _api.GetUserPlaylistsAsync(userId);
            // A concurrent logout/account switch must not resurrect a stale account directory.
            if (requestGeneration != _neteasePlaylistLoadGeneration || !_api.CurrentUser.IsLoggedIn || _api.CurrentUser.UserId != userId)
                return;
            RemovePlaylistsFromSource(MusicSource.Netease);
            foreach (var playlist in playlists)
            {
                playlist.Source = MusicSource.Netease;
                _userPlaylists.Add(playlist);
            }
            SyncSidebarPlaylistGroups();
            SaveStartupCache();
        }
        catch (Exception ex)
        {
            ShowToast($"读取网易云歌单失败：{ex.Message}");
        }
    }

    private int _neteasePlaylistLoadGeneration;

    private void RemovePlaylistsFromSource(MusicSource source)
    {
        foreach (var playlist in _userPlaylists.Where(p => p.Source == source).ToList())
            _userPlaylists.Remove(playlist);
    }

    private async Task LoadDailyBannerPreviewAsync(bool refresh = false)
    {
        var date = DailyRecommendationService.RecommendationDate(DateTime.Now);
        if (!refresh && _dailyCacheDate == date) return;
        bool wyLogged = _api.CurrentUser.IsLoggedIn, txLogged = _qq.HasCookie;
        if (!wyLogged && !txLogged)
        {
            _dailyPreviewTracks = []; _dailyCacheDate = date;
            _dailyRecommendationError = string.Empty;
            DailyBannerSubText.Text = "登录网易云或 QQ 音乐，获取专属每日推荐";
            DailyPreview1.Text = "融合网易云与 QQ 音乐推荐"; DailyPreview2.Text = "每天 6:00 更新，可一键播放"; DailyPreview3.Text = "账号也用于收藏同步与播放上报";
            DailyCoverFront.Source = DailyCoverBack.Source = null;
            return;
        }
        var tasks = new List<Task<(string Source, List<TrackItem> Tracks, string? Error)>>();
        if (wyLogged) tasks.Add(Fetch("网易云", async () => await _api.GetDailyRecommendSongsAsync()));
        if (txLogged) tasks.Add(Fetch("QQ 音乐", async () => await _qq.GetDailyRecommendAsync()));
        var batches = await Task.WhenAll(tasks);
        var wy = batches.FirstOrDefault(x => x.Source == "网易云").Tracks ?? [];
        var tx = batches.FirstOrDefault(x => x.Source == "QQ 音乐").Tracks ?? [];
        foreach (var t in wy) { t.LXSourceId = "wy"; t.LXTrackId = t.Id.ToString(); t.NeteaseIdForFavorite = t.Id; }
        foreach (var t in tx) { t.LXSourceId = "tx"; t.LXTrackId = t.ExternalId; }
        _dailyPreviewTracks = DailyRecommendationService.Merge(wy, tx);
        _dailyCacheDate = date;
        _dailySourceSummary = $"网易云 {wy.Count} 首 · QQ 音乐 {tx.Count} 首";
        _dailyRecommendationError = string.Join("；", batches.Where(x => x.Error != null).Select(x => x.Error));
        if (_dailyPreviewTracks.Count == 0)
        {
            DailyBannerSubText.Text = string.IsNullOrWhiteSpace(_dailyRecommendationError) ? "今日推荐暂时为空" : _dailyRecommendationError;
            DailyPreview1.Text = "推荐内容暂时无法载入";
            DailyPreview2.Text = "点击刷新重试，或检查账号登录状态";
            DailyPreview3.Text = "搜索与播放仍可使用洛雪曲库";
            DailyCoverFront.Source = DailyCoverBack.Source = null;
            return;
        }
        DailyBannerSubText.Text = string.IsNullOrWhiteSpace(_dailyRecommendationError) ? _dailySourceSummary : _dailySourceSummary + " · " + _dailyRecommendationError;
        DailyPreview1.Text = "01  " + _dailyPreviewTracks[0].Name + " · " + _dailyPreviewTracks[0].Artists;
        DailyPreview2.Text = _dailyPreviewTracks.Count > 1 ? "02  " + _dailyPreviewTracks[1].Name + " · " + _dailyPreviewTracks[1].Artists : "02  更多推荐歌曲";
        DailyPreview3.Text = _dailyPreviewTracks.Count > 2 ? "03  " + _dailyPreviewTracks[2].Name + " · " + _dailyPreviewTracks[2].Artists : "03  点击查看推荐列表";
        _ = LoadDailyCoversAsync();
        var failed = batches.Where(x => x.Error != null).Select(x => x.Error).ToArray();
        if (failed.Length > 0) ShowToast("部分推荐来源失败：" + string.Join("；", failed));

        static async Task<(string Source, List<TrackItem> Tracks, string? Error)> Fetch(string source, Func<Task<List<TrackItem>>> call)
        { try { return (source, await call(), null); } catch (Exception ex) { return (source, [], source + "推荐失败：" + ex.Message); } }
    }

    private async Task LoadDailyCoversAsync()
    {
        if (_dailyPreviewTracks.Count == 0) return;
        DailyCoverFront.Source = await _imageCache.GetImageAsync(_dailyPreviewTracks[0].CoverUrl, 180);
        DailyCoverBack.Source = _dailyPreviewTracks.Count > 1 ? await _imageCache.GetImageAsync(_dailyPreviewTracks[1].CoverUrl, 180) : null;
    }

    private async void UserCard_Click(object sender, MouseButtonEventArgs e)
    {
        if (!_isSidebarDrawerOpen)
        {
            SetSidebarDrawerOpen(true);
            e.Handled = true;
            return;
        }

        await OpenAccountActionAsync();
    }

    private async void AvatarButton_Click(object sender, RoutedEventArgs e)
    {
        // 收起成 52px 轨道时，卡片只露出头像：点头像 = 把侧栏拉出来，
        // 展开后才能看到音源切换图标和退出登录。
        if (!_isSidebarDrawerOpen)
        {
            SetSidebarDrawerOpen(true);
            return;
        }

        await OpenAccountActionAsync();
    }

    private async Task OpenAccountActionAsync()
    {
        if (_activeSource == MusicSource.QQ)
        {
            if (_qq.HasCookie)
            {
                ShowToast("QQ 音乐已登录");
                return;
            }

            await EnsureQQLoginAsync();
            return;
        }

        await PromptNeteaseLoginAsync();
    }

    /// <summary>
    /// 网易云登录提示：已登录直接返回，否则弹应用内扫码面板并刷新账号信息。
    /// 以前这里靠 UserCard_Click(this, null!) 硬调事件处理器，e 为 null 时会 NRE。
    /// </summary>
    private async Task PromptNeteaseLoginAsync()
    {
        if (_api.CurrentUser.IsLoggedIn)
            return;

        if (!await ShowLoginOverlayAsync(MusicSource.Netease))
            return;

        await ApplyUserProfileAsync(_api.CurrentUser);
        SaveStartupCache();
        ShowToast($"欢迎回来，{_api.CurrentUser.Nickname}");
    }

    private async void LogoutBtn_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;

        if (_activeSource == MusicSource.QQ)
        {
            _qqPlaylistLoadGeneration++;
            _qqLikedIdsLoaded = false;
            _qqLikedExternalIds.Clear();
            _qq.ClearCookie();
            QQCookieStatusText.Text = "QQ 音乐：尚未配置 Cookie";
            await RefreshAccountPanelAsync();
            ShowToast("已退出 QQ 音乐");
            return;
        }

        _api.Logout();
        _neteaseLikedIdsLoaded = false;
        _likedSongIds.Clear();
        await ApplyUserProfileAsync(_api.CurrentUser);
        SaveStartupCache();
        ShowToast("已退出登录");
    }

    private void PushNavAction(Func<Task> action)
    {
        if (!_isNavigatingBack && _currentNavAction != null)
        {
            _navHistory.Push(_currentNavAction);
            if (_navHistory.Count > 25)
            {
                // Keep history bounded
                var keep = _navHistory.Take(20).Reverse().ToList();
                _navHistory.Clear();
                foreach (var item in keep) _navHistory.Push(item);
            }
        }
        _currentNavAction = action;
        UpdateBackButtonState();
    }

    private void UpdateBackButtonState()
    {
        bool canBack = _navHistory.Count > 0;
        BackNavBtn.IsEnabled = canBack;
        BackNavBtn.Opacity = canBack ? 1.0 : 0.35;
        CompactBackBtn.IsEnabled = canBack;
        CompactBackBtn.Opacity = canBack ? 1.0 : 0.35;
    }

    private async void BackNavBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_navHistory.Count == 0) return;
        var prev = _navHistory.Pop();
        _isNavigatingBack = true;
        try
        {
            await prev();
        }
        catch (Exception ex)
        {
            ShowToast($"返回失败：{ex.Message}");
        }
        finally
        {
            _isNavigatingBack = false;
            UpdateBackButtonState();
        }
    }

    private void BrandHome_Click(object sender, MouseButtonEventArgs e)
    {
        NavDiscover_Click(this, new RoutedEventArgs());
    }

    private void RailSearchBtn_Click(object sender, RoutedEventArgs e)
    {
        SetSidebarDrawerOpen(true);
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            SearchBox.Focus();
            SearchBox.SelectAll();
        });
    }

    private void SidebarToggleBtn_Click(object sender, RoutedEventArgs e)
    {
        SetSidebarDrawerOpen(!_isSidebarDrawerOpen);
    }

    /// <summary>左侧导航的选中态：当前页面所在的条目亮起左侧竖条并加粗，其余保持常态。</summary>
    private void UpdateNavIndicators()
    {
        if (NavDiscoverIndicator == null) return;

        // 沉浸歌词层是覆盖态：打开时高亮“歌曲漫游”，关闭后回到当前视图。
        bool roam = _isLyricsViewOpen;
        bool discover = !roam && _activeViewKey == "discover";
        bool daily = false;
        bool stats = !roam && _activeViewKey == "listening_stats";

        SetNavActive(NavDiscoverIndicator, NavDiscoverText, discover);
        SetNavActive(NavDailyIndicator, NavDailyText, daily);
        SetNavActive(NavRoamIndicator, NavRoamText, roam);
        SetNavActive(NavStatsIndicator, NavStatsText, stats);
        SetNavActive(NavFavoritesIndicator, NavFavoritesText, !roam && _activeViewKey == "personal_favorites");
    }

    private static void SetNavActive(Border? indicator, TextBlock? label, bool active)
    {
        if (indicator != null)
            indicator.BeginAnimation(OpacityProperty, new DoubleAnimation(active ? 1 : 0, TimeSpan.FromMilliseconds(160)));
        if (label != null)
            label.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
    }

    private void SidebarDrawerBackdrop_MouseDown(object sender, MouseButtonEventArgs e)
    {
        SetSidebarDrawerOpen(false);
    }

    private void SetSidebarDrawerOpen(bool open)
    {
        // 侧边栏已升级为常驻悬浮圆角玻璃岛（iPadOS 26 / Apple Music 风格），无需再收起为窄轨
        _isSidebarDrawerOpen = true;
        if (!open)
            SearchSuggestPopup.IsOpen = false;
    }

    private async Task LoadDiscoverAsync()
    {
        SetSidebarDrawerOpen(false);
        PushNavAction(LoadDiscoverAsync);

        // 首页也是一个“视图”，必须声明自己的 key：否则返回首页后，
        // 仍在飞行中的歌单/歌手请求会通过 _activeViewKey 校验把首页的曲目集覆盖掉。
        _activeViewKey = "discover";
        UpdateNavIndicators();
        _currentSourcePlaylistId = 0;

        ViewTitleText.Text = "音乐首页";
        ViewSubtitleText.Text = _homeSourceFilter switch
        {
            HomeSourceFilter.Netease => "网易云音乐为你精选",
            HomeSourceFilter.QQ => "QQ 音乐为你精选",
            _ => "汇集网易云与 QQ 音乐推荐"
        };

        DiscoverView.Visibility = Visibility.Visible;
        ArtistProfileView.Visibility = Visibility.Collapsed;
        ReleaseHiddenArtistVisuals();
        ListeningStatsView.Visibility = Visibility.Collapsed;
        TrackListView.Visibility = Visibility.Collapsed;
        TrackHeaderPanel.Visibility = Visibility.Collapsed;
        HeroActionRow.Visibility = Visibility.Collapsed;
        HeroCoverBorder.Visibility = Visibility.Collapsed;
        AnimateContentSwitch();

        if (_discoverPlaylists.Count > 0 || _newSongs.Count > 0)
            return;

        await RefreshHomeDiscoverAsync(showSpinner: _discoverPlaylists.Count == 0);
    }

    private void DailyBanner_Click(object sender, MouseButtonEventArgs e)
    {
        _ = OpenDailyRecommendAsync();
    }

    private async void DailyBannerPlay_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (_dailyPreviewTracks.Count == 0) await LoadDailyBannerPreviewAsync();
        if (_dailyPreviewTracks.Count == 0) { ShowToast("请先登录网易云或 QQ 音乐获取每日推荐"); return; }
        _isRoamingMode = false; _queueSourceName = "每日推荐"; _player.SetQueueAndSelect(_dailyPreviewTracks, _dailyPreviewTracks[0]);
        await PlayTrackAsync(_dailyPreviewTracks[0]);
    }

    private async void DailyRecommendRefresh_Click(object sender, RoutedEventArgs e)
    {
        _dailyCacheDate = null;
        await LoadDailyBannerPreviewAsync(refresh: true);
        if (_activeViewKey == "daily_recommend" && _dailyPreviewTracks.Count > 0)
        {
            ShowTrackView("每日推荐", $"{_dailySourceSummary} · 共 {_dailyPreviewTracks.Count} 首");
            ReplaceCurrentTracks(_dailyPreviewTracks, animateReveal: true);
        }
    }

    private async void NewSongCard_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is TrackItem track)
        {
            _isRoamingMode = false;
            _queueSourceName = track.Source == MusicSource.QQ ? "QQ 音乐新歌速递" : "网易云新歌速递";
            // Play queue identity is source-local; keep a mixed homepage card click within its own platform.
            var sourceSongs = _newSongs.Where(song => song.Source == track.Source).ToList();
            _player.SetQueueAndSelect(sourceSongs, track);
            await PlayTrackAsync(track);
        }
    }

    /// <summary>主页 / 每日推荐 / 漫游 现在两个音源都有；只有网易云歌单类内容需要切回网易云。</summary>
    private bool RequireNeteaseSource()
    {
        if (_activeSource == MusicSource.Netease)
            return true;

        ShowToast("这是网易云专属内容，先在左侧切回网易云音源");
        return false;
    }

    private async void NavDiscover_Click(object sender, RoutedEventArgs e)
    {
        HideWorkspace();
        UserPlaylistsList.SelectedItem = null;
        await LoadDiscoverAsync();
    }

    private async void NavDaily_Click(object sender, RoutedEventArgs e)
    {
        await OpenDailyRecommendAsync();
    }

    private async void NavRoam_Click(object sender, RoutedEventArgs e)
    {
        SetSidebarDrawerOpen(false);
        UserPlaylistsList.SelectedItem = null;

        // If already in roaming mode with an active track, jump straight back to its lyrics view
        if (_isRoamingMode && _player.CurrentTrack != null)
        {
            OpenLyricsView_Click(this, new RoutedEventArgs());
            return;
        }

        _isRoamingMode = true;
        ShowToast("正在开启私人漫游...");

        try
        {
            var tracks = await _api.GetPersonalFmAsync();
            if (tracks.Count == 0)
            {
                _isRoamingMode = false;
                ShowToast("暂时无法获取漫游歌曲，请检查网络或网易云登录状态");
                return;
            }

            SyncLikedFlags(tracks);
            _player.Mode = PlayMode.Sequential;
            _queueSourceName = "歌曲漫游";
            _player.SetQueueAndSelect(tracks, tracks[0]);

            // Open immersive lyrics view immediately and start playing!
            OpenLyricsView_Click(this, new RoutedEventArgs());
            await PlayTrackAsync(tracks[0]);

            // Pre-fetch one extra batch in background for endless seamless roaming
            _ = FetchMoreRoamTracksIfNeededAsync();
        }
        catch (Exception ex)
        {
            ShowToast($"开启漫游失败：{ex.Message}");
        }
    }

    private async void NavPersonalFavorites_Click(object sender, RoutedEventArgs e)
    {
        SetSidebarDrawerOpen(false);
        _isRoamingMode = false;
        UserPlaylistsList.SelectedItem = null;
        _activeViewKey = "personal_favorites";
        UpdateNavIndicators();
        if (!_personalFavoritesLoaded)
        {
            _personalFavorites.Clear();
            _personalFavorites.AddRange(PersonalFavoriteService.LoadCache());
        }
        ShowPersonalFavoritesView("正在后台刷新收藏…");
        await RefreshPersonalFavoritesAsync();
    }

    private void ShowPersonalFavoritesView(string subtitle)
    {
        var tracks = _personalFavorites.Select(f =>
        {
            f.Track.IsLiked = true;
            if (!f.Track.Album.Contains("· 网易") && !f.Track.Album.Contains("· QQ"))
                f.Track.Album = string.IsNullOrWhiteSpace(f.Track.Album) ? f.Sources : $"{f.Track.Album} · {f.Sources}";
            return f.Track;
        }).ToList();
        ShowTrackView("个人收藏", subtitle, tracks.FirstOrDefault()?.CoverUrl);
        ReplaceCurrentTracks(tracks);
    }

    private async void RefreshPersonalFavorites_Click(object sender, RoutedEventArgs e) => await RefreshPersonalFavoritesAsync();

    private async Task RefreshPersonalFavoritesAsync()
    {
        try
        {
            var wyTask = _api.CurrentUser.IsLoggedIn ? LoadNeteaseFavoriteTracksAsync() : Task.FromResult(new List<TrackItem>());
            var txTask = _qq.HasCookie ? _qq.GetPlaylistSongsAsync("liked") : Task.FromResult(new List<TrackItem>());
            await Task.WhenAll(wyTask, txTask);
            _personalFavorites.Clear();
            _personalFavorites.AddRange(PersonalFavoriteService.Merge(wyTask.Result, txTask.Result));
            PersonalFavoriteService.SaveCache(_personalFavorites);
            _personalFavoritesLoaded = true;
            foreach (var favorite in _personalFavorites) favorite.Track.IsLiked = true;
            ShowPersonalFavoritesView($"共 {_personalFavorites.Count} 首歌曲 · 网易 / QQ / 双平台");
            SyncLikedFlags(_allTracksInView);
        }
        catch (Exception ex) { ViewSubtitleText.Text = $"收藏加载失败：{ex.Message}"; }
    }

    private async Task<List<TrackItem>> LoadNeteaseFavoriteTracksAsync()
    {
        var ids = await _api.GetLikedSongIdsAsync(_api.CurrentUser.UserId);
        var tracks = await _api.GetSongsByIdsAsync(ids);
        foreach (var track in tracks) { track.LXSourceId = "wy"; track.LXTrackId = track.Id.ToString(); track.NeteaseIdForFavorite = track.Id; }
        return tracks;
    }

    private async void RemovePersonalFavorite_Click(object sender, RoutedEventArgs e)
    {
        if (WorkspaceList.SelectedItem is not PersonalFavorite selected) { ShowToast("请先选择一首收藏歌曲"); return; }
        var track = selected.Track;
        bool changed = false;
        try
        {
            if (track.Source == MusicSource.Netease && _api.CurrentUser.IsLoggedIn && track.Id > 0)
            {
                changed |= await _api.ToggleLikeSongAsync(track.Id, false);
                _likedSongIds.Remove(track.Id);
                if (_qq.HasCookie)
                {
                    var counterpart = await FindCrossPlatformTrackMatchAsync(track, MusicSource.QQ);
                    if (counterpart != null) { changed |= await _qq.SetSongLikedAsync(-counterpart.Id, 0, false); _qqLikedExternalIds.Remove(counterpart.ExternalId); }
                }
            }
            else if (track.Source == MusicSource.QQ && _qq.HasCookie)
            {
                changed |= await _qq.SetSongLikedAsync(-track.Id, 0, false);
                _qqLikedExternalIds.Remove(track.ExternalId);
                if (_api.CurrentUser.IsLoggedIn)
                {
                    var counterpart = await FindCrossPlatformTrackMatchAsync(track, MusicSource.Netease);
                    if (counterpart != null) { changed |= await _api.ToggleLikeSongAsync(counterpart.Id, false); _likedSongIds.Remove(counterpart.Id); }
                }
            }
            else if (!string.IsNullOrWhiteSpace(track.LXSourceId)) changed = await SetLxTrackFavoriteAsync(track, false);
        }
        catch (Exception ex) { DiagnosticLogger.Info("PersonalFavorites", $"Favorite removal failed: {ex.GetType().Name}"); }
        if (!changed) { ShowToast("未找到可靠的双平台匹配或取消收藏失败"); return; }
        _ = LoadQQLibraryAsync(quiet: true);
        await RefreshPersonalFavoritesAsync();
    }

    private async void WorkspacePlay_Click(object sender, RoutedEventArgs e)
    {
        if (WorkspaceList.SelectedItem is not PersonalFavorite favorite) { ShowToast("请先选择一首歌曲"); return; }
        var track = favorite.Track;
        _player.SetQueueAndSelect([track], track);
        await PlayTrackAsync(track);
    }

    private async Task FetchMoreRoamTracksIfNeededAsync()
    {
        if (!_isRoamingMode || _isFetchingRoamBatch || _player.RemainingCount > 2)
            return;

        _isFetchingRoamBatch = true;
        try
        {
            var more = await GetMoreRoamTracksAsync();
            if (more.Count > 0)
            {
                SyncLikedFlags(more);
                _player.AppendToQueue(more);
            }
        }
        catch { }
        finally
        {
            _isFetchingRoamBatch = false;
        }
    }

    /// <summary>按当前音源取下一批漫游歌曲。</summary>
    private async Task<List<TrackItem>> GetMoreRoamTracksAsync()
    {
        return await _api.GetPersonalFmAsync();
    }

    private Task StartQQRoamAsync()
    {
        _isRoamingMode = false;
        ShowToast("漫游暂未接入洛雪目录；请用搜索选择洛雪曲库播放");
        return Task.CompletedTask;
    }

    private async Task OpenDailyRecommendAsync()
    {
        HideWorkspace();
        await LoadDailyBannerPreviewAsync();
        SetSidebarDrawerOpen(false);
        if (_dailyPreviewTracks.Count == 0) { ShowToast("请登录网易云或 QQ 音乐获取每日推荐"); return; }
        _activeViewKey = "daily_recommend";
        _isRoamingMode = false;
        ShowTrackView("每日推荐", $"{_dailySourceSummary} · 共 {_dailyPreviewTracks.Count} 首");
        ReplaceCurrentTracks(_dailyPreviewTracks, animateReveal: true);
        DailyBannerSubText.Text = _dailySourceSummary;
    }

    private Task OpenQQDailyRecommendAsync() => OpenDailyRecommendAsync();

    private async void NavStats_Click(object sender, RoutedEventArgs e) => await OpenListeningStatsAsync();

    /// <summary>最近播放：0ms 秒开本地持久化的最近播放记录，复用完整歌曲列表（含搜索、播放全部、红心与动态播放高亮）。</summary>
    private Task OpenListeningStatsAsync()
    {
        HideWorkspace();
        SetSidebarDrawerOpen(false);
        UserPlaylistsList.SelectedItem = null;
        PushNavAction(OpenListeningStatsAsync);
        _activeViewKey = "listening_stats";
        _currentSourcePlaylistId = 0;

        var list = _recentTracks.ToList();
        ShowTrackView("最近播放", list.Count > 0 ? $"最近播放过 {list.Count} 首歌曲" : "播放任意歌曲后，这里会自动记录你的最近播放");
        ReplaceCurrentTracks(list);
        UpdateNavIndicators();
        return Task.CompletedTask;
    }

    private void LoadRecentTracksFromDisk()
    {
        try
        {
            if (!File.Exists(RecentTracksPath)) return;
            var json = File.ReadAllText(RecentTracksPath);
            var list = System.Text.Json.JsonSerializer.Deserialize<List<TrackItem>>(json);
            if (list != null)
                _recentTracks = list.Where(track => !string.IsNullOrWhiteSpace(track.LXSourceId)).ToList();
        }
        catch { }
    }

    private void RecordRecentTrack(TrackItem track)
    {
        try
        {
            _recentTracks.RemoveAll(t => t.Id == track.Id && t.Source == track.Source);
            _recentTracks.Insert(0, track);
            if (_recentTracks.Count > 100)
                _recentTracks.RemoveRange(100, _recentTracks.Count - 100);

            if (_activeViewKey == "listening_stats")
            {
                ReplaceCurrentTracks(_recentTracks.ToList());
                ViewSubtitleText.Text = $"最近播放过 {_recentTracks.Count} 首歌曲";
            }

            var snapshot = _recentTracks.ToList();
            _ = Task.Run(() =>
            {
                try
                {
                    var dir = Path.GetDirectoryName(RecentTracksPath);
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                    File.WriteAllText(RecentTracksPath, System.Text.Json.JsonSerializer.Serialize(snapshot));
                }
                catch { }
            });
        }
        catch { }
    }

    private async Task<List<TrackItem>?> GetCachedTracksAsync(string cacheKey)
    {
        if (_playlistMemoryCache.TryGetValue(cacheKey, out var mem))
            return mem;
        var disk = await Task.Run(() => LocalCacheService.LoadPlaylistTracks(cacheKey));
        if (disk != null)
            CachePlaylistInMemory(cacheKey, disk);
        return disk;
    }

    private async void UserPlaylistsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (UserPlaylistsList.SelectedItem is not PlaylistItem pl)
            return;
        await OpenPlaylistAsync(pl);
    }

    private async void DiscoverCard_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is PlaylistItem pl)
        {
            await OpenPlaylistAsync(pl);
        }
    }

    /// <summary>首页通透歌单封面悬停选中特效：平滑微浮 + 1.04x 轻缩放 + 毛玻璃播放按钮与光晕边框淡入（独立实例变换，绝不触发冻结异常）。</summary>
    private void CoverCard_MouseEnter(object sender, MouseEventArgs e)
    {
        if (sender is not Panel root) return;
        AnimateCoverCardHover(root, hovered: true);
    }

    private void CoverCard_MouseLeave(object sender, MouseEventArgs e)
    {
        if (sender is not Panel root) return;
        AnimateCoverCardHover(root, hovered: false);
    }

    private static void AnimateCoverCardHover(Panel root, bool hovered)
    {
        if (root.Children.Count == 0 || root.Children[0] is not Grid coverStage)
            return;

        // DataTemplate 内声明的 Transform 会被 WPF 自动 Freeze；在 C# 首次悬停时按需创建可变 TransformGroup，彻底杜绝冻结异常！
        if (coverStage.RenderTransform is not TransformGroup tg || tg.IsFrozen || tg.Children.Count < 2 ||
            tg.Children[0] is not ScaleTransform st || st.IsFrozen ||
            tg.Children[1] is not TranslateTransform tt || tt.IsFrozen)
        {
            st = new ScaleTransform(1.0, 1.0);
            tt = new TranslateTransform(0.0, 0.0);
            tg = new TransformGroup();
            tg.Children.Add(st);
            tg.Children.Add(tt);
            coverStage.RenderTransform = tg;
        }

        var dur = TimeSpan.FromMilliseconds(hovered ? 260 : 220);
        double s = hovered ? 1.04 : 1.0;
        st.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(s, dur) { EasingFunction = SharedEaseOutQuart });
        st.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(s, dur) { EasingFunction = SharedEaseOutQuart });
        tt.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(hovered ? -5.0 : 0.0, dur) { EasingFunction = SharedEaseOutQuart });

        if (coverStage.FindName("CoverHoverOverlay") is Border overlay)
        {
            overlay.BeginAnimation(OpacityProperty,
                new DoubleAnimation(hovered ? 1.0 : 0.0, TimeSpan.FromMilliseconds(hovered ? 180 : 160)) { EasingFunction = SharedEaseOutCubic });
        }
    }

    private int _playlistOpenGen;

    private static string GetPlaylistCacheKey(PlaylistItem playlist)
    {
        if (playlist.Source == MusicSource.QQ)
        {
            string qqId = string.IsNullOrWhiteSpace(playlist.ExternalId)
                ? playlist.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)
                : playlist.ExternalId;
            return $"qq_pl_{playlist.ExternalKind}_{qqId}";
        }

        return $"netease_pl_{playlist.Id}";
    }

    private async Task OpenPlaylistAsync(PlaylistItem pl)
    {
        HideWorkspace();
        SetSidebarDrawerOpen(false);
        PushNavAction(() => OpenPlaylistAsync(pl));
        var cacheKey = GetPlaylistCacheKey(pl);
        int myGen = ++_playlistOpenGen;
        _activeViewKey = cacheKey;
        UpdateNavIndicators();
        _currentSourcePlaylistId = pl.Id;
        ShowTrackView(pl.Name, $"共 {pl.TrackCount} 首歌曲", pl.CoverUrl);

        var cached = await GetCachedTracksAsync(cacheKey);
        // 快速连点多个歌单时，已过期的旧任务立即丢弃，绝不把旧歌单刷进 TracksListBox
        if (myGen != _playlistOpenGen || _activeViewKey != cacheKey)
            return;

        bool hasCache = cached is { Count: > 0 };
        int loadingGen = 0;
        if (hasCache)
        {
            // Instant 0ms switch with smooth upward reveal!
            ReplaceCurrentTracks(cached!, animateReveal: true);
            pl.TrackCount = cached!.Count;
            ViewSubtitleText.Text = $"共 {cached!.Count} 首歌曲";
            SyncQqPlaylistCoverFromTracks(pl, cached!, cacheKey);

            // 有缓存时延迟 220ms 再发起后台网络校验：快速连续翻看多个歌单时跳过中间歌单的无效网络与磁盘开销
            await Task.Delay(220);
            if (myGen != _playlistOpenGen || _activeViewKey != cacheKey)
                return;
        }
        else
        {
            BeginTrackListSkeleton();
            loadingGen = BeginLoading();
        }
        try
        {
            var tracks = pl.Source == MusicSource.QQ
                ? await _qq.GetPlaylistSongsAsync(pl.ExternalId, pl.ExternalKind)
                : await _api.GetPlaylistTracksAsync(pl.Id);
            if (myGen != _playlistOpenGen || _activeViewKey != cacheKey)
                return;

            bool changed = !hasCache || tracks.Count != cached!.Count ||
                           (tracks.Count > 0 && cached.Count > 0 && tracks[0].Id != cached[0].Id);

            if (pl.TrackCount != tracks.Count)
            {
                pl.TrackCount = tracks.Count;
                SaveStartupCache();
            }

            CachePlaylistInMemory(cacheKey, tracks);
            _ = Task.Run(() => LocalCacheService.SavePlaylistTracks(cacheKey, tracks));
            SyncQqPlaylistCoverFromTracks(pl, tracks, cacheKey);

            if (changed)
            {
                ReplaceCurrentTracks(tracks, animateReveal: !hasCache);
                ViewSubtitleText.Text = $"共 {tracks.Count} 首歌曲";
            }
            else if (!hasCache)
            {
                EndTrackListSkeleton(animateReveal: false);
            }
        }
        catch (Exception ex)
        {
            if (!hasCache && myGen == _playlistOpenGen && _activeViewKey == cacheKey)
            {
                EndTrackListSkeleton(animateReveal: false);
                ShowToast($"加载歌单失败：{ex.Message}");
            }
        }
        finally
        {
            if (loadingGen != 0) EndLoading(loadingGen);
        }
    }

    private async void SingleArtist_Click(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (sender is FrameworkElement fe && fe.Tag is ArtistRef artist)
        {
            if (artist.ExternalId.StartsWith("lx:", StringComparison.Ordinal))
            {
                ShowToast("当前洛雪曲库未提供歌手主页");
                return;
            }
            if (!string.IsNullOrEmpty(artist.ExternalId))
                await OpenQQArtistProfileAsync(artist.ExternalId, artist.Name);
            else
                await OpenArtistProfileByIdAsync(artist.Id, artist.Name);
        }
    }

    private async void ImmersiveSingleArtist_Click(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (sender is FrameworkElement fe && fe.Tag is ArtistRef artist)
        {
            if (_isLyricsViewOpen)
                CloseLyricsView_Click(this, new RoutedEventArgs());

            if (artist.ExternalId.StartsWith("lx:", StringComparison.Ordinal))
            {
                ShowToast("当前洛雪曲库未提供歌手主页");
                return;
            }
            if (!string.IsNullOrEmpty(artist.ExternalId))
                await OpenQQArtistProfileAsync(artist.ExternalId, artist.Name);
            else
                await OpenArtistProfileByIdAsync(artist.Id, artist.Name);
        }
    }

    private async void TrackAlbum_Click(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (sender is FrameworkElement fe && fe.Tag is TrackItem track)
        {
            await OpenAlbumFromTrackAsync(track);
        }
    }

    private async void CurrentAlbum_Click(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (_player.CurrentTrack is TrackItem track)
        {
            if (_isLyricsViewOpen)
                CloseLyricsView_Click(this, new RoutedEventArgs());
            await OpenAlbumFromTrackAsync(track);
        }
    }

    private async Task OpenAlbumFromTrackAsync(TrackItem track)
    {
        if (!string.IsNullOrWhiteSpace(track.LXSourceId))
        {
            ShowToast("该洛雪音源暂不提供专辑详情页");
            return;
        }
        if (string.IsNullOrWhiteSpace(track.Album))
            return;

        long albumId = track.AlbumId;
        if (albumId <= 0)
        {
            int albumLoadingGen = BeginLoading();
            try
            {
                albumId = await _api.SearchAlbumIdByNameAsync(track.Album, track.PrimaryArtistName);
            }
            catch
            {
                albumId = 0;
            }
            finally
            {
                EndLoading(albumLoadingGen);
            }
        }

        if (albumId > 0)
        {
            await OpenAlbumAsync(new AlbumItem
            {
                Id = albumId,
                Name = track.Album,
                CoverUrl = track.CoverUrl
            });
        }
        else
        {
            ShowToast($"未找到专辑《{track.Album}》");
        }
    }

    private async void ArtistName_Click(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (sender is FrameworkElement fe && fe.Tag is TrackItem track)
        {
            await OpenArtistProfileAsync(track);
        }
    }

    private async void CurrentArtist_Click(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (_player.CurrentTrack is TrackItem track)
        {
            if (_isLyricsViewOpen)
                CloseLyricsView_Click(this, new RoutedEventArgs());
            await OpenArtistProfileAsync(track);
        }
    }

    private static bool IsQqPlaceholderCover(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return true;
        return url.Contains("mediastyle/y/img/cover_", StringComparison.OrdinalIgnoreCase) ||
               url.Contains("cover_love", StringComparison.OrdinalIgnoreCase) ||
               url.Contains("default", StringComparison.OrdinalIgnoreCase);
    }

    private void SyncQqPlaylistCoverFromTracks(PlaylistItem pl, IReadOnlyList<TrackItem> tracks, string? activeCacheKey = null)
    {
        if (pl.Source != MusicSource.QQ)
            return;
        if (!pl.IsMine && !IsQqPlaceholderCover(pl.CoverUrl))
            return;

        var firstCover = tracks.FirstOrDefault(t => !string.IsNullOrEmpty(t.CoverUrl))?.CoverUrl;
        if (string.IsNullOrEmpty(firstCover))
            return;

        if (!string.Equals(pl.CoverUrl, firstCover, StringComparison.Ordinal))
            pl.CoverUrl = firstCover;

        if (!string.IsNullOrEmpty(activeCacheKey) && _activeViewKey == activeCacheKey)
            _ = LoadHeroCoverAsync(firstCover);
    }

    private async Task OpenArtistProfileAsync(TrackItem track)
    {
        var artistName = string.IsNullOrWhiteSpace(track.PrimaryArtistName)
            ? track.Artists.Split(" / ")[0].Trim()
            : track.PrimaryArtistName;
        if (string.IsNullOrWhiteSpace(artistName))
            return;

        if (track.Source == MusicSource.QQ && !string.IsNullOrEmpty(track.ExternalArtistId))
        {
            await OpenQQArtistProfileAsync(track.ExternalArtistId, artistName, track.CoverUrl);
            return;
        }

        await OpenArtistProfileByIdAsync(track.PrimaryArtistId, artistName, track.CoverUrl);
    }

    /// <summary>QQ 音源的歌手主页：歌手详情 + 热门歌曲 + 专辑。</summary>
    private async Task OpenQQArtistProfileAsync(string singerMid, string artistName, string? fallbackAvatar = null)
    {
        if (string.IsNullOrWhiteSpace(singerMid))
            return;

        PushNavAction(() => OpenQQArtistProfileAsync(singerMid, artistName, fallbackAvatar));
        UserPlaylistsList.SelectedItem = null;
        SearchSuggestPopup.IsOpen = false;
        var cacheKey = $"qq_artist_{singerMid}";
        _activeViewKey = cacheKey;
        UpdateNavIndicators();
        _currentSourcePlaylistId = 0;

        DiscoverView.Visibility = Visibility.Collapsed;
        TrackHeaderPanel.Visibility = Visibility.Collapsed;
        TrackListView.Visibility = Visibility.Collapsed;
        ListeningStatsView.Visibility = Visibility.Collapsed;
        ArtistProfileView.Visibility = Visibility.Visible;
        ArtistProfileView.ScrollToTop();
        ArtistHeroNameText.Text = artistName;
        ArtistHeroAvatarBrush.ImageSource = null;
        ArtistHeroAvatarEllipse.BeginAnimation(OpacityProperty, null);
        ArtistHeroAvatarEllipse.Opacity = 0;
        ArtistLatestCover.BeginAnimation(OpacityProperty, null);
        ArtistLatestCover.Source = null;
        ArtistLatestCover.Opacity = 0;
        ArtistLatestPanel.Visibility = Visibility.Collapsed;
        ArtistLatestPanel.Opacity = 0;
        ArtistTopSongsGrid.Opacity = 0;
        ArtistAlbumsGrid.Opacity = 0;
        _artistTopSongs9.Clear();
        _artistAlbums.Clear();
        AnimateContentSwitch();

        int loadingGen = BeginLoading();

        try
        {
            var infoTask = _qq.GetArtistInfoAsync(singerMid, 50);
            var albumsTask = _qq.GetArtistAlbumsAsync(singerMid, 100);
            var info = await infoTask;

            if (_activeViewKey != cacheKey)
                return;

            if (info == null)
            {
                ShowToast("QQ 音乐没返回这位歌手的信息");
                return;
            }

            _currentArtistId = 0;
            _currentArtistMid = singerMid;
            _currentArtistIsQQ = true;
            _currentArtistFollowed = info.IsFollowed;
            _currentArtistName = string.IsNullOrWhiteSpace(info.Name) ? artistName : info.Name;
            _currentArtistAvatar = info.AvatarUrl;
            _currentArtistBrief = info.Brief;
            _currentArtistAllHotSongs = info.HotSongs;
            ArtistHeroNameText.Text = _currentArtistName;
            UpdateArtistFollowVisual();

            SyncLikedFlags(info.HotSongs);
            _artistTopSongs9.Clear();
            foreach (var s in info.HotSongs.Take(9)) _artistTopSongs9.Add(s);

            // 热门歌曲到位立刻收起加载遮罩，头像与全部专辑流式异步补齐
            EndLoading(loadingGen);
            loadingGen = 0;
            AnimateArtistSectionIn(ArtistTopSongsGrid, delayMs: 0);

            var avatarUrl = string.IsNullOrEmpty(info.AvatarUrl) ? fallbackAvatar : info.AvatarUrl;
            if (!string.IsNullOrEmpty(avatarUrl))
            {
                _ = _imageCache.GetImageAsync(avatarUrl, 220).ContinueWith(t =>
                {
                    if (t.IsCompletedSuccessfully && t.Result != null)
                        Dispatcher.BeginInvoke(() =>
                        {
                            if (_activeViewKey == cacheKey)
                            {
                                ArtistHeroAvatarBrush.ImageSource = t.Result;
                                ArtistHeroAvatarEllipse.BeginAnimation(OpacityProperty,
                                    new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(300)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
                            }
                        });
                });
            }

            var albums = await albumsTask;
            if (_activeViewKey != cacheKey)
                return;

            _artistAlbums.Clear();
            if (albums.Count > 0)
            {
                _currentArtistLatestAlbum = albums[0];
                ArtistLatestPanel.Visibility = Visibility.Visible;
                ArtistLatestDate.Text = albums[0].DateText;
                ArtistLatestName.Text = albums[0].Name;
                ArtistLatestMeta.Text = albums[0].Size > 0 ? $"{albums[0].Size} 首歌曲" : "最新发布";
                AnimateArtistSectionIn(ArtistLatestPanel, delayMs: 30);
                _ = _imageCache.GetImageAsync(albums[0].CoverUrl, 200).ContinueWith(t =>
                {
                    if (t.IsCompletedSuccessfully && t.Result != null)
                        Dispatcher.BeginInvoke(() =>
                        {
                            if (_activeViewKey == cacheKey)
                            {
                                ArtistLatestCover.Source = t.Result;
                                ArtistLatestCover.BeginAnimation(OpacityProperty,
                                    new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(260)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
                            }
                        });
                });

                PopulateArtistAlbumsPaged(albums);
                AnimateArtistSectionIn(ArtistAlbumsGrid, delayMs: 80);
            }
            else
            {
                _artistAlbums.Clear();
                ArtistShowMoreAlbumsBtn.Visibility = Visibility.Collapsed;
            }

            // 粉丝数塞到副标题里，和网易云页面观感一致
            if (info.Fans > 0)
                ViewSubtitleText.Text = $"{_currentArtistName} · {info.Fans:N0} 粉丝";
        }
        catch (Exception ex)
        {
            ShowToast($"加载 QQ 音乐歌手主页失败：{ex.Message}");
        }
        finally
        {
            if (loadingGen != 0) EndLoading(loadingGen);
        }
    }

    private async Task OpenArtistProfileByIdAsync(long artistId, string artistName, string? fallbackAvatar = null)
    {
        PushNavAction(() => OpenArtistProfileByIdAsync(artistId, artistName, fallbackAvatar));
        UserPlaylistsList.SelectedItem = null;
        SearchSuggestPopup.IsOpen = false;
        var cacheKey = artistId > 0 ? $"artist_{artistId}" : $"artist_name_{artistName}";
        _activeViewKey = cacheKey;
        UpdateNavIndicators();
        _currentSourcePlaylistId = 0;

        DiscoverView.Visibility = Visibility.Collapsed;
        TrackHeaderPanel.Visibility = Visibility.Collapsed;
        TrackListView.Visibility = Visibility.Collapsed;
        ListeningStatsView.Visibility = Visibility.Collapsed;
        ArtistProfileView.Visibility = Visibility.Visible;
        ArtistProfileView.ScrollToTop();
        ArtistHeroNameText.Text = artistName;
        ArtistHeroAvatarBrush.ImageSource = null;
        ArtistHeroAvatarEllipse.BeginAnimation(OpacityProperty, null);
        ArtistHeroAvatarEllipse.Opacity = 0;
        ArtistLatestCover.BeginAnimation(OpacityProperty, null);
        ArtistLatestCover.Source = null;
        ArtistLatestCover.Opacity = 0;
        ArtistLatestPanel.Visibility = Visibility.Collapsed;
        ArtistLatestPanel.Opacity = 0;
        ArtistTopSongsGrid.Opacity = 0;
        ArtistAlbumsGrid.Opacity = 0;
        _artistTopSongs9.Clear();
        _artistAlbums.Clear();
        AnimateContentSwitch();

        int loadingGen = BeginLoading();

        try
        {
            // 已知 artistId 时并行拉取歌手详情与全部专辑（最多 100 张），省掉串行等待！
            var detailTask = _api.GetArtistDetailAsync(artistId, artistName);
            Task<List<AlbumItem>>? albumsTask = artistId > 0 ? _api.GetArtistAlbumsAsync(artistId, 100) : null;

            var (resolvedId, name, avatarUrl, brief, isFollowed, hotSongs) = await detailTask;
            if (_activeViewKey != cacheKey)
                return;

            albumsTask ??= _api.GetArtistAlbumsAsync(resolvedId, 100);

            _currentArtistId = resolvedId;
            _currentArtistMid = string.Empty;
            _currentArtistIsQQ = false;
            _currentArtistFollowed = isFollowed;
            _currentArtistName = name;
            _currentArtistAvatar = avatarUrl;
            _currentArtistBrief = brief;
            _currentArtistAllHotSongs = hotSongs;
            ArtistHeroNameText.Text = name;
            UpdateArtistFollowVisual();

            SyncLikedFlags(hotSongs);
            _artistTopSongs9.Clear();
            foreach (var s in hotSongs.Take(9)) _artistTopSongs9.Add(s);

            // 热门歌曲渲染完成立刻撤掉加载遮罩，头像与专辑列表异步流式补齐
            EndLoading(loadingGen);
            loadingGen = 0;
            AnimateArtistSectionIn(ArtistTopSongsGrid, delayMs: 0);

            var finalAvatarUrl = !string.IsNullOrEmpty(avatarUrl) ? avatarUrl : fallbackAvatar;
            if (!string.IsNullOrEmpty(finalAvatarUrl))
            {
                _ = _imageCache.GetImageAsync(finalAvatarUrl, 220).ContinueWith(t =>
                {
                    if (t.IsCompletedSuccessfully && t.Result != null)
                        Dispatcher.BeginInvoke(() =>
                        {
                            if (_activeViewKey == cacheKey)
                            {
                                ArtistHeroAvatarBrush.ImageSource = t.Result;
                                ArtistHeroAvatarEllipse.BeginAnimation(OpacityProperty,
                                    new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(300)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
                            }
                        });
                });
            }

            var albums = await albumsTask;
            if (_activeViewKey != cacheKey)
                return;

            _artistAlbums.Clear();
            if (albums.Count > 0)
            {
                _currentArtistLatestAlbum = albums[0];
                ArtistLatestPanel.Visibility = Visibility.Visible;
                ArtistLatestDate.Text = albums[0].DateText;
                ArtistLatestName.Text = albums[0].Name;
                ArtistLatestMeta.Text = albums[0].Size > 0 ? $"{albums[0].Size} 首歌曲" : "最新发布";
                AnimateArtistSectionIn(ArtistLatestPanel, delayMs: 30);
                _ = _imageCache.GetImageAsync(albums[0].CoverUrl, 200).ContinueWith(t =>
                {
                    if (t.IsCompletedSuccessfully && t.Result != null)
                        Dispatcher.BeginInvoke(() =>
                        {
                            if (_activeViewKey == cacheKey)
                            {
                                ArtistLatestCover.Source = t.Result;
                                ArtistLatestCover.BeginAnimation(OpacityProperty,
                                    new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(260)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
                            }
                        });
                });

                PopulateArtistAlbumsPaged(albums);
                AnimateArtistSectionIn(ArtistAlbumsGrid, delayMs: 80);
            }
            else
            {
                _artistAlbums.Clear();
                ArtistShowMoreAlbumsBtn.Visibility = Visibility.Collapsed;
            }
        }
        catch (Exception ex)
        {
            ShowToast($"加载歌手主页失败：{ex.Message}");
        }
        finally
        {
            if (loadingGen != 0) EndLoading(loadingGen);
        }
    }

    private async void ArtistInfoBtn_Click(object sender, RoutedEventArgs e)
    {
        ArtistBioNameText.Text = _currentArtistName;
        ArtistBioTagText.Text = _currentArtistIsQQ
            ? $"QQ 音乐人 · 热门 {_currentArtistAllHotSongs.Count} 首"
            : $"网易云音乐人 · 热门 {_currentArtistAllHotSongs.Count} 首";
        ArtistBioHeroImage.Source = ArtistHeroAvatarBrush.ImageSource;
        ArtistBioBlurBg.Source = ArtistHeroAvatarBrush.ImageSource;
        ArtistBioDescText.Text = string.IsNullOrWhiteSpace(_currentArtistBrief)
            ? (_currentArtistIsQQ ? "QQ 音乐暂无这位歌手的简介" : "正在加载完整简介...")
            : _currentArtistBrief;

        ArtistBioOverlay.Visibility = Visibility.Visible;
        ArtistBioOverlay.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(200)));

        if (!_currentArtistIsQQ && _currentArtistId > 0)
        {
            var fullDesc = await _api.GetArtistFullDescAsync(_currentArtistId, _currentArtistBrief);
            if (!string.IsNullOrWhiteSpace(fullDesc))
                ArtistBioDescText.Text = fullDesc;
        }
    }

    private void CloseArtistBio_Click(object sender, RoutedEventArgs e)
    {
        ArtistBioOverlay.Visibility = Visibility.Collapsed;
    }

    private void ArtistBioBackdrop_MouseDown(object sender, MouseButtonEventArgs e)
    {
        ArtistBioOverlay.Visibility = Visibility.Collapsed;
    }

    private void ArtistBioCard_MouseDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
    }

    private async void ArtistPlayTop_Click(object sender, RoutedEventArgs e)
    {
        if (_currentArtistAllHotSongs.Count == 0) return;
        _isRoamingMode = false;
        _queueSourceName = string.IsNullOrWhiteSpace(_currentArtistName)
            ? "歌手热门歌曲"
            : $"{_currentArtistName} · 热门歌曲";
        _player.SetQueueAndSelect(_currentArtistAllHotSongs, _currentArtistAllHotSongs[0]);
        await PlayTrackAsync(_currentArtistAllHotSongs[0]);
    }

    private async Task ToggleQQArtistFollowAsync()
    {
        if (string.IsNullOrEmpty(_currentArtistMid))
        {
            ShowToast("拿不到这位歌手的 QQ 音乐 ID，换个入口再试");
            return;
        }
        if (!_qq.HasCookie)
        {
            if (!await EnsureQQLoginAsync())
            {
                ShowToast("请先扫码登录 QQ 音乐后再关注歌手");
                return;
            }
        }

        bool target = !_currentArtistFollowed;
        _currentArtistFollowed = target;
        UpdateArtistFollowVisual();

        try
        {
            bool ok = await _qq.SetArtistFollowedAsync(_currentArtistMid, target);
            if (ok)
            {
                ShowToast(target ? $"已关注歌手 {_currentArtistName}" : $"已取消关注 {_currentArtistName}");
            }
            else
            {
                _currentArtistFollowed = !target;
                UpdateArtistFollowVisual();
                ShowToast("关注状态同步失败，请稍后重试");
            }
        }
        catch (Exception ex)
        {
            _currentArtistFollowed = !target;
            UpdateArtistFollowVisual();
            ShowToast($"关注操作失败：{ex.Message}");
        }
    }

    private void UpdateArtistFollowVisual()
    {
        if (_currentArtistFollowed)
        {
            ArtistFollowGlyph.Text = "★";
            ArtistFollowGlyph.Foreground = new SolidColorBrush(Color.FromRgb(255, 55, 95));
            ArtistFollowBtn.Background = new SolidColorBrush(Color.FromArgb(52, 255, 55, 95));
            ArtistFollowBtn.ToolTip = _currentArtistIsQQ ? "已关注该歌手（点击取消关注，同步到 QQ 音乐）" : "已关注该歌手（点击取消关注）";
        }
        else
        {
            ArtistFollowGlyph.Text = "☆";
            ArtistFollowGlyph.SetResourceReference(TextBlock.ForegroundProperty, "ThemeTextPrimary");
            ArtistFollowBtn.SetResourceReference(Control.BackgroundProperty, "ThemeSurfaceBrush");
            ArtistFollowBtn.ToolTip = _currentArtistIsQQ ? "关注歌手（同步到 QQ 音乐）" : "关注歌手（同步到网易云）";
        }
    }

    private async void ArtistFollowBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_currentArtistIsQQ)
        {
            await ToggleQQArtistFollowAsync();
            return;
        }

        if (!_api.CurrentUser.IsLoggedIn)
        {
            ShowToast("请先扫码登录网易云后再关注歌手");
            return;
        }
        if (_currentArtistId <= 0)
            return;

        bool target = !_currentArtistFollowed;
        _currentArtistFollowed = target;
        UpdateArtistFollowVisual();

        try
        {
            bool ok = await _api.ToggleFollowArtistAsync(_currentArtistId, target);
            if (ok)
            {
                ShowToast(target ? $"已关注歌手 {_currentArtistName}" : $"已取消关注 {_currentArtistName}");
            }
            else
            {
                _currentArtistFollowed = !target;
                UpdateArtistFollowVisual();
                ShowToast("关注状态同步失败，请稍后重试");
            }
        }
        catch (Exception ex)
        {
            _currentArtistFollowed = !target;
            UpdateArtistFollowVisual();
            ShowToast($"关注操作失败：{ex.Message}");
        }
    }

    private async void ArtistTopSongCard_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is TrackItem track)
        {
            _isRoamingMode = false;
            _queueSourceName = string.IsNullOrWhiteSpace(_currentArtistName)
                ? "歌手热门歌曲"
                : $"{_currentArtistName} · 热门歌曲";
            _player.SetQueueAndSelect(_currentArtistAllHotSongs, track);
            await PlayTrackAsync(track);
        }
    }

    private List<AlbumItem> _currentArtistAllAlbums = [];

    private void PopulateArtistAlbumsPaged(List<AlbumItem> albums)
    {
        _currentArtistAllAlbums = albums;
        _artistAlbums.Clear();
        const int initialBatch = 24;
        foreach (var al in albums.Take(initialBatch))
            _artistAlbums.Add(al);

        if (albums.Count > initialBatch)
        {
            ArtistShowMoreAlbumsBtn.Content = $"展开全部专辑（还有 {albums.Count - initialBatch} 张）";
            ArtistShowMoreAlbumsBtn.Visibility = Visibility.Visible;
        }
        else
        {
            ArtistShowMoreAlbumsBtn.Visibility = Visibility.Collapsed;
        }
    }

    private void ArtistShowMoreAlbums_Click(object sender, RoutedEventArgs e)
    {
        ArtistShowMoreAlbumsBtn.Visibility = Visibility.Collapsed;
        foreach (var al in _currentArtistAllAlbums.Skip(_artistAlbums.Count))
            _artistAlbums.Add(al);
    }

    private void AnimateArtistSectionIn(UIElement el, int delayMs = 0)
    {
        var dur = TimeSpan.FromMilliseconds(320);
        var delay = delayMs > 0 ? TimeSpan.FromMilliseconds(delayMs) : TimeSpan.Zero;

        el.Opacity = 0;
        el.BeginAnimation(OpacityProperty,
            new DoubleAnimation(0.0, 1.0, dur) { EasingFunction = SharedEaseOutQuart, BeginTime = delay });

        if (el.RenderTransform is TranslateTransform tt)
        {
            tt.Y = 16;
            tt.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(16.0, 0.0, dur) { EasingFunction = SharedEaseOutQuart, BeginTime = delay });
        }
    }

    private void ArtistShowAllTopSongs_Click(object sender, RoutedEventArgs e)
    {
        if (_currentArtistAllHotSongs.Count == 0) return;
        var name = _currentArtistName;
        var avatar = _currentArtistAvatar;
        var songs = _currentArtistAllHotSongs.ToList();
        _ = ShowArtistAllTopSongsAsync(name, avatar, songs);
    }

    private Task ShowArtistAllTopSongsAsync(string artistName, string avatarUrl, List<TrackItem> songs)
    {
        // 入栈导航历史，确保点左上角返回 / 鼠标侧键时回到「歌手主页」而不是跳回搜索页
        PushNavAction(() => ShowArtistAllTopSongsAsync(artistName, avatarUrl, songs));
        _activeViewKey = $"artist_top_{artistName}";
        UpdateNavIndicators();
        ShowTrackView($"{artistName} · 热门歌曲", $"共 {songs.Count} 首歌曲", avatarUrl);
        ReplaceCurrentTracks(songs);
        return Task.CompletedTask;
    }

    private async void ArtistLatestAlbum_Click(object sender, MouseButtonEventArgs e)
    {
        if (_currentArtistLatestAlbum != null)
            await OpenAlbumAsync(_currentArtistLatestAlbum);
    }

    private async void AlbumCard_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is AlbumItem album)
            await OpenAlbumAsync(album);
    }

    private async Task OpenAlbumAsync(AlbumItem album)
    {
        bool isQQAlbum = album.Source == MusicSource.QQ || !string.IsNullOrEmpty(album.ExternalId);
        if (!isQQAlbum && album.Id <= 0)
        {
            ShowToast("暂无该专辑详情");
            return;
        }

        PushNavAction(() => OpenAlbumAsync(album));
        var cacheKey = isQQAlbum ? $"qq_album_{album.ExternalId}" : $"album_{album.Id}";
        _activeViewKey = cacheKey;
        UpdateNavIndicators();
        _currentSourcePlaylistId = 0;
        var subtitlePrefix = string.IsNullOrEmpty(album.ArtistName) ? album.DateText : $"{album.ArtistName} · {album.DateText}".Trim(' ', '·');
        ShowTrackView(album.Name, string.IsNullOrEmpty(subtitlePrefix) ? $"共 {album.Size} 首歌曲" : $"{subtitlePrefix} · {album.Size} 首歌曲", album.CoverUrl);
        BeginTrackListSkeleton();
        int loadingGen = BeginLoading();
        try
        {
            if (isQQAlbum)
            {
                var tracks = await _qq.GetAlbumSongsAsync(album.ExternalId);
                if (_activeViewKey != cacheKey) return;
                ViewSubtitleText.Text = string.IsNullOrEmpty(album.ArtistName)
                    ? $"QQ 音乐专辑 · 共 {tracks.Count} 首歌曲"
                    : $"{album.ArtistName} · 共 {tracks.Count} 首歌曲";
                ReplaceCurrentTracks(tracks, animateReveal: true);
            }
            else
            {
                var (name, cover, artist, tracks) = await _api.GetAlbumTracksAsync(album.Id);
                if (_activeViewKey != cacheKey) return;
                if (!string.IsNullOrEmpty(name)) ViewTitleText.Text = name;
                ViewSubtitleText.Text = string.IsNullOrEmpty(artist)
                    ? $"{album.DateText} · 共 {tracks.Count} 首歌曲"
                    : $"{artist} · {album.DateText} · 共 {tracks.Count} 首歌曲";
                ReplaceCurrentTracks(tracks, animateReveal: true);
            }
        }
        catch (Exception ex)
        {
            EndTrackListSkeleton(animateReveal: false);
            ShowToast($"加载专辑失败：{ex.Message}");
        }
        finally
        {
            EndLoading(loadingGen);
        }
    }

    private Task TriggerSearchSuggestAsync(string keyword)
    {
        SearchSuggestPopup.IsOpen = false;
        SuggestKeywordsList.ItemsSource = null;
        SuggestArtistsList.ItemsSource = null;
        SuggestSongsList.ItemsSource = null;
        return Task.CompletedTask;
    }

    private void SearchClearBtn_Click(object sender, RoutedEventArgs e)
    {
        SearchBox.Text = string.Empty;
        SearchSuggestPopup.IsOpen = false;
        SearchBox.Focus();
    }

    private async void SuggestKeyword_Click(object sender, RoutedEventArgs e)
    {
        SearchSuggestPopup.IsOpen = false;
        if (sender is FrameworkElement fe && fe.Tag is string kw)
        {
            SearchBox.Text = kw;
            await ExecuteSearchAsync();
        }
    }

    private async void SuggestArtist_Click(object sender, RoutedEventArgs e)
    {
        SearchSuggestPopup.IsOpen = false;
        if (sender is FrameworkElement fe && fe.Tag is ArtistSuggestion artist)
        {
            if (artist.Source == MusicSource.QQ && !string.IsNullOrEmpty(artist.ExternalId))
                await OpenQQArtistProfileAsync(artist.ExternalId, artist.Name, artist.AvatarUrl);
            else
                await OpenArtistProfileByIdAsync(artist.Id, artist.Name, artist.AvatarUrl);
        }
    }

    private async void SuggestSong_Click(object sender, RoutedEventArgs e)
    {
        SearchSuggestPopup.IsOpen = false;
        if (sender is FrameworkElement fe && fe.Tag is TrackItem song)
        {
            _isRoamingMode = false;
            _queueSourceName = "搜索联想";
            _player.SetQueueAndSelect([song], song);
            await PlayTrackAsync(song);
        }
    }

    private async void SearchBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            SearchSuggestPopup.IsOpen = false;
            await ExecuteSearchAsync();
        }
        else if (e.Key == Key.Escape)
        {
            SearchSuggestPopup.IsOpen = false;
        }
    }

    private async void SearchBtn_Click(object sender, RoutedEventArgs e)
    {
        await ExecuteSearchAsync();
    }

    private async void SourceNeteaseBtn_Click(object sender, RoutedEventArgs e) => await SwitchSourceAsync(MusicSource.Netease);

    private async void SourceQQBtn_Click(object sender, RoutedEventArgs e) => await SwitchSourceAsync(MusicSource.QQ);

    /// <summary>切换收藏账号上下文；曲库与播放来源仍由洛雪目录选择器决定。</summary>
    private async Task SwitchSourceAsync(MusicSource source)
    {
        if (source == MusicSource.QQ && !_qq.HasCookie && !await EnsureQQLoginAsync())
        {
            ShowToast("QQ 账号未登录；洛雪曲库仍可继续浏览和播放");
            return;
        }
        if (source == MusicSource.Netease &&
            (!_api.CurrentUser.IsLoggedIn || !await _api.ValidateLoginAsync()))
        {
            // 验证失败不删会话：网络抖动/资料未刷新都会误判，删了就真掉登录
            _neteaseLikedIdsLoaded = false;
            _likedSongIds.Clear();
            if (!await ShowLoginOverlayAsync(MusicSource.Netease))
            {
                ShowToast("网易云账号未登录；洛雪曲库仍可继续浏览和播放");
                return;
            }
        }

        _activeSource = source;
        UpdateSourceVisuals();
        await RefreshAccountPanelAsync();
        ShowToast($"已切换账号面板：{(source == MusicSource.QQ ? "QQ 音乐" : "网易云" )}；当前曲库不受影响");
    }

    /// <summary>内容区淡入/淡出（配合 ContentSwitchTranslate 做上浮过渡）。</summary>
    private async Task FadeContentAsync(bool visible, double offset, int milliseconds)
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var dur = TimeSpan.FromMilliseconds(milliseconds);

        MainContentContainer.BeginAnimation(OpacityProperty,
            new DoubleAnimation(visible ? 1 : 0, dur) { EasingFunction = ease });
        ContentSwitchTranslate.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(offset, dur) { EasingFunction = ease });

        await Task.Delay(milliseconds);
    }

    /// <summary>确保 QQ 音乐已登录，没有就在应用内面板里扫码。返回是否已登录。</summary>
    private async Task<bool> EnsureQQLoginAsync()
    {
        if (_qq.HasCookie)
            return true;

        if (!await ShowLoginOverlayAsync(MusicSource.QQ))
            return false;

        await RefreshAccountPanelAsync();
        ShowToast("QQ 音乐登录成功");
        return true;
    }

    // ---------- 应用内扫码登录面板（网易云 / QQ 共用） ----------

    private CancellationTokenSource? _loginCts;
    private TaskCompletionSource<bool>? _loginTcs;
    private MusicSource _loginSource = MusicSource.Netease;
    private bool _useWeChatForQQ;

    private void UpdateQQLoginModeTabs()
    {
        if (QQLoginModeBar == null) return;
        QQLoginModeBar.Visibility = _loginSource == MusicSource.QQ ? Visibility.Visible : Visibility.Collapsed;
        LoginModeQQBtn.Background = !_useWeChatForQQ
            ? new SolidColorBrush(Color.FromRgb(250, 45, 72))
            : Brushes.Transparent;
        LoginModeQQBtn.Foreground = !_useWeChatForQQ ? Brushes.White : new SolidColorBrush(Color.FromArgb(184, 255, 255, 255));
        LoginModeWeChatBtn.Background = _useWeChatForQQ
            ? new SolidColorBrush(Color.FromRgb(28, 196, 102))
            : Brushes.Transparent;
        LoginModeWeChatBtn.Foreground = _useWeChatForQQ ? Brushes.White : new SolidColorBrush(Color.FromArgb(184, 255, 255, 255));

        if (_loginSource == MusicSource.QQ)
        {
            LoginHintText.Text = _useWeChatForQQ
                ? "打开手机微信扫一扫；登录后可同步微信 QQ 音乐歌单与收藏"
                : "打开手机 QQ 扫一扫；登录后可同步我的歌单与收藏";
        }
    }

    private void LoginModeQQ_Click(object sender, RoutedEventArgs e)
    {
        if (!_useWeChatForQQ) return;
        _useWeChatForQQ = false;
        UpdateQQLoginModeTabs();
        LoginRefresh_Click(sender, e);
    }

    private void LoginModeWeChat_Click(object sender, RoutedEventArgs e)
    {
        if (_useWeChatForQQ) return;
        _useWeChatForQQ = true;
        UpdateQQLoginModeTabs();
        LoginRefresh_Click(sender, e);
    }

    /// <summary>打开扫码登录面板并等待结果；关闭面板返回 false。</summary>
    private async Task<bool> ShowLoginOverlayAsync(MusicSource source)
    {
        SetSidebarDrawerOpen(false);

        _loginCts?.Cancel();
        _loginCts?.Dispose();
        var cts = _loginCts = new CancellationTokenSource();
        var tcs = _loginTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _loginSource = source;

        bool isQQ = source == MusicSource.QQ;
        LoginTitleText.Text = isQQ ? "扫码登录 QQ 音乐" : "扫码登录网易云音乐";
        if (!isQQ)
            LoginHintText.Text = "打开手机「网易云音乐」App 扫一扫登录";
        UpdateQQLoginModeTabs();

        LoginOverlay.Visibility = Visibility.Visible;
        LoginOverlay.Focus();
        LoginOverlay.BeginAnimation(OpacityProperty,
            new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(160)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });

        _ = RunLoginLoopAsync(source, cts.Token);

        var ok = await tcs.Task;
        LoginOverlay.Visibility = Visibility.Collapsed;
        try { _loginCts?.Cancel(); } catch (ObjectDisposedException) { }
        if (ok)
        {
            _dailyCacheDate = null;
            await LoadDailyBannerPreviewAsync(refresh: true);
            if (DiscoverView.Visibility == Visibility.Visible)
                await RefreshHomeDiscoverAsync(showSpinner: false);
        }
        return ok;
    }

    private async Task RunLoginLoopAsync(MusicSource source, CancellationToken ct)
    {
        LoginQrImage.Source = null;
        LoginExpiredOverlay.Visibility = Visibility.Collapsed;
        LoginStatusText.Text = "正在获取二维码...";

        try
        {
            if (source == MusicSource.QQ)
            {
                bool useWeChat = _useWeChatForQQ;
                var png = useWeChat
                    ? await _qq.CreateWeChatLoginQrAsync(ct)
                    : await _qq.CreateLoginQrAsync(ct);
                if (png == null)
                    throw new InvalidOperationException("获取二维码失败，请检查网络连接");

                LoginQrImage.Source = QrCodeRenderer.FromBytes(png);
                LoginStatusText.Text = useWeChat ? "请使用手机微信扫码" : "请使用手机 QQ 扫码";

                while (!ct.IsCancellationRequested)
                {
                    await Task.Delay(useWeChat ? 400 : 2000, ct);
                    var state = useWeChat
                        ? await _qq.PollWeChatQrLoginAsync(ct)
                        : await _qq.PollQrLoginAsync(ct);
                    LoginStatusText.Text = state.Message;

                    if (state.Status == QqQrStatus.Success)
                    {
                        QQCookieStatusText.Text = useWeChat ? "QQ 音乐（微信）：已登录" : "QQ 音乐：Cookie 已保存";
                        await _qq.LoadProfileAsync(ct);
                        FinishLogin(true);
                        return;
                    }

                    if (state.Status is QqQrStatus.Expired or QqQrStatus.Failed)
                    {
                        LoginExpiredOverlay.Visibility = Visibility.Visible;
                        return;
                    }
                }
            }
            else
            {
                var key = await _api.CreateQrKeyAsync(ct);
                if (string.IsNullOrEmpty(key))
                    throw new InvalidOperationException("获取二维码失败，请检查网络连接");

                LoginQrImage.Source = QrCodeRenderer.FromText(NeteaseApiClient.GetQrLoginUrl(key));
                LoginStatusText.Text = "请使用手机网易云音乐扫码";

                while (!ct.IsCancellationRequested)
                {
                    await Task.Delay(2000, ct);
                    var (code, _) = await _api.CheckQrStatusAsync(key, ct);
                    switch (code)
                    {
                        case 800:
                            LoginStatusText.Text = "二维码已过期";
                            LoginExpiredOverlay.Visibility = Visibility.Visible;
                            return;
                        case 801:
                            LoginStatusText.Text = "等待扫码...";
                            break;
                        case 802:
                            LoginStatusText.Text = "已扫码，请在手机上确认登录";
                            break;
                        case 803:
                            FinishLogin(true);
                            return;
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 面板已关闭或点了刷新
        }
        catch (Exception ex)
        {
            LoginStatusText.Text = $"登录出错：{ex.Message}";
            LoginExpiredOverlay.Visibility = Visibility.Visible;
        }
    }

    private void FinishLogin(bool ok) => _loginTcs?.TrySetResult(ok);

    private void LoginRefresh_Click(object sender, RoutedEventArgs e)
    {
        _loginCts?.Cancel();
        _loginCts?.Dispose();
        _loginCts = new CancellationTokenSource();
        _ = RunLoginLoopAsync(_loginSource, _loginCts.Token);
    }

    private void LoginClose_Click(object sender, RoutedEventArgs e)
    {
        _loginCts?.Cancel();
        FinishLogin(false);
    }

    /// <summary>点遮罩空白处等于取消登录（误点进来可以立刻退出，不影响当前音源）。</summary>
    private void LoginBackdrop_MouseDown(object sender, MouseButtonEventArgs e)
    {
        LoginClose_Click(sender, e);
    }

    /// <summary>点卡片本体不关闭，避免拖动视角时误杀。</summary>
    private void LoginCard_MouseDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
    }

    private void LoginOverlay_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            LoginClose_Click(sender, e);
        }
    }

    private void UpdateSourceVisuals()
    {
        if (SourceNeteaseBtn == null || SourceQQBtn == null)
            return;

        bool neteaseVip = _api.CurrentUser is { IsLoggedIn: true, VipType: > 0 };
        bool qqVip = _qq.HasCookie && _qq.IsVip;

        SourceNeteaseBtn.Opacity = _api.CurrentUser.IsLoggedIn ? 1.0 : 0.45;
        SourceQQBtn.Opacity = _qq.HasCookie ? 1.0 : 0.45;
        SourceNeteaseVipBadge.Visibility = neteaseVip ? Visibility.Visible : Visibility.Collapsed;
        SourceQQVipBadge.Visibility = qqVip ? Visibility.Visible : Visibility.Collapsed;

        string neSuffix = neteaseVip ? "（黑胶 VIP）" : string.Empty;
        string qqSuffix = qqVip ? $"（{_qq.VipLabel}）" : string.Empty;
        SourceNeteaseBtn.ToolTip = $"网易云收藏账号{neSuffix}（点击切换账号；不改变洛雪曲库）";
        SourceQQBtn.ToolTip = $"QQ 收藏账号{qqSuffix}（点击切换账号；不改变洛雪曲库）";
    }

    /// <summary>按当前音源刷新左下角账号卡。</summary>
    private async Task RefreshAccountPanelAsync(int sidebarLoadingGen = 0)
    {
        if (_activeSource == MusicSource.Netease)
        {
            try
            {
                await ApplyUserProfileAsync(_api.CurrentUser);
                UpdateSourceVisuals();
            }
            finally
            {
                if (sidebarLoadingGen != 0)
                    EndSidebarLibraryLoading(sidebarLoadingGen);
            }
            return;
        }

        bool logged = _qq.HasCookie;

        // 本会话首次切换到 QQ 音乐（或资料缺失）时拉一次最新昵称、头像、VIP 身份与加密 UIN
        if (logged && (!_qq.ProfileSyncedThisSession || string.IsNullOrEmpty(_qq.Nickname) || string.IsNullOrEmpty(_qq.AvatarUrl)))
            await _qq.LoadProfileAsync();

        UserNameText.Text = !logged
            ? "未登录 QQ 音乐"
            : string.IsNullOrEmpty(_qq.Nickname) ? "QQ 音乐" : _qq.Nickname;
        UserSubText.Text = logged
            ? (_qq.IsVip
                ? $"{_qq.VipLabel} · 已登录"
                : (string.IsNullOrEmpty(_qq.Nickname) ? "已登录 QQ 音乐" : "已登录 QQ 音乐 · 点头像可退出"))
            : "点击扫码登录 QQ 音乐";
        LogoutBtn.Visibility = logged ? Visibility.Visible : Visibility.Collapsed;
        UpdateDiscoverGreeting(logged ? _qq.Nickname : null);
        UpdateSourceVisuals();

        if (logged && !string.IsNullOrEmpty(_qq.AvatarUrl))
        {
            AvatarPlaceholder.Visibility = Visibility.Collapsed;
            await LoadUserAvatarAsync(_qq.AvatarUrl);
        }
        else
        {
            AvatarPlaceholder.Visibility = Visibility.Visible;
            UserAvatarBrush.ImageSource = null;
        }

        if (logged)
            _ = LoadQQLibraryAsync(quiet: false, sidebarLoadingGen: sidebarLoadingGen);
        else
        {
            _qqPlaylistLoadGeneration++;
            RemovePlaylistsFromSource(MusicSource.QQ);
            SyncSidebarPlaylistGroups();
            if (sidebarLoadingGen != 0)
                EndSidebarLibraryLoading(sidebarLoadingGen, animateReveal: false);
        }
    }

    /// <summary>加载 QQ 歌单目录与收藏状态；与网易云目录同时保留在侧栏。</summary>
    private async Task LoadQQLibraryAsync(bool quiet = false, int sidebarLoadingGen = 0)
    {
        int requestGeneration = ++_qqPlaylistLoadGeneration;
        if (_qq.HasCookie)
        {
            try
            {
                var playlists = await _qq.GetUserPlaylistsAsync();
                if (requestGeneration == _qqPlaylistLoadGeneration && _qq.HasCookie)
                {
                    RemovePlaylistsFromSource(MusicSource.QQ);
                    foreach (var playlist in playlists)
                        _userPlaylists.Add(playlist);
                    SyncSidebarPlaylistGroups();
                    SaveStartupCache();
                    _ = HydrateQQPlaylistFirstSongCoversAsync(playlists);
                }
            }
            catch (Exception ex)
            {
                if (!quiet) ShowToast($"读取 QQ 歌单失败：{ex.Message}");
            }
            try { await LoadQQLikedIdsAsync(); }
            catch (Exception ex)
            {
                if (!quiet) ShowToast($"读取 QQ 收藏状态失败：{ex.Message}");
            }
        }
        else
        {
            _qqPlaylistLoadGeneration++;
            RemovePlaylistsFromSource(MusicSource.QQ);
            SyncSidebarPlaylistGroups();
        }
        if (sidebarLoadingGen != 0)
            EndSidebarLibraryLoading(sidebarLoadingGen, animateReveal: false);
    }

    private int _qqPlaylistLoadGeneration;

    private int BeginSidebarLibraryLoading(string label)
    {
        int gen = ++_sidebarLoadingGen;
        _isSidebarLoading = true;

        SidebarLoadingLabel.Text = label;

        // 现有侧边栏歌单柔和下沉淡出
        SidebarLibraryScroll.BeginAnimation(OpacityProperty,
            new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(120)) { EasingFunction = SharedEaseOutCubic });
        SidebarLibraryTranslate.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(6.0, TimeSpan.FromMilliseconds(120)) { EasingFunction = SharedEaseOutCubic });

        // 自适应时长波浪骨架顺滑上浮淡入并启动流光呼吸动画
        SidebarLibrarySkeleton.Visibility = Visibility.Visible;
        SidebarLibrarySkeleton.BeginAnimation(OpacityProperty,
            new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(190)) { EasingFunction = SharedEaseOutCubic });
        SidebarSkeletonTranslate.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(8.0, 0.0, TimeSpan.FromMilliseconds(220)) { EasingFunction = SharedEaseOutCubic });

        if (Resources["SidebarSkeletonStoryboard"] is Storyboard sb)
            sb.Begin(this, true);

        return gen;
    }

    private void EndSidebarLibraryLoading(int gen, bool animateReveal = true)
    {
        if (gen != 0 && gen != _sidebarLoadingGen)
            return;

        _isSidebarLoading = false;

        // 骨架轻盈上浮淡出，结束后立即停止 Storyboard 释放全部动画时钟
        var skelFade = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(180)) { EasingFunction = SharedEaseOutCubic };
        skelFade.Completed += (_, _) =>
        {
            if (!_isSidebarLoading && (gen == 0 || gen == _sidebarLoadingGen))
            {
                SidebarLibrarySkeleton.Visibility = Visibility.Collapsed;
                if (Resources["SidebarSkeletonStoryboard"] is Storyboard sb)
                    sb.Stop(this);
            }
        };
        SidebarLibrarySkeleton.BeginAnimation(OpacityProperty, skelFade);
        SidebarSkeletonTranslate.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(-6.0, TimeSpan.FromMilliseconds(180)) { EasingFunction = SharedEaseOutCubic });

        // 真实歌单列表以苹果级 Quartic 阻尼曲线丝滑上浮显现
        if (animateReveal)
        {
            SidebarLibraryScroll.ScrollToTop();
            SidebarLibraryScroll.BeginAnimation(OpacityProperty,
                new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(320)) { EasingFunction = SharedEaseOutQuart });
            SidebarLibraryTranslate.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(12.0, 0.0, TimeSpan.FromMilliseconds(340)) { EasingFunction = SharedEaseOutQuart });
        }
        else
        {
            SidebarLibraryScroll.BeginAnimation(OpacityProperty, null);
            SidebarLibraryScroll.Opacity = 1.0;
            SidebarLibraryTranslate.BeginAnimation(TranslateTransform.YProperty, null);
            SidebarLibraryTranslate.Y = 0;
        }
    }

    /// <summary>把 QQ "我喜欢" 的曲目 mid 抓进本地集合，收藏红心才能点亮。</summary>
    private async Task LoadQQLikedIdsAsync()
    {
        if (!_qq.HasCookie)
            return;

        try
        {
            _qqLikedExternalIds.Clear();
            _qqLikedExternalIds.UnionWith(await _qq.GetLikedSongMidsAsync());
            _qqLikedIdsLoaded = true;

            // 已经显示出来的曲目立刻刷新红心，不用切页
            SyncLikedFlags(_allTracksInView);
            SyncLikedFlags(_currentTracks);
            if (_player.CurrentTrack is TrackItem cur)
                cur.IsLiked = IsTrackLiked(cur);
        }
        catch
        {
            // 收藏状态拉失败不该影响播放
        }
    }

    /// <summary>后台把 QQ 自建歌单（含"我喜欢"）或默认占位封面的歌单同步为首曲封面。</summary>
    private async Task HydrateQQPlaylistFirstSongCoversAsync(List<PlaylistItem> playlists)
    {
        foreach (var pl in playlists)
        {
            if (_activeSource != MusicSource.QQ)
                return;
            if (!pl.IsMine && !IsQqPlaceholderCover(pl.CoverUrl))
                continue;

            var cacheKey = GetPlaylistCacheKey(pl);
            var cached = await GetCachedTracksAsync(cacheKey);
            if (_activeSource != MusicSource.QQ)
                return;

            if (cached is { Count: > 0 })
            {
                SyncQqPlaylistCoverFromTracks(pl, cached, cacheKey);
                continue;
            }

            // "liked" 会由 LoadQQLikedIdsAsync 紧接着拉全量并回填封面，避免重复请求
            if (string.Equals(pl.ExternalId, "liked", StringComparison.OrdinalIgnoreCase) || pl.TrackCount <= 0)
                continue;

            var cover = await _qq.GetPlaylistFirstSongCoverAsync(pl.ExternalId, pl.ExternalKind);
            if (_activeSource != MusicSource.QQ)
                return;

            if (!string.IsNullOrEmpty(cover))
            {
                pl.CoverUrl = cover;
                if (_activeViewKey == cacheKey)
                    _ = LoadHeroCoverAsync(cover);
            }
        }
    }

    /// <summary>保留另一个平台歌单；只清除指定平台目录。</summary>
    private void ClearPlaylistSidebar()
    {
        // Catalogs are account-scoped, not selected-source-scoped.
        if (_collectedAlbums.Any(a => a.Source == MusicSource.QQ))
        {
            _collectedAlbums.Clear();
            SyncSidebarAlbumGroup();
        }
    }

    private void QQSaveCookie_Click(object sender, RoutedEventArgs e)
    {
        var raw = (QQCookieBox.Text ?? string.Empty).Trim();
        if (raw.Length < 10)
        {
            ShowToast("请粘贴完整的 Cookie（至少包含 uin 和 qqmusic_key）");
            return;
        }

        if (_qq.SaveCookieString(raw))
        {
            _qqLikedIdsLoaded = false;
            _qqLikedExternalIds.Clear();
            QQCookieStatusText.Text = "QQ 音乐：Cookie 已保存";
            QQCookieBox.Text = string.Empty;
            ShowToast("QQ 音乐 Cookie 已保存，可以切到 QQ 源搜索了");
        }
        else
        {
            ShowToast("没在 Cookie 里找到 qqmusic_key / qm_keyst，请重新复制");
        }
    }

    private async Task ExecuteSearchAsync()
    {
        HideWorkspace();
        var kw = SearchBox.Text.Trim();
        if (string.IsNullOrEmpty(kw))
            return;

        await ExecuteSearchKeywordAsync(kw);
    }

    private async Task ExecuteSearchKeywordAsync(string kw)
    {
        HideWorkspace();
        _searchCts?.Cancel();
        _searchCts?.Dispose();
        var cts = _searchCts = new CancellationTokenSource();
        var ct = cts.Token;

        SetSidebarDrawerOpen(false);
        PushNavAction(() => ExecuteSearchKeywordAsync(kw));
        UserPlaylistsList.SelectedItem = null;
        var catalog = LxCatalogSourceCombo?.SelectedValue as string ?? _settings.LxCatalogSource;
        var viewKey = $"lx_search_{catalog}_{kw}";
        _activeViewKey = viewKey;
        UpdateNavIndicators();
        string catalogLabel = catalog == "all" ? "混合" : CatalogSearchService.DisplayName(catalog);
        ShowTrackView($"搜索：{kw}", $"正在检索洛雪兼容曲库 · {catalogLabel}...");
        PlaylistFilterBorder.Visibility = Visibility.Collapsed;

        // 立刻切换为轻量骨架屏（含艺人条占位），杜绝旧歌单闪现和后续布局跳动
        BeginTrackListSkeleton(includeArtistStrip: true);
        int loadingGen = BeginLoading("正在搜索...");
        try
        {
            var (tracks, errors) = await _catalogSearch.SearchAsync(catalog, kw, 10, ct);
            foreach (var error in errors) DiagnosticLogger.Info("CatalogSearch", error);
            if (tracks.Count == 0)
                ShowToast(errors.Count > 0 ? string.Join("；", errors) : "没有搜索到歌曲");
            if (ct.IsCancellationRequested || _activeViewKey != viewKey) return;

            SearchArtistsSection.Visibility = Visibility.Collapsed;
            SearchArtistsList.ItemsSource = null;
            ViewSubtitleText.Text = $"{catalogLabel} · 找到 {tracks.Count} 首相关歌曲" + (errors.Count > 0 ? $" · 部分来源失败：{string.Join("；", errors)}" : "");
            ReplaceCurrentTracks(tracks, animateReveal: true);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (_activeViewKey == viewKey)
                EndTrackListSkeleton(animateReveal: false);
            ShowToast($"搜索失败：{ex.Message}");
        }
        finally
        {
            EndLoading(loadingGen);
        }
    }

    private async void SearchArtistCard_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is ArtistSuggestion artist)
        {
            if (artist.Source == MusicSource.QQ)
                await OpenQQArtistProfileAsync(artist.ExternalId, artist.Name, artist.AvatarUrl);
            else
                await OpenArtistProfileByIdAsync(artist.Id, artist.Name, artist.AvatarUrl);
        }
    }

    private void ShowTrackView(string title, string subtitle, string? heroCoverUrl = null)
    {
        HideWorkspace();
        DiscoverView.Visibility = Visibility.Collapsed;
        ArtistProfileView.Visibility = Visibility.Collapsed;
        ReleaseHiddenArtistVisuals();
        ListeningStatsView.Visibility = Visibility.Collapsed;
        SearchArtistsSection.Visibility = Visibility.Collapsed;
        SearchArtistsList.ItemsSource = null;
        TrackHeaderPanel.Visibility = Visibility.Visible;
        TrackListView.Visibility = Visibility.Visible;
        HeroActionRow.Visibility = Visibility.Visible;
        PlaylistFilterBorder.Visibility = Visibility.Visible;
        ViewTitleText.Text = title;
        ViewSubtitleText.Text = subtitle;
        // 清空过滤框会触发 TextChanged → 140ms 后再整表重建一次，切页时等于白卡一下
        _suppressFilterRebuild = true;
        PlaylistFilterBox.Text = string.Empty;
        _suppressFilterRebuild = false;

        if (!string.IsNullOrWhiteSpace(heroCoverUrl))
        {
            HeroCoverBorder.Visibility = Visibility.Visible;
            _ = LoadHeroCoverAsync(heroCoverUrl);
        }
        else
        {
            HeroCoverBorder.Visibility = Visibility.Collapsed;
            HeroCoverImage.Source = null;
        }

        ShowTrackViewResetSkeleton();
        AnimateContentSwitch();
    }

    private void ShowTrackViewResetSkeleton()
    {
        if (_skeletonActive)
            EndTrackListSkeleton(animateReveal: false);
    }

    private void AnimateContentSwitch()
    {
        // 位移 + 轻微淡入：统一使用冻结 QuarticEase，保留切换的丝滑过渡感，且不做 0→1 整屏重绘
        ContentSwitchTranslate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(10, 0, TimeSpan.FromMilliseconds(210)) { EasingFunction = SharedEaseOutQuart });
        MainContentContainer.BeginAnimation(OpacityProperty, new DoubleAnimation(0.76, 1.0, TimeSpan.FromMilliseconds(200)) { EasingFunction = SharedEaseOutQuart });
    }

    private async Task LoadHeroCoverAsync(string url)
    {
        var bmp = await _imageCache.GetImageAsync(url, 220);
        if (bmp != null)
        {
            HeroCoverImage.Source = bmp;
            HeroCoverImage.BeginAnimation(OpacityProperty, new DoubleAnimation(0.3, 1.0, TimeSpan.FromMilliseconds(220)));
        }
    }

    private bool IsTrackLiked(TrackItem track)
    {
        if (!string.IsNullOrWhiteSpace(track.LXSourceId))
        {
            if (track.LXSourceId == "wy" && long.TryParse(track.LXTrackId, out var wyId) && _likedSongIds.Contains(wyId)) return true;
            if (track.LXSourceId == "tx" && _qqLikedExternalIds.Contains(track.ExternalId)) return true;
            if (_personalFavorites.Any(f => PlaybackFallbackService.IsConfidentSameTrack(track, f.Track))) return true;
            return _favoriteSyncMap.TryGetValue(track.CatalogTrackKey, out var sync) && (sync.NeteaseLiked || sync.QqLiked);
        }
        return track.Source == MusicSource.QQ
            ? _qqLikedExternalIds.Contains(track.ExternalId)
            : _likedSongIds.Contains(track.Id);
    }

    private void SyncLikedFlags(IEnumerable<TrackItem> tracks)
    {
        foreach (var track in tracks)
            track.IsLiked = IsTrackLiked(track);
    }

    private void ReplaceCurrentTracks(List<TrackItem> tracks, bool animateReveal = false)
    {
        SyncLikedFlags(tracks);
        SyncPlayingFlags(tracks);
        _allTracksInView = tracks;
        ApplyPlaylistFilter(PlaylistFilterBox.Text);
        ResetTracksScrollToTop();
        EndTrackListSkeleton(animateReveal: animateReveal);
        // Prefetch first screen's 12 thumbnails in parallel for instant visual pop-in
        foreach (var t in tracks.Take(12))
        {
            if (!string.IsNullOrEmpty(t.CoverUrl))
                _ = _imageCache.GetImageAsync(t.CoverUrl, 64);
        }
    }

    private bool _suppressFilterRebuild;

    private void PlaylistFilterBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        var kw = PlaylistFilterBox.Text;
        PlaylistFilterPlaceholder.Visibility = string.IsNullOrEmpty(kw) ? Visibility.Visible : Visibility.Collapsed;
        ClearFilterBtn.Visibility = string.IsNullOrEmpty(kw) ? Visibility.Collapsed : Visibility.Visible;

        if (_suppressFilterRebuild)
            return;

        // 每敲一个字符都 Clear+Add 几百上千行会让输入框明显发涩，这里做 140ms 防抖，
        // 输入过程中只保留最后一次。取消上一次挂起的过滤。
        _filterCts?.Cancel();
        _filterCts?.Dispose();
        var cts = _filterCts = new CancellationTokenSource();
        _ = DebouncedFilterAsync(kw, cts.Token);
    }

    private async Task DebouncedFilterAsync(string kw, CancellationToken ct)
    {
        try
        {
            await Task.Delay(140, ct);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (ct.IsCancellationRequested)
            return;

        ApplyPlaylistFilter(kw);
    }

    /// <summary>
    /// 过滤框只应该改变“看得见的列表”，不该把播放队列裁成匹配子集，
    /// 否则过滤后再点下一首永远只在几十首子集里循环。
    /// </summary>
    private List<TrackItem> QueueSourceFor(List<TrackItem> visibleFallback)
        => _allTracksInView.Count > 0 ? _allTracksInView : visibleFallback;

    private void ClearFilterBtn_Click(object sender, RoutedEventArgs e)
    {
        PlaylistFilterBox.Text = string.Empty;
        PlaylistFilterBox.Focus();
    }

    private void ApplyPlaylistFilter(string? keyword)
    {
        var kw = keyword?.Trim();
        List<TrackItem> visible;
        if (string.IsNullOrEmpty(kw))
        {
            visible = _allTracksInView;
        }
        else
        {
            visible = new List<TrackItem>(Math.Min(_allTracksInView.Count, 256));
            foreach (var t in _allTracksInView)
            {
                if (t.Name.Contains(kw, StringComparison.OrdinalIgnoreCase) ||
                    t.Artists.Contains(kw, StringComparison.OrdinalIgnoreCase) ||
                    t.Album.Contains(kw, StringComparison.OrdinalIgnoreCase))
                {
                    visible.Add(t);
                }
            }
        }

        _currentTracks = visible;
        // 一次 Reset，而不是 Clear+Add 上千次
        TracksListBox.ItemsSource = visible;
    }

    #endregion

    #region Playback & Lyrics Sync

    private async void TracksListBox_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (TracksListBox.SelectedItem is TrackItem track)
        {
            _isRoamingMode = false;
            _queueSourceName = ViewTitleText.Text?.Trim() ?? string.Empty;
            _player.SetQueueAndSelect(QueueSourceFor([track]), track);
            await PlayTrackAsync(track);
        }
    }

    private async void RowPlayBtn_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is FrameworkElement fe && fe.Tag is TrackItem track)
        {
            _isRoamingMode = false;
            _queueSourceName = ViewTitleText.Text?.Trim() ?? string.Empty;
            TracksListBox.SelectedItem = track;
            _player.SetQueueAndSelect(QueueSourceFor([track]), track);
            await PlayTrackAsync(track);
        }
    }

    private async void RowLikeBtn_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is not FrameworkElement fe || fe.Tag is not TrackItem track)
            return;

        if (string.IsNullOrWhiteSpace(track.LXSourceId) && track.Source == MusicSource.Netease && !_api.CurrentUser.IsLoggedIn)
        {
            ShowToast("请先扫码登录网易云后再收藏歌曲");
            return;
        }

        if (string.IsNullOrWhiteSpace(track.LXSourceId) && track.Source == MusicSource.QQ && !_qq.HasCookie)
        {
            ShowToast("请先扫码登录 QQ 音乐");
            return;
        }

        bool targetLike = !track.IsLiked;
        track.IsLiked = targetLike;
        if (string.IsNullOrWhiteSpace(track.LXSourceId) && track.Source == MusicSource.Netease)
        {
            if (targetLike) _likedSongIds.Add(track.Id);
            else _likedSongIds.Remove(track.Id);
        }

        bool ok = await ToggleTrackLikeAsync(track, targetLike);
        if (ok)
        {
            if (string.IsNullOrWhiteSpace(track.LXSourceId) && track.Source == MusicSource.Netease)
                ApplyLikedPlaylistMetadataUpdate(track, targetLike);
            string actionText = string.IsNullOrWhiteSpace(track.LXSourceId)
                ? (targetLike ? "已喜欢" : "已取消喜欢")
                : (targetLike ? "已同步收藏" : track.IsLiked ? "保留账号原有收藏" : "已撤销本应用添加的收藏");
            ShowToast($"{actionText}《{track.Name}》" + _lastLikeSyncStatus);
        }
        else
        {
            // Revert on failure
            track.IsLiked = !targetLike;
            if (string.IsNullOrWhiteSpace(track.LXSourceId) && track.Source == MusicSource.Netease)
            {
                if (!targetLike) _likedSongIds.Add(track.Id);
                else _likedSongIds.Remove(track.Id);
            }
            UpdateBigLikeVisual(_player.CurrentTrack);
            ShowToast("收藏状态同步失败，请稍后重试");
        }
    }

    /// <summary>收藏/取消收藏：先写入曲目所属平台，再可选同步到另一已登录平台的“我喜欢”。</summary>
    private async Task<bool> ToggleTrackLikeAsync(TrackItem track, bool targetLike)
    {
        _lastLikeSyncStatus = string.Empty;
        if (!string.IsNullOrWhiteSpace(track.LXSourceId))
            return await SetLxTrackFavoriteAsync(track, targetLike);

        if (string.IsNullOrWhiteSpace(track.LXSourceId) && track.Source == MusicSource.Netease)
        {
            bool ok = await _api.ToggleLikeSongAsync(track.Id, targetLike);
            if (!ok) return false;
            await SyncCrossPlatformLikeAsync(track, targetLike);
            return true;
        }

        bool qqOk = await _qq.SetSongLikedAsync(-track.Id, 0, targetLike);
        if (!qqOk) return false;

        if (targetLike) _qqLikedExternalIds.Add(track.ExternalId);
        else _qqLikedExternalIds.Remove(track.ExternalId);
        track.IsLiked = targetLike;

        var likedPl = _userPlaylists.FirstOrDefault(p =>
            p.Source == MusicSource.QQ && string.Equals(p.ExternalId, "liked", StringComparison.OrdinalIgnoreCase));
        if (likedPl != null)
        {
            var likedKey = GetPlaylistCacheKey(likedPl);
            _playlistMemoryCache.Remove(likedKey);
            if (targetLike && !string.IsNullOrEmpty(track.CoverUrl))
            {
                likedPl.CoverUrl = track.CoverUrl;
                if (_activeViewKey == likedKey)
                    _ = LoadHeroCoverAsync(track.CoverUrl);
            }
        }
        _ = LoadQQLibraryAsync(quiet: true);
        await SyncCrossPlatformLikeAsync(track, targetLike);
        return true;
    }

    private async Task<bool> SetLxTrackFavoriteAsync(TrackItem track, bool targetLike)
    {
        if (!_settings.CrossPlatformLikeSync)
        {
            _lastLikeSyncStatus = "；请在设置中开启账号收藏同步";
            return false;
        }
        if (!_api.CurrentUser.IsLoggedIn && !_qq.HasCookie)
        {
            _lastLikeSyncStatus = "；请先登录网易云或 QQ 音乐账号";
            return false;
        }

        await _crossPlatformLikeSyncGate.WaitAsync();
        try
        {
            bool neteaseReady = _api.CurrentUser.IsLoggedIn && await _api.ValidateLoginAsync();
            if (!neteaseReady)
            {
                _neteaseLikedIdsLoaded = false;
                _likedSongIds.Clear();
            }
            bool qqReady = _qq.HasCookie;
            if (!neteaseReady && !qqReady)
            {
                _lastLikeSyncStatus = "；账号登录状态已失效，请重新登录后收藏同步";
                return false;
            }

            var key = track.CatalogTrackKey;
            if (!_favoriteSyncMap.TryGetValue(key, out var record))
                record = new FavoriteSyncRecord { TrackKey = key };

            var outcomes = new List<string>();
            bool anyTargetSuccess = false;

            if (targetLike)
            {
                if (_api.CurrentUser.IsLoggedIn)
                {
                    TrackItem? match = track.NeteaseIdForFavorite > 0
                        ? new TrackItem
                        {
                            Id = track.NeteaseIdForFavorite,
                            Source = MusicSource.Netease,
                            Name = track.Name,
                            Artists = track.Artists,
                            DurationMs = track.DurationMs
                        }
                        : await FindCrossPlatformTrackMatchAsync(track, MusicSource.Netease);
                    if (match == null)
                    {
                        outcomes.Add("网易云未找到可靠匹配");
                    }
                    else
                    {
                        if (!_neteaseLikedIdsLoaded)
                        {
                            _likedSongIds = await _api.GetLikedSongIdsAsync(_api.CurrentUser.UserId);
                            _neteaseLikedIdsLoaded = true;
                        }
                        bool existed = _likedSongIds.Contains(match.Id);
                        bool ok = existed || await _api.ToggleLikeSongAsync(match.Id, true);
                        if (ok)
                        {
                            record.NeteaseSongId = match.Id;
                            record.NeteaseLiked = true;
                            record.NeteaseAddedByApp = !existed;
                            _likedSongIds.Add(match.Id);
                            outcomes.Add(existed ? "网易云已收藏" : "已收藏到网易云");
                            if (match.NeteaseIdForFavorite == 0) match.NeteaseIdForFavorite = match.Id;
                            anyTargetSuccess = true;
                        }
                        else outcomes.Add("网易云收藏失败");
                    }
                }
                else outcomes.Add("网易云未登录");

                if (_qq.HasCookie)
                {
                    var match = await FindCrossPlatformTrackMatchAsync(track, MusicSource.QQ);
                    if (match == null)
                    {
                        outcomes.Add("QQ 音乐未找到可靠匹配");
                    }
                    else
                    {
                        if (!_qqLikedIdsLoaded)
                        {
                            _qqLikedExternalIds.Clear();
                            _qqLikedExternalIds.UnionWith(await _qq.GetLikedSongMidsAsync());
                            _qqLikedIdsLoaded = true;
                        }
                        bool existed = _qqLikedExternalIds.Contains(match.ExternalId);
                        bool ok = existed || await _qq.SetSongLikedAsync(-match.Id, 0, true);
                        if (ok)
                        {
                            record.QqSongMid = match.ExternalId;
                            record.QqSongId = -match.Id;
                            record.QqLiked = true;
                            record.QqAddedByApp = !existed;
                            _qqLikedExternalIds.Add(match.ExternalId);
                            outcomes.Add(existed ? "QQ 音乐已收藏" : "已收藏到 QQ 音乐");
                            anyTargetSuccess = true;
                            _ = LoadQQLibraryAsync(quiet: true);
                        }
                        else outcomes.Add("QQ 音乐收藏失败");
                    }
                }
                else outcomes.Add("QQ 音乐未登录");
            }
            else
            {
                // Only undo favorites that this app previously created. Never remove a user's pre-existing likes.
                if (record.NeteaseAddedByApp && record.NeteaseSongId > 0 && _api.CurrentUser.IsLoggedIn)
                {
                    bool ok = await _api.ToggleLikeSongAsync(record.NeteaseSongId, false);
                    if (ok)
                    {
                        record.NeteaseLiked = false;
                        record.NeteaseAddedByApp = false;
                        _likedSongIds.Remove(record.NeteaseSongId);
                        outcomes.Add("已从网易云取消本应用添加的收藏");
                        anyTargetSuccess = true;
                    }
                    else outcomes.Add("网易云取消收藏失败");
                }
                else if (record.NeteaseLiked) outcomes.Add("保留网易云原有收藏");

                if (record.QqAddedByApp && record.QqSongId > 0 && _qq.HasCookie)
                {
                    bool ok = await _qq.SetSongLikedAsync(record.QqSongId, 0, false);
                    if (ok)
                    {
                        record.QqLiked = false;
                        record.QqAddedByApp = false;
                        _qqLikedExternalIds.Remove(record.QqSongMid);
                        outcomes.Add("已从 QQ 音乐取消本应用添加的收藏");
                        anyTargetSuccess = true;
                        _ = LoadQQLibraryAsync(quiet: true);
                    }
                    else outcomes.Add("QQ 音乐取消收藏失败");
                }
                else if (record.QqLiked) outcomes.Add("保留 QQ 音乐原有收藏");

                if (!anyTargetSuccess && (record.NeteaseLiked || record.QqLiked))
                    outcomes.Add("保留账号原有收藏；仅撤销本应用添加的收藏");
                if (!anyTargetSuccess && outcomes.Count == 0)
                    outcomes.Add("没有可由本应用撤销的收藏记录");
                track.IsLiked = record.NeteaseLiked || record.QqLiked;
            }

            _favoriteSyncMap[key] = record;
            FavoriteSyncMapService.Save(_favoriteSyncMap.Values);
            _lastLikeSyncStatus = "；" + string.Join("；", outcomes);
            return targetLike ? anyTargetSuccess : true;
        }
        catch (Exception ex)
        {
            _lastLikeSyncStatus = "；账号收藏同步失败";
            DiagnosticLogger.Info("FavoriteSync", $"LX favorite sync failed for '{track.Name}': {ex.Message}");
            return false;
        }
        finally
        {
            _crossPlatformLikeSyncGate.Release();
        }
    }

    private async Task SyncCrossPlatformLikeAsync(TrackItem sourceTrack, bool targetLike)
    {
        if (!_settings.CrossPlatformLikeSync)
            return;

        if (!targetLike)
        {
            _lastLikeSyncStatus = "；取消喜欢只作用当前平台";
            return;
        }

        MusicSource targetSource = sourceTrack.Source == MusicSource.Netease
            ? MusicSource.QQ
            : MusicSource.Netease;

        if (targetSource == MusicSource.Netease && !_api.CurrentUser.IsLoggedIn)
        {
            _lastLikeSyncStatus = "；网易云未登录，未同步";
            return;
        }
        if (targetSource == MusicSource.QQ && !_qq.HasCookie)
        {
            _lastLikeSyncStatus = "；QQ 音乐未登录，未同步";
            return;
        }

        if (!await _crossPlatformLikeSyncGate.WaitAsync(0))
        {
            _lastLikeSyncStatus = "；另一项跨平台同步仍在进行";
            return;
        }

        try
        {
            TrackItem? match = await FindCrossPlatformTrackMatchAsync(sourceTrack, targetSource);
            if (match == null)
            {
                _lastLikeSyncStatus = "；另一平台未找到足够确定的同曲，未同步";
                return;
            }

            bool alreadyLiked = match.Source == MusicSource.QQ
                ? _qqLikedExternalIds.Contains(match.ExternalId)
                : _likedSongIds.Contains(match.Id);
            if (!alreadyLiked && match.Source == MusicSource.Netease && _api.CurrentUser.UserId > 0)
            {
                var targetLikedIds = await _api.GetLikedSongIdsAsync(_api.CurrentUser.UserId);
                _likedSongIds = targetLikedIds;
                alreadyLiked = targetLikedIds.Contains(match.Id);
            }
            else if (!alreadyLiked && match.Source == MusicSource.QQ && !_qqLikedIdsLoaded)
            {
                var targetLikedTracks = await _qq.GetPlaylistSongsAsync("liked", 0);
                _qqLikedExternalIds.Clear();
                foreach (var likedTrack in targetLikedTracks)
                    if (!string.IsNullOrWhiteSpace(likedTrack.ExternalId))
                        _qqLikedExternalIds.Add(likedTrack.ExternalId);
                _qqLikedIdsLoaded = true;
                alreadyLiked = _qqLikedExternalIds.Contains(match.ExternalId);
            }

            if (alreadyLiked)
            {
                _lastLikeSyncStatus = "；另一平台已在喜欢列表";
                return;
            }

            bool ok;
            if (match.Source == MusicSource.QQ)
            {
                ok = await _qq.SetSongLikedAsync(-match.Id, 0, targetLike);
                if (ok)
                {
                    if (targetLike) _qqLikedExternalIds.Add(match.ExternalId);
                    else _qqLikedExternalIds.Remove(match.ExternalId);
                    match.IsLiked = targetLike;
                    _ = LoadQQLibraryAsync(quiet: true);
                }
            }
            else
            {
                ok = await _api.ToggleLikeSongAsync(match.Id, targetLike);
                if (ok)
                {
                    if (targetLike) _likedSongIds.Add(match.Id);
                    else _likedSongIds.Remove(match.Id);
                    match.IsLiked = targetLike;
                }
            }

            if (!ok)
            {
                _lastLikeSyncStatus = "；另一平台添加失败，未同步";
                return;
            }

            if (match.Source == MusicSource.Netease)
                ApplyLikedPlaylistMetadataUpdate(match, targetLike);
            SaveStartupCache();
            _lastLikeSyncStatus = $"；已同步到{(targetSource == MusicSource.QQ ? "QQ 音乐" : "网易云")}喜欢列表";
        }
        catch (Exception ex)
        {
            DiagnosticLogger.Info("CrossPlatformLike", $"Sync failed for '{sourceTrack.Name}': {ex.Message}");
            _lastLikeSyncStatus = $"；跨平台同步失败：{ex.Message}";
        }
        finally
        {
            _crossPlatformLikeSyncGate.Release();
        }
    }

    private async Task<TrackItem?> FindCrossPlatformTrackMatchAsync(TrackItem sourceTrack, MusicSource targetSource)
    {
        if (string.IsNullOrWhiteSpace(sourceTrack.Name))
            return null;

        string query = string.IsNullOrWhiteSpace(sourceTrack.PrimaryArtistName)
            ? sourceTrack.Name
            : $"{sourceTrack.Name} {sourceTrack.PrimaryArtistName}";

        var candidates = targetSource == MusicSource.QQ
            ? await _qq.SearchSongsAsync(query, 12)
            : await _api.SearchSongsAsync(query, 12);

        static string Normalize(string value)
        {
            var builder = new System.Text.StringBuilder(value.Length);
            foreach (char c in value.Normalize(System.Text.NormalizationForm.FormKC).ToLowerInvariant())
                if (char.IsLetterOrDigit(c)) builder.Append(c);
            return builder.ToString();
        }

        string sourceName = Normalize(sourceTrack.Name);
        string[] sourceArtists = sourceTrack.Artists.Split([" / ", "/", "、", ","],
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(Normalize).Where(a => a.Length > 0).ToArray();
        if (sourceName.Length < 2 || sourceArtists.Length == 0)
            return null;

        var ranked = candidates
            .Where(candidate => candidate.Source == targetSource && candidate.Id != 0)
            .Select(candidate =>
            {
                string candidateName = Normalize(candidate.Name);
                string[] candidateArtists = candidate.Artists.Split([" / ", "/", "、", ","],
                        StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(Normalize).Where(a => a.Length > 0).ToArray();
                int score = candidateName == sourceName ? 60 : 0;
                int artistMatches = sourceArtists.Count(a => candidateArtists.Any(b => a == b));
                if (artistMatches > 0) score += 35;
                if (sourceTrack.DurationMs > 0 && candidate.DurationMs > 0)
                {
                    long diff = Math.Abs(sourceTrack.DurationMs - candidate.DurationMs);
                    if (diff <= 4000) score += 15;
                    else if (diff <= 10000) score += 5;
                    else score -= 10;
                }
                return (Track: candidate, Score: score, NameExact: candidateName == sourceName, ArtistMatches: artistMatches);
            })
            .OrderByDescending(item => item.Score)
            .ToList();

        if (ranked.Count == 0) return null;
        var best = ranked[0];
        if (!best.NameExact || best.ArtistMatches == 0 || best.Score < 95)
            return null;
        if (ranked.Count > 1 && ranked[1].Score == best.Score &&
            !string.Equals(ranked[1].Track.ExternalId, best.Track.ExternalId, StringComparison.Ordinal))
            return null;

        return best.Track;
    }

    private void ApplyLikedPlaylistMetadataUpdate(TrackItem track, bool liked)
    {
        var likedPl = _userPlaylists.FirstOrDefault(p =>
            p.Source == MusicSource.Netease && p.IsMine &&
            string.Equals(p.ExternalId, "liked", StringComparison.OrdinalIgnoreCase));
        if (likedPl != null)
        {
            likedPl.TrackCount = Math.Max(0, likedPl.TrackCount + (liked ? 1 : -1));
            var likedKey = GetPlaylistCacheKey(likedPl);
            _playlistMemoryCache.Remove(likedKey);

            if (liked && !string.IsNullOrEmpty(track.CoverUrl))
            {
                // Immediately update Liked Songs cover in sidebar & hero header to the newly liked song
                likedPl.CoverUrl = track.CoverUrl;
                if (_activeViewKey == likedKey)
                    _ = LoadHeroCoverAsync(track.CoverUrl);
            }
            else if (!liked)
            {
                // Refresh latest cover from NetEase when unliking
                _ = RefreshLikedPlaylistCoverAsync(likedPl);
            }
        }
        SaveStartupCache();
    }

    private async Task RefreshLikedPlaylistCoverAsync(PlaylistItem likedPl)
    {
        try
        {
            var pls = await _api.GetUserPlaylistsAsync(_api.CurrentUser.UserId);
            var latest = pls.FirstOrDefault(p => p.Id == likedPl.Id);
            if (latest != null && !string.IsNullOrEmpty(latest.CoverUrl))
            {
                likedPl.CoverUrl = latest.CoverUrl;
                likedPl.TrackCount = latest.TrackCount;
                SaveStartupCache();
            }
        }
        catch { }
    }

    private async void BigLikeBtn_Click(object sender, RoutedEventArgs e)
    {
        var track = _player.CurrentTrack;
        if (track == null) return;

        if (string.IsNullOrWhiteSpace(track.LXSourceId) && track.Source == MusicSource.Netease && !_api.CurrentUser.IsLoggedIn)
        {
            ShowToast("请先扫码登录网易云后再收藏歌曲");
            return;
        }

        if (string.IsNullOrWhiteSpace(track.LXSourceId) && track.Source == MusicSource.QQ && !_qq.HasCookie)
        {
            ShowToast("请先扫码登录 QQ 音乐");
            return;
        }

        bool targetLike = !track.IsLiked;
        track.IsLiked = targetLike;
        if (string.IsNullOrWhiteSpace(track.LXSourceId) && track.Source == MusicSource.Netease)
        {
            if (targetLike) _likedSongIds.Add(track.Id);
            else _likedSongIds.Remove(track.Id);
            SyncLikedFlags(_allTracksInView);
        }
        UpdateBigLikeVisual(track);

        bool ok = await ToggleTrackLikeAsync(track, targetLike);
        if (ok)
        {
            if (string.IsNullOrWhiteSpace(track.LXSourceId) && track.Source == MusicSource.Netease)
                ApplyLikedPlaylistMetadataUpdate(track, targetLike);
            string actionText = string.IsNullOrWhiteSpace(track.LXSourceId)
                ? (targetLike ? "已喜欢" : "已取消喜欢")
                : (targetLike ? "已同步收藏" : track.IsLiked ? "保留账号原有收藏" : "已撤销本应用添加的收藏");
            ShowToast($"{actionText}《{track.Name}》" + _lastLikeSyncStatus);
        }
        else
        {
            track.IsLiked = !targetLike;
            if (string.IsNullOrWhiteSpace(track.LXSourceId) && track.Source == MusicSource.Netease)
            {
                if (!targetLike) _likedSongIds.Add(track.Id);
                else _likedSongIds.Remove(track.Id);
                SyncLikedFlags(_allTracksInView);
            }
            UpdateBigLikeVisual(track);
            ShowToast("收藏状态同步失败，请稍后重试");
        }
    }

    private void UpdateBigLikeVisual(TrackItem? track)
    {
        bool liked = track != null && (_likedSongIds.Contains(track.Id) || track.IsLiked);
        var key = liked ? "IconHeartFilledGeometry" : "IconHeartOutlineGeometry";
        var geom = Application.Current.Resources[key] as Geometry;

        if (BigLikeIcon != null)
        {
            if (geom != null) BigLikeIcon.Data = geom;
            BigLikeIcon.Fill = liked ? BrushLikeRed : BrushLikeIdleWhite;
        }

        if (MiniLikeIcon != null)
        {
            if (geom != null) MiniLikeIcon.Data = geom;
            if (liked)
                MiniLikeIcon.Fill = BrushLikeRed;
            else
                MiniLikeIcon.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "ThemeIconFill");
        }
    }

    private async void PlayAllBtn_Click(object sender, RoutedEventArgs e)
    {
        var source = QueueSourceFor([]);
        if (source.Count == 0)
            return;
        // 列表被过滤时从“看得见的第一首”开始，但队列仍是完整列表
        var first = _currentTracks.Count > 0 ? _currentTracks[0] : source[0];
        _isRoamingMode = false;
        _queueSourceName = ViewTitleText.Text?.Trim() ?? string.Empty;
        _player.SetQueueAndSelect(source, first);
        await PlayTrackAsync(first);
    }

    private async void ShuffleAllBtn_Click(object sender, RoutedEventArgs e)
    {
        var source = QueueSourceFor([]);
        if (source.Count == 0)
            return;
        _player.Mode = PlayMode.Shuffle;
        if (Application.Current.Resources["IconShuffleGeometry"] is Geometry geom)
        {
            PlayModeIcon.Data = geom;
            PlayModeIcon.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "ThemeIconFill");
            BigPlayModeIcon.Data = geom;
            BigPlayModeIcon.Fill = Brushes.White;
        }
        var picked = source[Random.Shared.Next(source.Count)];
        _isRoamingMode = false;
        _queueSourceName = ViewTitleText.Text?.Trim() ?? string.Empty;
        _player.SetQueueAndSelect(source, picked);
        await PlayTrackAsync(picked);
    }

    /// <summary>
    /// 按曲目来源解析播放地址：网易云走 _api，QQ 音乐走 _qq（需要 Cookie）。
    /// url 为空时 error 是给用户看的原因。
    /// </summary>
    // 预取的播放地址：只留一条，命中后立刻作废。切歌时省掉一次网络往返。
    private (long Id, AudioQuality Quality, string Url, AudioQuality? ActualQuality, DateTime At)? _prefetchedUrl;
    private long _actualQualityTrackId;
    private AudioQuality? _actualTrackQuality;
    private string? _actualLxScriptId;
    private string? _actualLxScriptName;

    private async Task<(string? Url, AudioQuality? ActualQuality, string? Error)> ResolvePlayUrlAsync(TrackItem track, AudioQuality quality, CancellationToken ct)
    {
        if (_prefetchedUrl is { } cached
            && cached.Id == track.Id
            && cached.Quality == quality
            && DateTime.UtcNow - cached.At < TimeSpan.FromMinutes(5))
        {
            _prefetchedUrl = null;
            return (cached.Url, cached.ActualQuality, null);
        }

        if (!string.IsNullOrWhiteSpace(track.LXSourceId))
        {
            string mode = track.LXSourceId == "wy" ? _settings.NeteasePlaybackMode : track.LXSourceId == "tx" ? _settings.QQPlaybackMode : "Script";
            bool official = mode is "Official" or "OfficialThenScript";
            if (official)
            {
                if (track.LXSourceId == "wy")
                {
                    var entitlement = AccountEntitlementState.FromObserved("wy", _api.CurrentUser.IsLoggedIn, _api.CurrentUser.IsLoggedIn, false);
                    if (!entitlement.HasVerifiedMembership)
                    {
                        if (mode == "Official") return (null, null, entitlement.IsLoggedIn ? "网易云会员权益未验证，官方解析已阻止" : "请先登录网易云账号");
                        return await ResolveLxScriptAsync(track, quality, ct);
                    }
                    var (officialUrl, officialLevel, _) = await _api.GetSongUrlAsync(long.TryParse(track.LXTrackId, out var id) ? id : track.Id, quality, ct);
                    if (!string.IsNullOrEmpty(officialUrl)) return (officialUrl, AudioQualityExtensions.FromApiLevel(officialLevel), null);
                    if (mode == "Official") return (null, null, "网易云官方出链失败，账号可能没有该音质权益");
                    DiagnosticLogger.Info("Playback", "网易云官方出链失败，按设置转音源脚本");
                }
                else
                {
                    var entitlement = AccountEntitlementState.FromObserved("tx", _qq.HasCookie, _qq.HasCookie, _qq.IsVip, _qq.VipLabel);
                    if (!entitlement.HasVerifiedMembership) return mode == "Official" ? (null, null, entitlement.IsLoggedIn ? "QQ 音乐会员权益未验证，官方解析已阻止" : "请先登录 QQ 音乐账号") : await ResolveLxScriptAsync(track, quality, ct);
                    var (officialUrl, actual, error) = await _qq.GetSongUrlAsync(track.LXTrackId, quality, track.MediaMid, ct);
                    if (!string.IsNullOrEmpty(officialUrl)) return (officialUrl, actual, null);
                    if (mode == "Official") return (null, null, error ?? "QQ 音乐官方出链失败");
                    DiagnosticLogger.Info("Playback", "QQ 官方出链失败，按设置转音源脚本");
                }
            }
            var strategy = _settings.PlaybackSwitchStrategy;
            var requested = quality switch { AudioQuality.Standard => "128k", AudioQuality.ExHigh => "320k", AudioQuality.Lossless => "flac", _ => "flac24bit" };
            var scripts = _lxScripts.Scripts.Where(s => s.Metadata.Enabled).OrderBy(s => s.Metadata.Order).ToArray();
            var orderedPlatforms = new[] { track.LXSourceId }.Concat(_settings.PlaybackPlatformOrder).Distinct(StringComparer.Ordinal).ToArray();
            var resolved = await _lxPlayback.ResolveStrategyAsync(track, requested, strategy, orderedPlatforms,
                _settings.AutoSwitchSource, _settings.AutoSwitchPlatform,
                async (platform, _, token) =>
                {
                    var (found, _) = await _catalogSearch.SearchAsync(platform, $"{track.Name} {track.Artists}", 10, token);
                    return found.FirstOrDefault(candidate => PlaybackFallbackService.IsConfidentSameTrack(track, candidate));
                }, ct);
            var hit = resolved.Attempts.LastOrDefault(a => a.Url != null);
            _actualLxScriptName = hit?.ScriptName;
            _actualLxScriptId = scripts.FirstOrDefault(s => s.Metadata.Name == hit?.ScriptName)?.Metadata.Id;
            var actualQuality = resolved.ActualQuality switch { "128k" => AudioQuality.Standard, "320k" => AudioQuality.ExHigh, "flac" => AudioQuality.Lossless, "flac24bit" => AudioQuality.HiRes, _ => (AudioQuality?)null };
            if (resolved.ResolvedTrack != null && resolved.ResolvedTrack.LXSourceId != track.LXSourceId)
            {
                _actualResolvedTrack = resolved.ResolvedTrack;
                _actualLxPlatform = resolved.ResolvedTrack.LXSourceId;
                ShowToast($"已切换到 {CatalogSearchService.DisplayName(_actualLxPlatform)} 平台");
            }
            var strategyError = resolved.Error;
            if (strategyError != null && resolved.Attempts.Count > 0) strategyError += "：" + string.Join("；", resolved.Attempts.Select(a => $"{a.ScriptName} {a.Error}"));
            return (resolved.Url, actualQuality, strategyError);
        }

        // Legacy tracks restored from old startup queue only. New searches and playback use LX catalog.
        if (track.Source == MusicSource.QQ)
        {
            var (qqUrl, qqActual, qqErr) = await _qq.GetSongUrlAsync(track.ExternalId, quality, track.MediaMid, ct);
            return (qqUrl, qqActual, qqErr);
        }

        var (url, level, _) = await _api.GetSongUrlAsync(track.Id, quality, ct);
        return (url, AudioQualityExtensions.FromApiLevel(level), null);
    }

    private TrackItem? _actualResolvedTrack;
    private string? _actualLxPlatform;
    private static bool SameTrack(TrackItem a, TrackItem b)
    {
        return PlaybackFallbackService.IsConfidentSameTrack(a, b);
    }

    private async Task<(string? Url, AudioQuality? ActualQuality, string? Error)> ResolveLxScriptAsync(TrackItem track, AudioQuality quality, CancellationToken ct)
    {
        try
        {
            string requested = quality switch { AudioQuality.Standard => "128k", AudioQuality.ExHigh => "320k", AudioQuality.Lossless => "flac", _ => "flac24bit" };
            var (url, actual, error, attempts) = await _lxPlayback.ResolveAsync(track, requested, ct);
            var hit = attempts.LastOrDefault(x => x.Url != null);
            _actualLxScriptName = hit?.ScriptName;
            _actualLxScriptId = hit == null ? null : _lxScripts.Scripts.FirstOrDefault(s => s.Metadata.Name == hit.ScriptName)?.Metadata.Id;
            var actualQuality = actual switch { "128k" => AudioQuality.Standard, "320k" => AudioQuality.ExHigh, "flac" => AudioQuality.Lossless, "flac24bit" => AudioQuality.HiRes, _ => (AudioQuality?)null };
            if (error != null && attempts.Count > 0)
                error += "：" + string.Join("；", attempts.Select(a => $"{a.ScriptName} {a.Error}"));
            return (url, actualQuality, error);
        }
        catch (Exception ex) { DiagnosticLogger.Info("LXScript", $"脚本解析失败：{ex.GetType().Name}"); return (null, null, "洛雪音源解析失败"); }
    }

    private async void SwitchPlaybackSource_Click(object sender, RoutedEventArgs e)
    {
        if (_player.CurrentTrack is not TrackItem track || string.IsNullOrWhiteSpace(track.LXSourceId))
        { ShowToast("当前歌曲不支持切换洛雪音源"); return; }
        var available = _lxScripts.Scripts.Where(s => s.Metadata.Enabled && s.Metadata.Sources.Contains(track.LXSourceId, StringComparer.Ordinal)).ToArray();
        if (available.Length < 2) { ShowToast("当前平台至少需要两个已启用音源才能切换"); return; }
        var cts = _playTrackCts;
        if (cts == null || cts.IsCancellationRequested) return;
        var resumeAt = _player.Position;
        var wasPlaying = _player.IsPlaying;
        try
        {
            var (url, quality, error, attempts) = await _lxPlayback.ResolveAsync(track,
                GetPreferredQuality(track.Source) switch { AudioQuality.Standard => "128k", AudioQuality.ExHigh => "320k", AudioQuality.Lossless => "flac", _ => "flac24bit" },
                cts.Token, _actualLxScriptId);
            if (cts.IsCancellationRequested || _player.CurrentTrack?.Id != track.Id) return;
            if (string.IsNullOrWhiteSpace(url))
            { ShowToast(error + (attempts.Count > 0 ? "：" + string.Join("；", attempts.Select(a => $"{a.ScriptName} {a.Error}")) : "")); return; }
            var hit = attempts.LastOrDefault(a => a.Url != null);
            _actualLxScriptName = hit?.ScriptName;
            _actualLxScriptId = hit == null ? null : available.FirstOrDefault(s => s.Metadata.Name == hit.ScriptName)?.Metadata.Id;
            _actualQualityTrackId = track.Id;
            _actualTrackQuality = quality switch { "128k" => AudioQuality.Standard, "320k" => AudioQuality.ExHigh, "flac" => AudioQuality.Lossless, "flac24bit" => AudioQuality.HiRes, _ => null };
            _player.SwitchQualityKeepingPosition(track, url, resumeAt, wasPlaying);
            UpdateQualityBadgeTexts();
            ShowToast($"已切换到{_actualLxScriptName ?? "新音源"} · {_actualTrackQuality?.ToBadgeText(track.Source) ?? "音质未知"}");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { ShowToast($"切换音源失败：{ex.Message}"); }
    }

    private async Task ResumePositionWithRetryAsync(TrackItem track, TimeSpan position, CancellationToken ct)
    {
        // 起播瞬间流可能还没打开，seek 会静默失败；重试直到位置真正跳过去
        for (int i = 0; i < 10 && !ct.IsCancellationRequested; i++)
        {
            await Task.Delay(i == 0 ? 400 : 700, ct).ConfigureAwait(true);
            if (_player.CurrentTrack?.CatalogTrackKey != track.CatalogTrackKey) return;
            if (Math.Abs((_player.Position - position).TotalSeconds) < 3)
            {
                ShowToast($"已恢复到上次进度 {FormatTime(position)}");
                return;
            }
            _player.Seek(position);
        }
    }

    private async Task PlayTrackAsync(TrackItem track)
    {
        HideWorkspace();
        if (string.IsNullOrWhiteSpace(track.LXSourceId))
        {
            // 账号歌单/收藏等官方列表的歌曲不带洛雪标识，按来源自动补齐再解析
            switch (track.Source)
            {
                case MusicSource.Netease:
                    track.LXSourceId = "wy";
                    track.LXTrackId = track.Id.ToString();
                    track.NeteaseIdForFavorite = track.Id;
                    break;
                case MusicSource.QQ when !string.IsNullOrWhiteSpace(track.ExternalId):
                    track.LXSourceId = "tx";
                    track.LXTrackId = track.ExternalId;
                    break;
                default:
                    ShowToast("该歌曲缺少可解析的歌曲标识，无法播放");
                    return;
            }
        }

        // Report previous track's actual listen duration to NetEase if played >= 15s
        ReportCurrentTrackDurationIfNeeded();

        _playTrackCts?.Cancel();
        _playTrackCts?.Dispose();
        _playTrackCts = new CancellationTokenSource();
        var cts = _playTrackCts;
        var ct = cts.Token;
        _scrobbledTrackId = 0;

        try
        {
            // Immediately sync UI text; artwork/lyrics start here so they still run in parallel
            // with the audio-URL request, but they are inside try so nothing escapes to async void.
            OnTrackChanged(track);
            var artworkTask = LoadArtworkAndAmbientAsync(track, ct);
            var lyricsTask = LoadLyricsAsync(track, ct);

            // 若下一首已预打开则直接等 PlayUrl 原子互换（省去同步 Close 阻塞）；否则立刻静音卸载旧曲。
            if (!_player.HasPreloadedTrack(track.Id))
                _player.StopImmediatelyForSwitch();

            var targetQuality = GetPreferredQuality(track.Source);
            var (url, actualQuality, sourceError) = await ResolvePlayUrlAsync(track, targetQuality, ct);
            if (ct.IsCancellationRequested)
                return;

            for (int retry = 0; !string.IsNullOrWhiteSpace(url) && retry < 3; retry++)
            {
                if (PlaybackFallbackService.IsTrialUrl(url))
                {
                    url = null;
                    sourceError = "该音源只返回试听片段";
                }
                else break;
                if (retry < 2)
                {
                    var retried = await ResolvePlayUrlAsync(track, targetQuality, ct);
                    url = retried.Url; actualQuality = retried.ActualQuality; sourceError = retried.Error;
                }
            }

            if (string.IsNullOrEmpty(url))
            {
                ShowToast(sourceError ?? $"《{track.Name}》暂无可用播放地址（可能需要 VIP 或版权受限）");
                return;
            }

            if (_actualResolvedTrack != null)
            {
                track = _actualResolvedTrack;
                _actualResolvedTrack = null;
                OnTrackChanged(track);
            }

            _actualQualityTrackId = track.Id;
            _actualTrackQuality = actualQuality;
            UpdateQualityBadgeTexts();

            if (_player.NetworkStreamingUnsupported)
            {
                await PlayFromBufferAsync(track, url, cts, ct);
            }
            else
            {
            // 单一常开 WASAPI 流直接起播（零磁盘写入）；下一首的直链解析与 256KB Range + 0.5s PCM 预解码
            // 由 AudioPlayerService 在本曲剩余 ~14 秒时按需触发（防防盗链过期、内存增量 < 1MB）！
            _player.PlayUrl(track, url, isLocalFile: false, fadeInMs: 0);
            if (_isRoamingMode)
                _ = FetchMoreRoamTracksIfNeededAsync();
            }

            if (_pendingResume is { } pending && pending.TrackKey == track.CatalogTrackKey)
            {
                _pendingResume = null;
                _ = ResumePositionWithRetryAsync(track, pending.Position, ct);
            }

            // 封面/歌词失败绝不该变成未处理异常
            await Task.WhenAll(artworkTask, lyricsTask);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            ShowToast($"播放出错：{ex.Message}");
        }
    }

    /// <summary>
    /// 提前把下一首的播放地址取好，切歌时直接命中缓存，做到"点了就切"。
    /// 失败无所谓，真正播放时会重新解析。
    /// </summary>
    /// <summary>
    /// 模块 2 & 3：当前曲目剩余 ~14 秒时按需延迟拉取下一首直链，并交由 GaplessAudioEngine 做
    /// 256KB HTTP Range 预取 + 0.5s PCM 预解码；若遇到无版权/VIP 空链自动顺延尝试再下一首，防止断流。
    /// </summary>
    private async Task PrefetchNextTrackWithSkipAsync(TrackItem initialNext)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            for (int offset = 1; offset <= 3; offset++)
            {
                var candidate = offset == 1 ? initialNext : _player.PeekNextTrack(offset);
                if (candidate == null) return;
                if (_player.HasPreloadedTrack(candidate.Id)) return;

                var quality = GetPreferredQuality(candidate.Source);
                var (url, actualQ, _) = await ResolvePlayUrlAsync(candidate, quality, cts.Token);
                if (PlaybackFallbackService.IsTrialUrl(url)) continue;
                if (!string.IsNullOrEmpty(url))
                {
                    _prefetchedUrl = (candidate.Id, quality, url, actualQ, DateTime.UtcNow);
                    _player.PreloadNextUrl(candidate.Id, url, isLocalFile: false);
                    return;
                }
            }
        }
        catch { }
    }

    private async Task PrefetchNextTrackUrlAsync()
    {
        var next = _player.PeekNextTrack();
        if (next == null)
            return;

        var quality = GetPreferredQuality(next.Source);
        if (_prefetchedUrl is { } cached && cached.Id == next.Id && cached.Quality == quality)
            return;

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            var (url, actualQ, _) = await ResolvePlayUrlAsync(next, quality, cts.Token);
            if (string.IsNullOrEmpty(url) || PlaybackFallbackService.IsTrialUrl(url))
                return;

            _prefetchedUrl = (next.Id, quality, url, actualQ, DateTime.UtcNow);

            // 稍微延后 600ms 再在后台预打开下一首，避免和当前切歌动画/渲染抢占同一帧 UI 线程
            await Task.Delay(600, cts.Token);
            if (!_player.NetworkStreamingUnsupported)
            {
                _player.PreloadNextUrl(next.Id, url, isLocalFile: false);
            }
        }
        catch { }
    }

    /// <summary>
    /// 真·无缝切歌回调：音频已在 AudioPlayerService 内部零延迟切换并起播，
    /// 这里只负责同步封面、歌词、队列高亮并继续预加载再下一首。
    /// </summary>
    private async Task OnGaplessTrackAdvancedAsync(TrackItem track)
    {
        _playTrackCts?.Cancel();
        _playTrackCts?.Dispose();
        _playTrackCts = new CancellationTokenSource();
        var ct = _playTrackCts.Token;
        _scrobbledTrackId = 0;

        try
        {
            if (_isQueueOpen)
                RefreshQueueList();

            var artworkTask = LoadArtworkAndAmbientAsync(track, ct);
            var lyricsTask = LoadLyricsAsync(track, ct);
            if (_isRoamingMode)
                _ = FetchMoreRoamTracksIfNeededAsync();

            await Task.WhenAll(artworkTask, lyricsTask);
        }
        catch (OperationCanceledException) { }
        catch { }
    }

    /// <summary>本地缓冲：曲目 id → 已下好的临时音频文件。</summary>
    private readonly Dictionary<long, string> _bufferedAudio = [];

    private Task? _audioPrefetchTask;
    private CancellationTokenSource? _audioPrefetchCts;
    private long _audioPrefetchId;

    /// <summary>
    /// 用「下载到临时文件再播放」的方式起播。WMP 网络流不可用的机器会一直走这条路。
    /// 命中预下载就算秒开；没命中才提示一次缓冲。
    /// </summary>
    private async Task PlayFromBufferAsync(TrackItem track, string url, CancellationTokenSource? cts, CancellationToken ct)
    {
        string? file = null;

        if (_bufferedAudio.TryGetValue(track.Id, out var cached) && File.Exists(cached))
        {
            file = cached;
        }
        else if (_audioPrefetchTask is { } pending && _audioPrefetchId == track.Id)
        {
            // 下一首的预下载刚好在进行：等它，比重新发起一次更快
            try { await pending.WaitAsync(ct); } catch { }
            if (_bufferedAudio.TryGetValue(track.Id, out var ready) && File.Exists(ready))
                file = ready;
        }

        if (file == null)
        {
            // LX/GD direct URLs are generic HTTP streams; only legacy QQ URLs need the QQ downloader.
            bool isQqUrl = string.IsNullOrWhiteSpace(track.LXSourceId) &&
                           track.Source == MusicSource.QQ &&
                           url.Contains("qq.com", StringComparison.OrdinalIgnoreCase);
            file = isQqUrl
                ? await _qq.DownloadAudioToTempFileAsync(url, track.Id, ct)
                : await _api.DownloadAudioToTempFileAsync(url, track.Id, ct);
        }

        if (ct.IsCancellationRequested || IsStaleFallback(track, cts))
            return;

        if (string.IsNullOrEmpty(file) || !File.Exists(file))
        {
            ShowToast($"《{track.Name}》缓冲失败，请检查网络");
            return;
        }

        var localFile = file;
        _bufferedAudio[track.Id] = localFile;
        TrimBufferedAudio(keepId: track.Id);
        _player.PlayUrl(track, localFile, isLocalFile: true, fadeInMs: 0);
        _ = PrefetchNextTrackAudioAsync();
        if (_isRoamingMode)
            _ = FetchMoreRoamTracksIfNeededAsync();
    }

    /// <summary>只留当前在放的那首（以及正在预下载的下一首），避免临时文件越攒越多。</summary>
    private void TrimBufferedAudio(long keepId)
    {
        foreach (var key in _bufferedAudio.Keys.ToList())
        {
            if (key == keepId || key == _audioPrefetchId)
                continue;

            var path = _bufferedAudio[key];
            _bufferedAudio.Remove(key);
            try { File.Delete(path); } catch { }
        }
    }

    /// <summary>
    /// 把下一首整首预先下载到本地临时文件，并直接用本地文件预打开到 _preloadPlayer。
    /// 彻底消除网络流暂停后的二次重缓冲音频卡顿，连听专辑和手动切下一首都能如本地 SSD 般丝滑！
    /// </summary>
    private async Task PrefetchNextTrackAudioAsync()
    {
        var next = _player.PeekNextTrack();
        if (next == null)
            return;

        if (_bufferedAudio.TryGetValue(next.Id, out var existing) && File.Exists(existing))
        {
            _player.PreloadNextUrl(next.Id, existing, isLocalFile: true);
            return;
        }

        if (_audioPrefetchId == next.Id && _audioPrefetchTask is { IsCompleted: false })
            return;

        _audioPrefetchCts?.Cancel();
        _audioPrefetchCts?.Dispose();
        _audioPrefetchCts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var ct = _audioPrefetchCts.Token;
        var quality = GetPreferredQuality(next.Source);

        _audioPrefetchId = next.Id;
        _audioPrefetchTask = Task.Run(async () =>
        {
            try
            {
                // 稍微避开当前歌曲起播前 2.5 秒的带宽峰值，随即全速把下一首预缓存到本地 SSD
                await Task.Delay(TimeSpan.FromMilliseconds(2500), ct);

                var (url, _, _) = await ResolvePlayUrlAsync(next, quality, ct);
                if (string.IsNullOrEmpty(url) || ct.IsCancellationRequested)
                    return;

                var file = next.Source == MusicSource.QQ
                    ? await _qq.DownloadAudioToTempFileAsync(url, next.Id, ct)
                    : await _api.DownloadAudioToTempFileAsync(url, next.Id, ct);
                if (!string.IsNullOrEmpty(file) && File.Exists(file) && !ct.IsCancellationRequested)
                {
                    _ = Dispatcher.BeginInvoke(() =>
                    {
                        _bufferedAudio[next.Id] = file;
                        if (_player.PeekNextTrack()?.Id == next.Id)
                            _player.PreloadNextUrl(next.Id, file, isLocalFile: true);
                    });
                }
            }
            catch { }
        }, ct);
    }

    /// <summary>
    /// 判断一次降级播放是否已经过期：用户切歌、或新的播放请求已经取代了它。
    /// 不做过期校验的话，上一首的降级任务会在几十秒后把旧歌重新推回播放器。
    /// </summary>
    private bool IsStaleFallback(TrackItem track, CancellationTokenSource? cts)
    {
        if (!ReferenceEquals(cts, _playTrackCts))
            return true;
        if (cts?.IsCancellationRequested == true)
            return true;
        // CurrentTrack 已经换成别的歌（例如用户点了另一首）→ 本次降级作废
        return _player.CurrentTrack is TrackItem current && current.Id != track.Id;
    }

    /// <summary>
    /// Automatic compatibility fallback when a machine's Windows Media Player network/codec stack
    /// fails to stream directly (e.g. proxy/TLS mismatch or missing FLAC/AAC codec).
    /// </summary>
    private async Task FallbackPlayViaLocalDownloadAsync(TrackItem track, string failedUrl)
    {
        var cts = _playTrackCts;
        var ct = cts?.Token ?? CancellationToken.None;
        try
        {
            if (ct.IsCancellationRequested || IsStaleFallback(track, cts))
                return;

            // 保持当前音质，不再降级到 128k：网络流打不开多半是本机 WMP 的问题，
            // 下载下来的同一份文件（哪怕是 flac）用 Media Foundation 是可以正常解码的。
            await PlayFromBufferAsync(track, failedUrl, cts, ct);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            ShowToast($"缓冲播放失败：{ex.Message}");
        }
    }

    private async Task LoadArtworkAndAmbientAsync(TrackItem track, CancellationToken ct)
    {
        // Fast path 1: 0ms switch if 400px cover is already in RAM
        var bmp = _imageCache.TryGetCached(track.CoverUrl, 400);
        if (bmp == null)
        {
            // Fast path 2: Immediately show already-loaded 64px list thumbnail on mini bar;
            // keep previous HD cover on BigCoverImage while lyrics view is open so crossfade is seamless!
            var thumb = _imageCache.TryGetCached(track.CoverUrl, 64);
            if (thumb != null)
            {
                MiniCoverImage.Source = thumb;
                if (!_isLyricsViewOpen)
                    BigCoverImage.Source = thumb;
            }
            bmp = await _imageCache.GetImageAsync(track.CoverUrl, 400, ct);
        }
        if (ct.IsCancellationRequested || bmp == null)
            return;

        // Share single 400px bitmap for both mini and big covers with Apple Music crossfade + zoom-glide transition
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        MiniCoverImage.Source = bmp;
        MiniCoverImage.BeginAnimation(OpacityProperty, new DoubleAnimation(0.55, 1.0, TimeSpan.FromMilliseconds(220)) { EasingFunction = ease });

        if (_isLyricsViewOpen && BigCoverImage.Source != null && !ReferenceEquals(BigCoverImage.Source, bmp))
        {
            BigCoverPrevImage.Source = BigCoverImage.Source;
            var prevFade = new DoubleAnimation(1.0, 0.0, TimeSpan.FromMilliseconds(360)) { EasingFunction = ease };
            prevFade.Completed += (_, _) =>
            {
                if (ReferenceEquals(BigCoverImage.Source, bmp))
                    BigCoverPrevImage.Source = null;
            };
            BigCoverPrevImage.BeginAnimation(OpacityProperty, prevFade);
            var prevShrink = new DoubleAnimation(1.0, 0.94, TimeSpan.FromMilliseconds(360)) { EasingFunction = ease };
            BigCoverPrevScale.BeginAnimation(ScaleTransform.ScaleXProperty, prevShrink);
            BigCoverPrevScale.BeginAnimation(ScaleTransform.ScaleYProperty, prevShrink);

            BigCoverImage.Source = bmp;
            BigCoverImage.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(340)) { EasingFunction = ease });
            var nextZoom = new DoubleAnimation(0.93, 1.0, TimeSpan.FromMilliseconds(420))
            {
                EasingFunction = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.16 }
            };
            BigCoverNextScale.BeginAnimation(ScaleTransform.ScaleXProperty, nextZoom);
            BigCoverNextScale.BeginAnimation(ScaleTransform.ScaleYProperty, nextZoom);
            BigCoverNextTranslate.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(14.0, 0.0, TimeSpan.FromMilliseconds(360)) { EasingFunction = ease });
        }
        else
        {
            BigCoverPrevImage.Source = null;
            BigCoverPrevImage.Opacity = 0;
            BigCoverImage.Source = bmp;
            BigCoverImage.BeginAnimation(OpacityProperty, new DoubleAnimation(0.55, 1.0, TimeSpan.FromMilliseconds(280)) { EasingFunction = ease });
        }

        var (palette, softMesh) = await Task.Run(() => (ColorExtractor.Extract(bmp), CreateSoftMeshBitmap(bmp)), ct);
        if (!ct.IsCancellationRequested)
        {
            if (softMesh != null)
            {
                _lastSoftMeshBitmap = softMesh;
                ApplyLyricsMeshWithCrossfade(softMesh);
            }
            AnimateAmbientPalette(palette);
            PreloadNextTrackCover();
        }
    }

    /// <summary>切歌时让歌词页封面流光背景平滑交叉淡入淡出（650ms），避免生硬闪切。</summary>
    private void ApplyLyricsMeshWithCrossfade(System.Windows.Media.Imaging.BitmapSource newMesh)
    {
        var oldMesh = LyricsMeshImage1.Source;
        if (oldMesh != null && !ReferenceEquals(oldMesh, newMesh) && _isLyricsViewOpen)
        {
            LyricsMeshPrevImage.Source = oldMesh;
            LyricsMeshPrevImage.BeginAnimation(OpacityProperty, null);
            LyricsMeshPrevImage.Opacity = 0.92;

            LyricsMeshImage1.Source = newMesh;
            LyricsMeshImage2.Source = newMesh;

            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            var dur = TimeSpan.FromMilliseconds(650);

            LyricsMeshImage1.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, 0.92, dur) { EasingFunction = ease });
            LyricsMeshImage2.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, 0.58, dur) { EasingFunction = ease });

            var prevFade = new DoubleAnimation(0.92, 0.0, dur) { EasingFunction = ease };
            prevFade.Completed += (_, _) =>
            {
                if (ReferenceEquals(LyricsMeshImage1.Source, newMesh))
                    LyricsMeshPrevImage.Source = null;
            };
            LyricsMeshPrevImage.BeginAnimation(OpacityProperty, prevFade);
        }
        else
        {
            LyricsMeshPrevImage.BeginAnimation(OpacityProperty, null);
            LyricsMeshPrevImage.Source = null;
            LyricsMeshPrevImage.Opacity = 0;
            LyricsMeshImage1.BeginAnimation(OpacityProperty, null);
            LyricsMeshImage2.BeginAnimation(OpacityProperty, null);
            LyricsMeshImage1.Opacity = 0.92;
            LyricsMeshImage2.Opacity = 0.58;
            LyricsMeshImage1.Source = newMesh;
            LyricsMeshImage2.Source = newMesh;
        }
    }

    private void PreloadNextTrackCover()
    {
        var queue = _player.Queue;
        var cur = _player.CurrentTrack;
        if (queue.Count <= 1 || cur == null)
            return;

        int idx = -1;
        for (int i = 0; i < queue.Count; i++)
        {
            if (queue[i].Id == cur.Id) { idx = i; break; }
        }
        if (idx >= 0)
        {
            // 仅预加载下一首的 400px 封面（与实际播放 decodeSize 一致，命中率 100%，不浪费重复解码）
            var nextTrack = queue[(idx + 1) % queue.Count];
            if (!string.IsNullOrEmpty(nextTrack.CoverUrl))
                _ = _imageCache.GetImageAsync(nextTrack.CoverUrl, 400);
        }
    }

    private bool _lyricsReleased;

    /// <summary>最小化时丢掉歌词列表（纯文本，恢复窗口时重新解析几乎无感）。</summary>
    private void ReleaseLyricsCache()
    {
        if (_lyrics.Count == 0 && !_lyricsBound)
            return;

        _lyrics = [];
        _lyricsBound = false;
        LyricsItemsControl.ItemsSource = null;
        _lyricsReleased = true;
        _activeLyricIndex = -1;
        NoLyricsText.Visibility = Visibility.Collapsed;
        UpdateLyricsTranslationVisual();
        LyricsScrollViewer.ScrollToVerticalOffset(0);
    }

    private void ReloadLyricsIfReleased()
    {
        if (!_lyricsReleased)
            return;

        _lyricsReleased = false;
        if (_player.CurrentTrack is TrackItem track)
            _ = LoadLyricsAsync(track, _playTrackCts?.Token ?? CancellationToken.None);
    }

    private void BindLyricsToVisualTree()
    {
        _lyricsBound = true;
        _activeLyricIndex = -1;
        _currentLyricOffset = 0;
        _targetLyricOffset = 0;
        LyricsScrollViewer.ScrollToVerticalOffset(0);

        if (_lyrics.Count == 0)
        {
            LyricsItemsControl.ItemsSource = null;
            NoLyricsText.Text = "暂无歌词";
            NoLyricsText.Visibility = Visibility.Visible;
        }
        else
        {
            NoLyricsText.Visibility = Visibility.Collapsed;
            // 一次性整表绑定，避免逐条 ObservableCollection.Add 触发上百次 UI 树重排
            LyricsItemsControl.ItemsSource = _lyrics;
        }
    }

    private async Task LoadLyricsAsync(TrackItem track, CancellationToken ct)
    {
        List<LyricLine> lines;
        if (!string.IsNullOrWhiteSpace(track.LXSourceId))
        {
            if (track.LXSourceId == "wy" && long.TryParse(track.LXTrackId, out long neteaseId))
                lines = await _api.GetLyricsAsync(neteaseId, ct);
            else if (track.LXSourceId == "tx")
                lines = await _qq.GetLyricsAsync(track.LXTrackId, 0, ct);
            else
                lines = [];
        }
        else
        {
            lines = track.Source == MusicSource.QQ
                ? await _qq.GetLyricsAsync(track.ExternalId, track.Id < 0 ? -track.Id : 0, ct)
                : await _api.GetLyricsAsync(track.Id, ct);
        }
        if (ct.IsCancellationRequested) return;

        _lyricsReleased = false;
        foreach (var line in lines)
            line.ShowTranslation = _settings.ShowLyricsTranslation;
        _lyrics = lines;
        _lyricsBound = false;
        _activeLyricIndex = -1;
        UpdateLyricsTranslationVisual();

        // 只有在歌词页打开时才立即构建歌词 UI 树；未打开时零开销缓存，彻底消除切歌瞬间卡顿！
        if (_isLyricsViewOpen)
            BindLyricsToVisualTree();

        if (_desktopLyricsWindow?.IsVisible == true)
            SyncDesktopLyricsContent(reloadList: true);
    }

    private void LyricsTranslationBtn_Click(object sender, RoutedEventArgs e)
    {
        _settings.ShowLyricsTranslation = !_settings.ShowLyricsTranslation;
        AppSettingsService.Save(_settings);

        bool show = _settings.ShowLyricsTranslation;
        foreach (var line in _lyrics)
            line.ShowTranslation = show;

        UpdateLyricsTranslationVisual();
        if (_desktopLyricsWindow?.IsVisible == true)
            SyncDesktopLyricsContent(reloadList: false);

        // 展开/收起译文会改变行高，布局完成后平滑把当前唱到的那一句重新居中
        if (_isLyricsViewOpen && _activeLyricIndex >= 0)
        {
            int idx = _activeLyricIndex;
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
            {
                if (_isLyricsViewOpen && idx >= 0 && idx < _lyrics.Count)
                    ScrollLyricToCenter(idx);
            });
        }
    }

    private void UpdateLyricsTranslationVisual()
    {
        if (LyricsTranslationBtn == null || LyricsTranslationBtnText == null)
            return;

        bool hasAnyTranslation = _lyrics.Any(l => l.HasTranslation);
        LyricsTranslationBtn.Visibility = hasAnyTranslation ? Visibility.Visible : Visibility.Collapsed;
        if (!hasAnyTranslation)
            return;

        bool show = _settings.ShowLyricsTranslation;
        LyricsTranslationBtnText.Text = "译";
        if (show)
        {
            LyricsTranslationBtn.Background = BrushGlassPillOnBg;
            LyricsTranslationBtn.BorderBrush = BrushGlassPillOnBorder;
            LyricsTranslationBtnText.Foreground = Brushes.White;
            LyricsTranslationBtn.ToolTip = "歌词翻译：已开启（点击切换为仅原文）";
        }
        else
        {
            LyricsTranslationBtn.Background = BrushGlassPillOffBg;
            LyricsTranslationBtn.BorderBrush = BrushGlassPillOffBorder;
            LyricsTranslationBtnText.Foreground = BrushGlassPillOffFg;
            LyricsTranslationBtn.ToolTip = "歌词翻译：已关闭（点击开启译文）";
        }
    }

    private void SyncPlayingFlags(IEnumerable<TrackItem> tracks)
    {
        var curId = _player.CurrentTrack?.Id ?? 0;
        foreach (var t in tracks)
            t.IsPlaying = curId != 0 && t.Id == curId;
    }

    private void OnTrackChanged(TrackItem track)
    {
        if (_lastUiTrackId == track.Id)
            return;
        _lastUiTrackId = track.Id;
        SyncPlayingFlags(_allTracksInView);
        _smtc?.UpdateTrack(track.Name, track.Artists, track.Album, track.CoverUrl);
        MiniTitleText.Text = track.Name;
        MiniArtistPlaceholder.Visibility = Visibility.Collapsed;
        MiniArtistsControl.ItemsSource = track.ArtistList;
        BigTitleText.Text = track.Name;
        BigArtistsControl.ItemsSource = track.ArtistList;

        bool hasAlbum = !string.IsNullOrWhiteSpace(track.Album);
        BigAlbumSeparator.Visibility = hasAlbum ? Visibility.Visible : Visibility.Collapsed;
        BigAlbumText.Visibility = hasAlbum ? Visibility.Visible : Visibility.Collapsed;
        BigAlbumText.Text = track.Album;
        UpdateBigLikeVisual(track);
        UpdateQualityBadgeTexts();
        LyricsTranslationBtn.Visibility = Visibility.Collapsed;

        Title = $"{track.Name} - {track.Artists} | PureTune";

        // Smooth text fade transition on track switch
        var fade = new DoubleAnimation(0.25, 1.0, TimeSpan.FromMilliseconds(260));
        MiniTitleText.BeginAnimation(OpacityProperty, fade);
        BigTitleText.BeginAnimation(OpacityProperty, fade);

        _desktopLyricIndex = -1;
        if (_desktopLyricsWindow?.IsVisible == true)
        {
            _desktopLyricsWindow.SetLyricsList([], track);
            _desktopLyricsWindow.UpdateActiveLine(-1, null);
        }
    }

    private void OnPlayStateChanged(bool isPlaying)
    {
        _smtc?.UpdatePlaybackState(isPlaying);
        _desktopLyricsWindow?.SetPlayState(isPlaying);
        var iconKey = isPlaying ? "IconPauseGeometry" : "IconPlayGeometry";
        if (Application.Current.Resources[iconKey] is Geometry geom)
        {
            PlayPauseIcon.Data = geom;
            PlayPauseIcon.Margin = isPlaying ? new Thickness(0) : new Thickness(1.5, 0, 0, 0);
            BigPlayPauseIcon.Data = geom;
            BigPlayPauseIcon.Margin = isPlaying ? new Thickness(0) : new Thickness(2, 0, 0, 0);
        }

        // Apple Music signature artwork spring scale on play/pause (skip hidden animation clock when lyrics view is closed)
        var targetScale = isPlaying ? 1.0 : 0.90;
        if (_isLyricsViewOpen)
        {
            var anim = new DoubleAnimation(targetScale, TimeSpan.FromMilliseconds(420))
            {
                EasingFunction = SharedBackEaseOut
            };
            BigCoverScale.BeginAnimation(ScaleTransform.ScaleXProperty, anim);
            BigCoverScale.BeginAnimation(ScaleTransform.ScaleYProperty, anim);
            if (isPlaying)
                StartCoverRhythm();
        }
        else
        {
            BigCoverScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            BigCoverScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            BigCoverScale.ScaleX = targetScale;
            BigCoverScale.ScaleY = targetScale;
        }
    }

    private DateTime _lastPositionSaveUtc = DateTime.MinValue;
    private long _trialCheckTrackId;
    private bool _trialRetrying;
    private void OnPositionUpdated(TimeSpan pos, TimeSpan dur)
    {
        if (_player.CurrentTrack is TrackItem active && active.DurationMs > 90000
            && _player.DecodedStreamDuration > TimeSpan.Zero
            && PlaybackFallbackService.IsTrialDuration(_player.DecodedStreamDuration.TotalSeconds, active.DurationMs)
            && _trialCheckTrackId != active.Id && !_trialRetrying)
        {
            _trialCheckTrackId = active.Id;
            _trialRetrying = true;
            _ = RetryTrialPlaybackAsync(active);
        }
        if (_player.CurrentTrack is TrackItem playingTrack && pos.TotalSeconds > 3
            && DateTime.UtcNow - _lastPositionSaveUtc > TimeSpan.FromSeconds(5))
        {
            _lastPositionSaveUtc = DateTime.UtcNow;
            _settings.LastPositionSeconds = pos.TotalSeconds;
            _settings.LastPositionTrackKey = playingTrack.CatalogTrackKey;
            AppSettingsService.Save(_settings);
            _smtc?.UpdateTimeline(pos, dur);
        }

        if (WindowState == WindowState.Minimized)
        {
            if (_desktopLyricsWindow?.IsVisible == true)
                UpdateDesktopLyricPosition(pos);
            return;
        }

        if (!_isDraggingSlider && dur.TotalSeconds > 0)
        {
            _currentProgressRatio = Math.Clamp(pos.TotalSeconds / dur.TotalSeconds, 0.0, 1.0);
            UpdateProgressBarVisuals(_currentProgressRatio);
        }

        // 20Hz tick 里只在“秒”变化时才写 Text：每 50ms 写 4 个 TextBlock 会让排版反复重算。
        var totStr = FormatTime(dur);
        if (totStr != _lastTotalTimeText)
        {
            _lastTotalTimeText = totStr;
            TotalTimeText.Text = totStr;
            BigTotalTimeText.Text = totStr;
        }

        int sec = (int)pos.TotalSeconds;
        if (sec != _lastProgressSecond)
        {
            _lastProgressSecond = sec;
            var curStr = FormatTime(pos);
            CurrentTimeText.Text = curStr;
            if (_isLyricsViewOpen)
                BigCurrentTimeText.Text = curStr;
        }

        if (_isLyricsViewOpen)
        {
            UpdateActiveLyric(pos);
        }

        if (_desktopLyricsWindow?.IsVisible == true)
        {
            UpdateDesktopLyricPosition(pos);
        }
    }

    private async Task RetryTrialPlaybackAsync(TrackItem track)
    {
        try
        {
            _player.StopImmediatelyForSwitch();
            for (int attempt = 0; attempt < 3; attempt++)
            {
                var ct = _playTrackCts?.Token ?? CancellationToken.None;
                var (url, quality, _) = await ResolvePlayUrlAsync(track, GetPreferredQuality(track.Source), ct);
                if (string.IsNullOrWhiteSpace(url) || PlaybackFallbackService.IsTrialUrl(url)) continue;
                if (_player.CurrentTrack?.Id != track.Id) return;
                _actualTrackQuality = quality; _actualQualityTrackId = track.Id;
                _player.PlayUrl(track, url, isLocalFile: false);
                return;
            }
            ShowToast("該音源只返回试听片段");
        }
        catch (OperationCanceledException) { }
        finally { _trialRetrying = false; }
    }

    private void UpdateProgressBarVisuals(double ratio)
    {
        // 用 RenderTransform 缩放代替每帧改 Width：改 Width 会触发父级重新测量/排布，
        // ScaleX 只影响渲染，且歌词页关闭时跳过隐藏大进度条写入，降低 20Hz 前台开销。
        ratio = Math.Clamp(ratio, 0.0, 1.0);
        if (MiniProgressScale != null) MiniProgressScale.ScaleX = ratio;
        if (_isLyricsViewOpen && BigProgressScale != null) BigProgressScale.ScaleX = ratio;
    }

    private void ProgressTrack_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateProgressBarVisuals(_currentProgressRatio);
    }

    private void UpdateActiveLyric(TimeSpan pos)
    {
        if (_lyrics.Count == 0)
            return;

        int newIndex = -1;
        for (int i = 0; i < _lyrics.Count; i++)
        {
            if (_lyrics[i].Time <= pos + TimeSpan.FromMilliseconds(120))
                newIndex = i;
            else
                break;
        }

        if (newIndex == _activeLyricIndex)
            return;

        int oldIndex = _activeLyricIndex;
        _activeLyricIndex = newIndex;

        // 只更新“可见窗口”内的行。以前每次换行都遍历全部歌词（几百行 × IsActive/IsPast/BlurRadius/LineOpacity），
        // BlurEffect 半径一变就要重新编译着色器，这是打开歌词页后掉帧的主因。
        bool useBlur = _settings.EnableLyricBlur && !_settings.UltraLowMemoryMode;
        int anchor = newIndex < 0 ? 0 : newIndex;
        int other = oldIndex < 0 ? 0 : oldIndex;
        int from = Math.Max(0, Math.Min(anchor, other) - 8);
        int to = Math.Min(_lyrics.Count - 1, Math.Max(anchor, other) + 8);

        for (int i = from; i <= to; i++)
        {
            int dist = newIndex < 0 ? 99 : Math.Abs(i - newIndex);
            _lyrics[i].IsActive = (i == newIndex);
            _lyrics[i].IsPast = (i < newIndex);

            _lyrics[i].BlurRadius = !useBlur ? 0.0 : dist switch
            {
                0 => 0.0,
                1 => 1.2,
                2 => 2.5,
                3 => 3.8,
                4 => 4.8,
                <= 6 => 5.5,
                _ => 0.0 // Off-screen lines use zero shader cost
            };

            _lyrics[i].LineOpacity = dist switch
            {
                0 => 1.0,
                1 => 0.50,
                2 => 0.34,
                3 => 0.24,
                _ => 0.16
            };
        }

        if (_isLyricsViewOpen && newIndex >= 0 && DateTime.UtcNow >= _manualScrollUntil)
        {
            ScrollLyricToCenter(newIndex);
        }
    }

    private void ScrollLyricToCenter(int index)
    {
        if (LyricsItemsControl.ItemContainerGenerator.ContainerFromIndex(index) is not FrameworkElement container)
            return;

        try
        {
            var transform = container.TransformToAncestor(LyricsScrollViewer);
            var point = transform.Transform(new Point(0, 0));
            // Position active lyric slightly below center-top (46% of lyric viewport) so it sits comfortably below the song title/artist
            double desiredOffset = LyricsScrollViewer.VerticalOffset + point.Y
                                   - (LyricsScrollViewer.ViewportHeight * 0.46)
                                   + (container.ActualHeight / 2.0);
            _targetLyricOffset = Math.Clamp(desiredOffset, 0, LyricsScrollViewer.ScrollableHeight);
            _currentLyricOffset = LyricsScrollViewer.VerticalOffset;
            StartSmoothScroll();
        }
        catch { }
    }

    private void StartSmoothScroll()
    {
        _isSmoothScrolling = true;
        _lastRenderTicks = Stopwatch.GetTimestamp();
        if (!_isRenderHooked)
        {
            _isRenderHooked = true;
            CompositionTarget.Rendering += OnCompositionRendering;
        }
    }

    private void StopSmoothScroll()
    {
        _isSmoothScrolling = false;
        if (_isRenderHooked)
        {
            _isRenderHooked = false;
            CompositionTarget.Rendering -= OnCompositionRendering;
        }
    }

    private void OnCompositionRendering(object? sender, EventArgs e)
    {
        if (!_isSmoothScrolling || !_isLyricsViewOpen)
        {
            StopSmoothScroll();
            return;
        }

        long now = Stopwatch.GetTimestamp();
        double dt = Math.Clamp((now - _lastRenderTicks) / (double)Stopwatch.Frequency, 0.001, 0.05);
        _lastRenderTicks = now;

        double diff = _targetLyricOffset - _currentLyricOffset;
        if (Math.Abs(diff) < 0.35)
        {
            _currentLyricOffset = _targetLyricOffset;
            LyricsScrollViewer.ScrollToVerticalOffset(_currentLyricOffset);
            StopSmoothScroll();
            return;
        }

        // Frame-rate independent exponential spring damping (identical silky curve on 60Hz / 120Hz / 144Hz!)
        double factor = 1.0 - Math.Exp(-9.5 * dt);
        _currentLyricOffset += diff * factor;
        LyricsScrollViewer.ScrollToVerticalOffset(_currentLyricOffset);
    }

    private void LyricsScrollViewer_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        StopSmoothScroll();
        _manualScrollUntil = DateTime.UtcNow.AddSeconds(3.5);
    }

    private void LyricLine_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is LyricLine line)
        {
            _manualScrollUntil = DateTime.MinValue;
            _player.Seek(line.Time);
        }
    }

    #endregion

    #region Immersive Lyrics View & Ambient Animations

    private void OpenLyricsView_Click(object sender, RoutedEventArgs e)
    {
        if (_isLyricsViewOpen) return;
        _isLyricsViewOpen = true;
        UpdateNavIndicators();
        ImmersiveLyricsLayer.Visibility = Visibility.Visible;
        BigCurrentTimeText.Text = CurrentTimeText.Text;
        if (BigProgressScale != null) BigProgressScale.ScaleX = _currentProgressRatio;

        // 打开时仅给大封面挂位图缓存（配合节拍律动零掉帧）；完全淡入后隐藏底层主壳体避免隐藏态 VisualBrush/BlurEffect 空耗 CPU
        ImmersiveLyricsLayer.CacheMode = null;
        BigCoverContainer.CacheMode = new BitmapCache();
        var openFade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(320)) { EasingFunction = SharedEaseOutCubic };
        openFade.Completed += (_, _) =>
        {
            if (_isLyricsViewOpen && !_isInLowPowerBackground)
                MainShellGrid.Visibility = Visibility.Hidden;
        };
        ImmersiveLyricsLayer.BeginAnimation(OpacityProperty, openFade);
        LyricsLayerTranslate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(48, 0, TimeSpan.FromMilliseconds(360)) { EasingFunction = SharedEaseOutCubic });

        if (_settings.EnableAmbientMotion && !_settings.UltraLowMemoryMode && Resources["AmbientGlowStoryboard"] is Storyboard sb)
        {
            sb.Begin(this, true);
            _ambientPaused = false;
        }

        StartCoverRhythm();

        if (!_lyricsBound)
            BindLyricsToVisualTree();
        UpdateActiveLyric(_player.Position);
        if (_activeLyricIndex >= 0)
        {
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, () => ScrollLyricToCenter(_activeLyricIndex));
        }

        SetImmersiveIdleState(false);
        _idleHideTimer.Stop();
        _idleHideTimer.Start();
    }

    private bool _isCoverFocusMode;

    private void BigCover_Click(object sender, MouseButtonEventArgs e)
    {
        if (!_isLyricsViewOpen)
            return;
        SetCoverFocusMode(!_isCoverFocusMode, animate: true);
    }

    private int _coverFocusAnimGen;

    /// <summary>纯享封面模式：点击封面平滑放大并居中，右侧歌词挂临时 BitmapCache 整张 GPU 淡出隐去，144fps 丝滑过渡。</summary>
    private void SetCoverFocusMode(bool enabled, bool animate)
    {
        _isCoverFocusMode = enabled;
        int animGen = ++_coverFocusAnimGen;
        double targetX = enabled ? ImmersiveContentGrid.ActualWidth * 0.27 : 0.0;
        double targetScale = enabled ? 1.18 : 1.0;
        double targetCtrlY = enabled ? 32.0 : 0.0;

        ImmersiveRightLyricsColumn.IsHitTestVisible = !enabled;
        LyricsTranslationBtn.IsHitTestVisible = !enabled;

        if (!animate)
        {
            ImmersiveRightLyricsColumn.CacheMode = null;
            ImmersiveLeftColumnTranslate.BeginAnimation(TranslateTransform.XProperty, null);
            ImmersiveLeftColumnTranslate.X = targetX;
            BigCoverFocusScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            BigCoverFocusScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            BigCoverFocusScale.ScaleX = targetScale;
            BigCoverFocusScale.ScaleY = targetScale;
            BigCoverAuraFocusScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            BigCoverAuraFocusScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            BigCoverAuraFocusScale.ScaleX = targetScale;
            BigCoverAuraFocusScale.ScaleY = targetScale;
            ImmersiveControlsTranslate.BeginAnimation(TranslateTransform.YProperty, null);
            ImmersiveControlsTranslate.Y = targetCtrlY;
            ImmersiveRightLyricsColumn.BeginAnimation(OpacityProperty, null);
            ImmersiveRightLyricsColumn.Opacity = enabled ? 0.0 : 1.0;
            ImmersiveLyricsTranslate.BeginAnimation(TranslateTransform.XProperty, null);
            ImmersiveLyricsTranslate.X = enabled ? 36.0 : 0.0;
            LyricsTranslationBtn.BeginAnimation(OpacityProperty, null);
            LyricsTranslationBtn.Opacity = enabled ? 0.0 : 1.0;
            return;
        }

        // 过渡期间为含多行 BlurEffect 的右侧歌词列挂载临时 BitmapCache，整列作为单张 GPU 纹理淡入淡出，彻底消除掉帧
        ImmersiveRightLyricsColumn.CacheMode = new BitmapCache();

        var dur = TimeSpan.FromMilliseconds(enabled ? 520 : 480);
        ImmersiveLeftColumnTranslate.BeginAnimation(TranslateTransform.XProperty,
            new DoubleAnimation(targetX, dur) { EasingFunction = SharedEaseOutExpo });
        BigCoverFocusScale.BeginAnimation(ScaleTransform.ScaleXProperty,
            new DoubleAnimation(targetScale, dur) { EasingFunction = SharedEaseOutExpo });
        BigCoverFocusScale.BeginAnimation(ScaleTransform.ScaleYProperty,
            new DoubleAnimation(targetScale, dur) { EasingFunction = SharedEaseOutExpo });
        BigCoverAuraFocusScale.BeginAnimation(ScaleTransform.ScaleXProperty,
            new DoubleAnimation(targetScale, dur) { EasingFunction = SharedEaseOutExpo });
        BigCoverAuraFocusScale.BeginAnimation(ScaleTransform.ScaleYProperty,
            new DoubleAnimation(targetScale, dur) { EasingFunction = SharedEaseOutExpo });
        ImmersiveControlsTranslate.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(targetCtrlY, dur) { EasingFunction = SharedEaseOutExpo });

        if (enabled)
        {
            var hideDur = TimeSpan.FromMilliseconds(260);
            var hideFade = new DoubleAnimation(0.0, hideDur) { EasingFunction = SharedEaseOutCubic };
            hideFade.Completed += (_, _) =>
            {
                if (animGen == _coverFocusAnimGen)
                    ImmersiveRightLyricsColumn.CacheMode = null;
            };
            ImmersiveRightLyricsColumn.BeginAnimation(OpacityProperty, hideFade);
            ImmersiveLyricsTranslate.BeginAnimation(TranslateTransform.XProperty,
                new DoubleAnimation(36.0, hideDur) { EasingFunction = SharedEaseOutCubic });
            LyricsTranslationBtn.BeginAnimation(OpacityProperty,
                new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(180)) { EasingFunction = SharedEaseOutCubic });
        }
        else
        {
            var showDur = TimeSpan.FromMilliseconds(380);
            var delay = TimeSpan.FromMilliseconds(90);
            var showFade = new DoubleAnimation(0.0, 1.0, showDur) { EasingFunction = SharedEaseOutExpo, BeginTime = delay };
            showFade.Completed += (_, _) =>
            {
                if (animGen == _coverFocusAnimGen)
                    ImmersiveRightLyricsColumn.CacheMode = null;
            };
            ImmersiveRightLyricsColumn.BeginAnimation(OpacityProperty, showFade);
            ImmersiveLyricsTranslate.BeginAnimation(TranslateTransform.XProperty,
                new DoubleAnimation(36.0, 0.0, showDur) { EasingFunction = SharedEaseOutExpo, BeginTime = delay });
            LyricsTranslationBtn.BeginAnimation(OpacityProperty,
                new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(260)) { EasingFunction = SharedEaseOutCubic, BeginTime = delay });
        }
    }

    private void CloseLyricsView_Click(object sender, RoutedEventArgs e)
    {
        if (!_isLyricsViewOpen) return;
        _isLyricsViewOpen = false;
        if (!_isInLowPowerBackground)
            MainShellGrid.Visibility = Visibility.Visible;
        if (_isCoverFocusMode)
            SetCoverFocusMode(false, animate: false);
        UpdateNavIndicators();
        StopSmoothScroll();
        StopCoverRhythm();
        _idleHideTimer.Stop();
        SetImmersiveIdleState(false);

        // 收起时掉帧的主因：整层透明度动画会让每一帧都对「多行模糊歌词 + 环境光」重新合成。
        // 只在这 200ms 里挂一张位图缓存（退场期间内容是静止的），合成从"逐行重算模糊"降成一次位图混合，
        // 动画结束立刻摘掉，不会长期占那张全窗纹理。
        if (Resources["AmbientGlowStoryboard"] is Storyboard stopSb)
            stopSb.Stop(this);
        ImmersiveLyricsLayer.CacheMode = new BitmapCache();

        var fadeOut = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(200)) { EasingFunction = SharedEaseInCubic };
        fadeOut.Completed += (_, _) =>
        {
            if (!_isLyricsViewOpen)
            {
                ImmersiveLyricsLayer.CacheMode = null;
                BigCoverContainer.CacheMode = null;
                BigCoverPrevImage.Source = null;
                LyricsMeshPrevImage.Source = null;
                ImmersiveLyricsLayer.Visibility = Visibility.Collapsed;
                // 歌词页收起后卸载隐藏的歌词行可视化容器（保留纯文本 _lyrics，再打开 <2ms 瞬时重建）
                if (_lyricsBound)
                {
                    LyricsItemsControl.ItemsSource = null;
                    _lyricsBound = false;
                }
            }
        };
        ImmersiveLyricsLayer.BeginAnimation(OpacityProperty, fadeOut);
        LyricsLayerTranslate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0, 48, TimeSpan.FromMilliseconds(200)) { EasingFunction = SharedEaseInCubic });
    }

    private void AnimateAmbientPalette(AmbientPalette p)
    {
        _lastCoverPalette = p;
        var activePalette = ResolveEffectivePalette(p);
        ApplyPaletteToVisuals(activePalette);
    }

    private AmbientPalette ResolveEffectivePalette(AmbientPalette coverPalette)
    {
        return _settings.ThemePreset switch
        {
            "Porcelain" or "PureWhite" => new AmbientPalette
            {
                Primary = Color.FromRgb(51, 94, 234),
                Secondary = Color.FromRgb(79, 117, 255),
                Accent = Color.FromRgb(51, 94, 234),
                DeepBase = Color.FromRgb(20, 22, 28)
            },
            "RosePaper" => new AmbientPalette
            {
                Primary = Color.FromRgb(250, 45, 72),
                Secondary = Color.FromRgb(230, 50, 78),
                Accent = Color.FromRgb(250, 45, 72),
                DeepBase = Color.FromRgb(26, 16, 20)
            },
            "WarmSand" => new AmbientPalette
            {
                Primary = Color.FromRgb(184, 107, 53),
                Secondary = Color.FromRgb(166, 94, 46),
                Accent = Color.FromRgb(184, 107, 53),
                DeepBase = Color.FromRgb(24, 20, 16)
            },
            "Carbon" or "Obsidian" or "Ocean" or "Velvet" => new AmbientPalette
            {
                Primary = Color.FromRgb(79, 117, 255),
                Secondary = Color.FromRgb(52, 82, 196),
                Accent = Color.FromRgb(79, 117, 255),
                DeepBase = Color.FromRgb(28, 28, 30)
            },
            "PureBlack" or "MidnightTeal" or "Emerald" => new AmbientPalette
            {
                Primary = Color.FromRgb(250, 45, 72),
                Secondary = Color.FromRgb(180, 32, 54),
                Accent = Color.FromRgb(250, 45, 72),
                DeepBase = Color.FromRgb(0, 0, 0)
            },
            _ => coverPalette
        };
    }

    private void ApplyPaletteToVisuals(AmbientPalette p)
    {
        var dur = TimeSpan.FromMilliseconds(460);
        // 沉浸歌词页背景始终跟随歌曲封面真实主色（与主界面配色解耦）
        var cover = _lastCoverPalette;
        AmbientBaseBrush.BeginAnimation(SolidColorBrush.ColorProperty, new ColorAnimation(cover.DeepBase, dur));
        Blob1Color.BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(Color.FromArgb(205, cover.Primary.R, cover.Primary.G, cover.Primary.B), dur));
        Blob2Color.BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(Color.FromArgb(185, cover.Secondary.R, cover.Secondary.G, cover.Secondary.B), dur));
        Blob3Color.BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(Color.FromArgb(170, cover.Accent.R, cover.Accent.G, cover.Accent.B), dur));
        Blob4Color.BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(Color.FromArgb(155, cover.Accent.R, cover.Primary.G, cover.Secondary.B), dur));
        BigCoverAuraColor1.BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(Color.FromArgb(215, cover.Primary.R, cover.Primary.G, cover.Primary.B), dur));
        BigCoverAuraColor2.BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(Color.FromArgb(115, cover.Accent.R, cover.Accent.G, cover.Accent.B), dur));

        switch (_settings.ThemePreset)
        {
            case "Porcelain":
                // 极简纯白：0 色偏纯白底板 + 锐利纯黑字 + 克制蓝强调
                ShellAmbientStart.BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(Color.FromRgb(255, 255, 255), dur));
                ShellAmbientMid.BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(Color.FromRgb(255, 255, 255), dur));
                ShellAmbientEnd.BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(Color.FromRgb(250, 250, 250), dur));
                SidebarGlassTint.Background = FreezeBrush(Color.FromArgb(228, 255, 255, 255));
                QueuePanel.Background = FreezeBrush(Color.FromArgb(248, 255, 255, 255));
                PlayerPillGlassTint.Background = FreezeBrush(Color.FromArgb(232, 255, 255, 255));
                TopPlayerBarBorder.BorderBrush = FreezeBrush(Color.FromArgb(24, 0, 0, 0));
                ApplyDailyBannerPalette(
                    Color.FromRgb(245, 245, 247), Color.FromRgb(243, 243, 246), Color.FromRgb(240, 240, 244),
                    Color.FromArgb(24, 51, 94, 234),
                    Color.FromArgb(16, 0, 0, 0), Color.FromArgb(4, 0, 0, 0));
                ApplyShellTextContrast(isLight: true, accent: Color.FromRgb(51, 94, 234), isPureNeutral: true);
                break;

            case "RosePaper":
                // 雅致红白：纯白底板 + 深墨黑字 + 经典纯红强调
                ShellAmbientStart.BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(Color.FromRgb(255, 255, 255), dur));
                ShellAmbientMid.BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(Color.FromRgb(255, 255, 255), dur));
                ShellAmbientEnd.BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(Color.FromRgb(250, 250, 250), dur));
                SidebarGlassTint.Background = FreezeBrush(Color.FromArgb(228, 255, 255, 255));
                QueuePanel.Background = FreezeBrush(Color.FromArgb(248, 255, 255, 255));
                PlayerPillGlassTint.Background = FreezeBrush(Color.FromArgb(232, 255, 255, 255));
                TopPlayerBarBorder.BorderBrush = FreezeBrush(Color.FromArgb(24, 0, 0, 0));
                ApplyDailyBannerPalette(
                    Color.FromRgb(245, 245, 247), Color.FromRgb(244, 244, 246), Color.FromRgb(241, 241, 244),
                    Color.FromArgb(22, 250, 45, 72),
                    Color.FromArgb(16, 0, 0, 0), Color.FromArgb(4, 0, 0, 0));
                ApplyShellTextContrast(isLight: true, accent: Color.FromRgb(250, 45, 72), isPureNeutral: true);
                break;

            case "WarmSand":
                // 暖纸素白：极克制画廊素纸白 + 深炭字 + 暖琥珀强调
                ShellAmbientStart.BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(Color.FromRgb(250, 249, 246), dur));
                ShellAmbientMid.BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(Color.FromRgb(249, 247, 244), dur));
                ShellAmbientEnd.BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(Color.FromRgb(246, 244, 240), dur));
                SidebarGlassTint.Background = FreezeBrush(Color.FromArgb(228, 250, 249, 246));
                QueuePanel.Background = FreezeBrush(Color.FromArgb(248, 250, 249, 246));
                PlayerPillGlassTint.Background = FreezeBrush(Color.FromArgb(234, 252, 251, 248));
                TopPlayerBarBorder.BorderBrush = FreezeBrush(Color.FromArgb(24, 28, 24, 20));
                ApplyDailyBannerPalette(
                    Color.FromRgb(243, 241, 236), Color.FromRgb(240, 238, 232), Color.FromRgb(237, 234, 228),
                    Color.FromArgb(24, 184, 107, 53),
                    Color.FromArgb(16, 28, 24, 20), Color.FromArgb(4, 28, 24, 20));
                ApplyShellTextContrast(isLight: true, accent: Color.FromRgb(184, 107, 53), isPureNeutral: false);
                break;

            case "Carbon":
                // 石墨深灰：0 饱和度纯中性石墨深灰（上下完全均匀无色阶断层）+ 纯白字 + 亮蓝强调
                ShellAmbientStart.BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(Color.FromRgb(28, 28, 30), dur));
                ShellAmbientMid.BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(Color.FromRgb(28, 28, 30), dur));
                ShellAmbientEnd.BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(Color.FromRgb(28, 28, 30), dur));
                SidebarGlassTint.Background = FreezeBrush(Color.FromArgb(216, 34, 34, 37));
                QueuePanel.Background = FreezeBrush(Color.FromArgb(244, 30, 30, 33));
                PlayerPillGlassTint.Background = FreezeBrush(Color.FromArgb(222, 36, 36, 39));
                TopPlayerBarBorder.BorderBrush = FreezeBrush(Color.FromArgb(32, 255, 255, 255));
                ApplyDailyBannerPalette(
                    Color.FromRgb(36, 36, 39), Color.FromRgb(33, 33, 36), Color.FromRgb(30, 30, 33),
                    Color.FromArgb(34, 79, 117, 255),
                    Color.FromArgb(22, 255, 255, 255), Color.FromArgb(5, 255, 255, 255));
                ApplyShellTextContrast(isLight: false, accent: Color.FromRgb(79, 117, 255), isPureNeutral: true);
                break;

            case "PureBlack":
                // 纯粹极黑：OLED 纯黑底板 + 极细银灰边 + 绯红强调
                ShellAmbientStart.BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(Color.FromRgb(0, 0, 0), dur));
                ShellAmbientMid.BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(Color.FromRgb(0, 0, 0), dur));
                ShellAmbientEnd.BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(Color.FromRgb(0, 0, 0), dur));
                SidebarGlassTint.Background = FreezeBrush(Color.FromArgb(218, 16, 16, 18));
                QueuePanel.Background = FreezeBrush(Color.FromArgb(246, 14, 14, 16));
                PlayerPillGlassTint.Background = FreezeBrush(Color.FromArgb(224, 18, 18, 20));
                TopPlayerBarBorder.BorderBrush = FreezeBrush(Color.FromArgb(36, 255, 255, 255));
                ApplyDailyBannerPalette(
                    Color.FromRgb(20, 20, 22), Color.FromRgb(16, 16, 18), Color.FromRgb(13, 13, 15),
                    Color.FromArgb(36, 250, 45, 72),
                    Color.FromArgb(20, 255, 255, 255), Color.FromArgb(4, 255, 255, 255));
                ApplyShellTextContrast(isLight: false, accent: Color.FromRgb(250, 45, 72), isPureNeutral: true);
                break;

            default:
                var shellTop = Color.FromRgb(
                    (byte)Math.Clamp(p.Primary.R * 0.36 + 10, 12, 72),
                    (byte)Math.Clamp(p.Primary.G * 0.36 + 10, 12, 72),
                    (byte)Math.Clamp(p.Primary.B * 0.36 + 12, 12, 78));
                var shellMid = Color.FromRgb(
                    (byte)Math.Clamp(p.Secondary.R * 0.22 + 8, 10, 44),
                    (byte)Math.Clamp(p.Secondary.G * 0.22 + 8, 10, 44),
                    (byte)Math.Clamp(p.Secondary.B * 0.22 + 10, 10, 48));
                ShellAmbientStart.BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(shellTop, dur));
                ShellAmbientMid.BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(shellMid, dur));
                ShellAmbientEnd.BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(Color.FromRgb(14, 14, 16), dur));
                SidebarGlassTint.Background = FreezeBrush(Color.FromArgb(182, 22, 22, 26));
                QueuePanel.Background = FreezeBrush(Color.FromArgb(236, 20, 20, 24));
                PlayerPillGlassTint.Background = FreezeBrush(Color.FromArgb(178, 24, 24, 28));
                TopPlayerBarBorder.BorderBrush = FreezeBrush(Color.FromArgb(52, 255, 255, 255));
                ApplyDailyBannerPalette(
                    Color.FromRgb(30, 30, 38), Color.FromRgb(24, 24, 32), Color.FromRgb(20, 20, 26),
                    Color.FromArgb(56, p.Primary.R, p.Primary.G, p.Primary.B),
                    Color.FromArgb(24, 255, 255, 255), Color.FromArgb(5, 255, 255, 255));
                ApplyShellTextContrast(isLight: false, accent: Color.FromRgb(250, 45, 72), isPureNeutral: false);
                break;
        }
    }

    private void ApplyDailyBannerPalette(Color bg1, Color bg2, Color bg3, Color orb1, Color wm1, Color wm2)
    {
        var dur = TimeSpan.FromMilliseconds(380);
        DailyBannerBg1.BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(bg1, dur));
        DailyBannerBg2.BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(bg2, dur));
        DailyBannerBg3.BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(bg3, dur));
        DailyBannerOrb1.BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(orb1, dur));
        DailyBannerWatermark1.BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(wm1, dur));
        DailyBannerWatermark2.BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(wm2, dur));
    }

    private void ApplyShellTextContrast(bool isLight, Color accent, bool isPureNeutral = true)
    {
        var res = Application.Current.Resources;
        res["ThemeAccentBrush"] = FreezeBrush(accent);
        var sharedAccent = accent;
        res["ThemeAccentSoftBrush"] = FreezeBrush(Color.FromArgb(isLight ? (byte)20 : (byte)36, sharedAccent.R, sharedAccent.G, sharedAccent.B));

        if (isLight)
        {
            res["ThemeSettingsBgBrush"] = FreezeBrush(Color.FromRgb(255, 255, 255));
            res["ThemeSettingsCardBrush"] = FreezeBrush(Color.FromRgb(247, 247, 248));
            res["ThemeTextPrimary"] = FreezeBrush(Color.FromRgb(24, 24, 27));
            res["ThemeTextSecondary"] = FreezeBrush(Color.FromRgb(113, 113, 122));
            res["ThemeIconFill"] = FreezeBrush(Color.FromRgb(63, 63, 70));
            res["ThemeSurfaceBrush"] = FreezeBrush(Color.FromRgb(255, 255, 255));
            res["ThemeBorderBrush"] = FreezeBrush(Color.FromArgb(26, 0, 0, 0));
            res["ThemeHoverBrush"] = FreezeBrush(Color.FromRgb(240, 240, 242));
            res["ThemeTrackBgBrush"] = FreezeBrush(Color.FromArgb(28, 0, 0, 0));
            res["ThemeTrackFillBrush"] = FreezeBrush(sharedAccent);
            res["ThemeScrollTrackBrush"] = FreezeBrush(Color.FromArgb(10, 0, 0, 0));
            res["ThemeScrollThumbBrush"] = FreezeBrush(Color.FromArgb(64, 0, 0, 0));
            res["ThemeScrollThumbHoverBrush"] = FreezeBrush(Color.FromArgb(120, 0, 0, 0));
            ShellDitherLayer.Opacity = 0.0;
        }
        else
        {
            bool isOled = _settings.ThemePreset == "PureBlack";
            res["ThemeSettingsBgBrush"] = FreezeBrush(isOled ? Color.FromRgb(9, 9, 13) : Color.FromRgb(24, 34, 22));
            res["ThemeSettingsCardBrush"] = FreezeBrush(isOled ? Color.FromRgb(21, 29, 22) : Color.FromRgb(32, 41, 35));
            res["ThemeTextPrimary"] = FreezeBrush(Color.FromRgb(248, 250, 242));
            res["ThemeTextSecondary"] = FreezeBrush(Color.FromRgb(170, 182, 163));
            res["ThemeIconFill"] = FreezeBrush(Color.FromRgb(230, 237, 224));
            res["ThemeSurfaceBrush"] = FreezeBrush(Color.FromRgb(32, 41, 35));
            res["ThemeBorderBrush"] = FreezeBrush(Color.FromRgb(75, 91, 70));
            res["ThemeHoverBrush"] = FreezeBrush(Color.FromRgb(53, 71, 50));
            res["ThemeTrackBgBrush"] = FreezeBrush(Color.FromArgb(38, 255, 255, 255));
            res["ThemeTrackFillBrush"] = FreezeBrush(sharedAccent);
            res["ThemeScrollTrackBrush"] = FreezeBrush(Color.FromArgb(14, 255, 255, 255));
            res["ThemeScrollThumbBrush"] = FreezeBrush(Color.FromArgb(72, 255, 255, 255));
            res["ThemeScrollThumbHoverBrush"] = FreezeBrush(Color.FromArgb(140, 255, 255, 255));
            ShellDitherLayer.Opacity = isOled ? 0.0 : 0.018;
        }

        var primary = (Brush)res["ThemeTextPrimary"];
        var secondary = (Brush)res["ThemeTextSecondary"];
        res["TextPrimaryBrush"] = primary;
        res["TextSecondaryBrush"] = secondary;
        Foreground = primary;
        UpdateThemeCardHighlights();
        UpdateFadePresetVisuals();
        UpdateFpsPresetVisuals();
    }

    #endregion

    #region Transport, Sliders & Window Controls

    private void PlayPauseBtn_Click(object sender, RoutedEventArgs e) => _player.TogglePlayPause();

    private async void NextBtn_Click(object sender, RoutedEventArgs e)
    {
        var next = _player.GetNextTrack(manual: true);
        if (next != null) await PlayTrackAsync(next);
    }

    private async void PrevBtn_Click(object sender, RoutedEventArgs e)
    {
        var prev = _player.GetPreviousTrack();
        if (prev != null) await PlayTrackAsync(prev);
    }

    private void PlayModeBtn_Click(object sender, RoutedEventArgs e)
    {
        var mode = _player.CyclePlayMode();
        _settings.PlayMode = mode.ToString();
        AppSettingsService.Save(_settings);
        ApplyPlayModeVisual(mode);
        ShowToast($"已切换：{PlayModeBtn.ToolTip}");
    }

    private void ApplyPlayModeVisual(PlayMode mode)
    {
        var (iconKey, tip) = mode switch
        {
            PlayMode.SingleLoop => ("IconRepeatOneGeometry", "单曲循环"),
            PlayMode.Shuffle => ("IconShuffleGeometry", "随机播放"),
            _ => ("IconRepeatGeometry", "顺序播放")
        };
        if (Application.Current.Resources[iconKey] is Geometry geom)
        {
            PlayModeIcon.Data = geom;
            PlayModeIcon.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "ThemeIconFill");
            BigPlayModeIcon.Data = geom;
            BigPlayModeIcon.Fill = Brushes.White;
        }
        PlayModeBtn.ToolTip = tip;
        BigPlayModeBtn.ToolTip = tip;
    }

    private MusicSource _qualityPopupSource = MusicSource.Netease;

    private AudioQuality GetPreferredQuality(MusicSource source)
    {
        var q = source == MusicSource.QQ ? _settings.QQQuality : _settings.Quality;
        if (source == MusicSource.QQ && q == AudioQuality.Higher)
            return AudioQuality.ExHigh;
        return q;
    }

    private void UpdateQualityBadgeTexts()
    {
        var curTrack = _player.CurrentTrack;
        var badgeSource = curTrack?.Source ?? _activeSource;
        var targetQuality = GetPreferredQuality(badgeSource);
        var displayQuality = (curTrack != null && _actualQualityTrackId == curTrack.Id && _actualTrackQuality is { } actual)
            ? actual
            : targetQuality;

        BigQualityBadge.Content = displayQuality.ToBadgeText(badgeSource);
        BigQualityBadge.ToolTip = displayQuality < targetQuality
            ? $"命中音源：{_actualLxScriptName ?? "官方"} · 目标音质：{targetQuality.ToBadgeText(badgeSource)} · 实际播放：{displayQuality.ToBadgeText(badgeSource)}（点击切换）"
            : $"命中音源：{_actualLxScriptName ?? "官方/未知"} · 当前播放音质：{displayQuality.ToBadgeText(badgeSource)}（点击切换）";
    }

    private void QualityBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is UIElement target)
        {
            QualityPopup.PlacementTarget = target;
            bool fromLyrics = ReferenceEquals(target, BigQualityBadge);
            QualityPopup.Placement = fromLyrics
                ? System.Windows.Controls.Primitives.PlacementMode.Top
                : System.Windows.Controls.Primitives.PlacementMode.Bottom;
            _qualityPopupSource = fromLyrics && _player.CurrentTrack != null
                ? _player.CurrentTrack.Source
                : _activeSource;
        }
        else
        {
            _qualityPopupSource = _activeSource;
        }
        UpdateQualityPopupForSource(_qualityPopupSource);
        QualityPopup.IsOpen = !QualityPopup.IsOpen;
    }

    private void RevertPreferredQuality(MusicSource source, AudioQuality prev)
    {
        if (source == MusicSource.QQ)
            _settings.QQQuality = prev;
        else
            _settings.Quality = prev;

        if (_activeSource == source)
            _player.Quality = prev;

        AppSettingsService.Save(_settings);
        UpdateQualityBadgeTexts();
        UpdateQualityPopupForSource(source);
    }

    private static string GetRequiredMembershipName(MusicSource source, AudioQuality q)
    {
        if (source == MusicSource.QQ)
        {
            return q is AudioQuality.Master or AudioQuality.Spatial or AudioQuality.HiRes
                ? "QQ 音乐超级会员"
                : "QQ 音乐绿钻 VIP";
        }

        return q is AudioQuality.Master or AudioQuality.Spatial
            ? "网易云 SVIP"
            : "网易云黑胶 VIP";
    }

    private void QualityOption_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is string tag && Enum.TryParse<AudioQuality>(tag, out var q))
        {
            var src = _qualityPopupSource;
            var prev = GetPreferredQuality(src);
            bool changed = prev != q;
            string label = q.ToBadgeText(src);
            string prevLabel = prev.ToBadgeText(src);

            // 未开通对应会员时，直接给出提示并保持原本音质
            if (!HasMembershipForQuality(src, q))
            {
                QualityPopup.IsOpen = false;
                string needVip = GetRequiredMembershipName(src, q);
                ShowToast($"需要开通{needVip}才能使用「{label}」，已保持原本音质：{prevLabel}");
                return;
            }

            if (src == MusicSource.QQ)
                _settings.QQQuality = q;
            else
                _settings.Quality = q;

            if (_activeSource == src)
                _player.Quality = q;

            AppSettingsService.Save(_settings);
            UpdateQualityBadgeTexts();
            UpdateQualityPopupForSource(src);
            QualityPopup.IsOpen = false;

            if (_player.CurrentTrack is TrackItem cur && cur.Source == src)
            {
                if (changed)
                    _ = ApplyQualityToCurrentTrackAsync(q, src, prev);
                else
                    ShowToast($"当前已是：{label}");
            }
            else
            {
                string srcName = src == MusicSource.QQ ? "QQ 音乐" : "网易云音乐";
                ShowToast($"已将 {srcName} 音质设为：{label}");
            }
        }
    }

    /// <summary>
    /// 音质切换立刻作用在当前歌曲上：重新取一次播放地址，就地换源并保留播放进度与暂停状态。
    /// </summary>
    private bool HasMembershipForQuality(MusicSource source, AudioQuality q)
    {
        // LX/GD quality tiers are resolver/catalog capabilities, not account-member benefits.
        if (_player.CurrentTrack is { LXSourceId.Length: > 0 })
            return true;

        if (source == MusicSource.QQ)
        {
            if (q <= AudioQuality.Standard) return true;
            if (!_qq.HasCookie || !_qq.IsVip) return false;
            bool isSvip = _qq.VipLabel.Contains("超级", StringComparison.OrdinalIgnoreCase) ||
                          _qq.VipLabel.Contains("黑钻", StringComparison.OrdinalIgnoreCase);
            if (q is AudioQuality.Master or AudioQuality.Spatial or AudioQuality.HiRes)
                return isSvip;
            return true; // 绿钻支持 SQ 无损 / HQ 高品质
        }
        else
        {
            if (q <= AudioQuality.Higher) return true;
            return _api.CurrentUser is { IsLoggedIn: true, VipType: > 0 };
        }
    }

    private async Task ApplyQualityToCurrentTrackAsync(AudioQuality q, MusicSource source, AudioQuality previousQuality)
    {
        string label = q.ToBadgeText(source);
        string prevLabel = previousQuality.ToBadgeText(source);
        if (_player.CurrentTrack is not TrackItem track)
        {
            ShowToast($"已切换为：{label}（播放时生效）");
            return;
        }

        var position = _player.Position;
        bool wasPlaying = _player.IsPlaying;
        var ct = _playTrackCts?.Token ?? CancellationToken.None;

        try
        {
            // 走统一的地址解析：QQ 源要按 mid 取 vkey，不能直接拿负数 id 去打网易云接口。
            var (url, actualQuality, sourceError) = await ResolvePlayUrlAsync(track, q, ct);
            if (ct.IsCancellationRequested)
                return;
            if (_player.CurrentTrack is TrackItem now && now.Id != track.Id)
                return;

            // 所选音质无权限或曲目不支持（无地址或被服务端强制降级）：给出提示并回到原本音质，不打断当前播放
            if (string.IsNullOrEmpty(url))
            {
                RevertPreferredQuality(source, previousQuality);
                ShowToast(sourceError ?? $"《{track.Name}》暂不支持「{label}」，已恢复原本音质：{prevLabel}");
                return;
            }

            if (actualQuality is { } aq && aq < q)
            {
                RevertPreferredQuality(source, previousQuality);
                string needVip = GetRequiredMembershipName(source, q);
                ShowToast($"当前账号无{needVip}权限或该曲不支持「{label}」，已恢复原本音质：{prevLabel}");
                return;
            }

            _actualQualityTrackId = track.Id;
            _actualTrackQuality = actualQuality ?? q;
            UpdateQualityBadgeTexts();

            _bufferedAudio.Remove(track.Id); // 音质变了，之前缓存的旧文件作废

            if (_player.NetworkStreamingUnsupported)
            {
                // 本机流式播不了：下载新音质的文件再就位
                ShowToast($"正在缓冲 {label}…");
                var file = track.Source == MusicSource.QQ
                    ? await _qq.DownloadAudioToTempFileAsync(url, track.Id, ct)
                    : await _api.DownloadAudioToTempFileAsync(url, track.Id, ct);
                if (ct.IsCancellationRequested || _player.CurrentTrack is TrackItem cur && cur.Id != track.Id)
                    return;
                if (string.IsNullOrEmpty(file) || !File.Exists(file))
                {
                    RevertPreferredQuality(source, previousQuality);
                    ShowToast($"切换「{label}」缓冲失败，已恢复原本音质：{prevLabel}");
                    return;
                }

                _bufferedAudio[track.Id] = file;
                TrimBufferedAudio(keepId: track.Id);
                _player.SwitchQualityKeepingPosition(track, file, position, wasPlaying, isLocalFile: true);
            }
            else
            {
                _player.SwitchQualityKeepingPosition(track, url, position, wasPlaying);
            }

            _prefetchedUrl = null; // 音质变了，预取地址作废
            _ = PrefetchNextTrackUrlAsync();
            _ = PrefetchNextTrackAudioAsync();
            ShowToast($"已切换为：{label}（已应用到当前歌曲）");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            RevertPreferredQuality(source, previousQuality);
            ShowToast($"切换音质失败（{ex.Message}），已恢复原本音质：{prevLabel}");
        }
    }

    private void UpdateQualityPopupForSource(MusicSource source)
    {
        bool isQQ = source == MusicSource.QQ;
        var activeQ = GetPreferredQuality(source);

        var accent = isQQ ? BrushQQGreen : BrushNeteaseRed;
        var accentBg = isQQ ? BrushQQGreenBg : BrushNeteaseRedBg;
        var gold = BrushVipGold;
        var goldBg = BrushVipGoldBg;

        if (isQQ)
        {
            QualityPopupHeaderText.Text = (_qq.HasCookie && _qq.IsVip)
                ? $"QQ 音乐官方音质 · {_qq.VipLabel}"
                : "QQ 音乐官方音质 · 未开通会员";
        }
        else
        {
            QualityPopupHeaderText.Text = (_api.CurrentUser is { IsLoggedIn: true, VipType: > 0 })
                ? "网易云音乐官方音质 · 黑胶 VIP"
                : "网易云音乐官方音质 · 未开通 VIP";
        }

        if (isQQ)
        {
            QualTitleMaster.Text = "臻品母带 2.0";
            QualSubMaster.Text = "神经网络重构 · 192kHz/24bit";
            QualBadgeTextMaster.Text = "超级会员";
            QualBadgeMaster.Background = goldBg;
            QualBadgeTextMaster.Foreground = gold;

            QualTitleSpatial.Text = "臻品全景声";
            QualSubSpatial.Text = "全景空间环绕音效";
            QualBadgeTextSpatial.Text = "超级会员";
            QualBadgeSpatial.Background = goldBg;
            QualBadgeTextSpatial.Foreground = gold;

            QualTitleHiRes.Text = "Hi-Res 品质";
            QualSubHiRes.Text = "高解析度无损 · 96kHz/24bit";
            QualBadgeTextHiRes.Text = "超级会员";
            QualBadgeHiRes.Background = goldBg;
            QualBadgeTextHiRes.Foreground = gold;

            QualTitleLossless.Text = "SQ 无损品质";
            QualSubLossless.Text = "CD 级 FLAC 无损音质";
            QualBadgeTextLossless.Text = "绿钻";
            QualBadgeLossless.Background = accentBg;
            QualBadgeTextLossless.Foreground = accent;

            QualTitleExHigh.Text = "HQ 高品质";
            QualSubExHigh.Text = "320kbps MP3 / 192k OGG";
            QualBadgeTextExHigh.Text = "绿钻";
            QualBadgeExHigh.Background = accentBg;
            QualBadgeTextExHigh.Foreground = accent;

            QualOptHigher.Visibility = Visibility.Collapsed;

            QualTitleStandard.Text = "标准品质";
            QualSubStandard.Text = "128kbps 流畅省流";
        }
        else
        {
            QualTitleMaster.Text = "超清母带";
            QualSubMaster.Text = "至高 192kHz/24bit 母带级还原";
            QualBadgeTextMaster.Text = "SVIP";
            QualBadgeMaster.Background = goldBg;
            QualBadgeTextMaster.Foreground = gold;

            QualTitleSpatial.Text = "高清臻音";
            QualSubSpatial.Text = "Spatial Audio 空间立体声";
            QualBadgeTextSpatial.Text = "SVIP";
            QualBadgeSpatial.Background = goldBg;
            QualBadgeTextSpatial.Foreground = gold;

            QualTitleHiRes.Text = "Hi-Res";
            QualSubHiRes.Text = "高解析度无损 · 96kHz/24bit";
            QualBadgeTextHiRes.Text = "VIP";
            QualBadgeHiRes.Background = accentBg;
            QualBadgeTextHiRes.Foreground = accent;

            QualTitleLossless.Text = "无损";
            QualSubLossless.Text = "SQ 级 FLAC 无损音质";
            QualBadgeTextLossless.Text = "VIP";
            QualBadgeLossless.Background = accentBg;
            QualBadgeTextLossless.Foreground = accent;

            QualTitleExHigh.Text = "极高";
            QualSubExHigh.Text = "320kbps 高品质";
            QualBadgeTextExHigh.Text = "VIP";
            QualBadgeExHigh.Background = accentBg;
            QualBadgeTextExHigh.Foreground = accent;

            QualOptHigher.Visibility = Visibility.Visible;
            QualTitleHigher.Text = "较高";
            QualSubHigher.Text = "192kbps 清晰流畅";

            QualTitleStandard.Text = "标准";
            QualSubStandard.Text = "128kbps 流畅省流";
        }

        CheckMaster.Foreground = accent;
        CheckSpatial.Foreground = accent;
        CheckHiRes.Foreground = accent;
        CheckLossless.Foreground = accent;
        CheckExHigh.Foreground = accent;
        CheckHigher.Foreground = accent;
        CheckStandard.Foreground = accent;

        CheckMaster.Visibility = activeQ == AudioQuality.Master ? Visibility.Visible : Visibility.Collapsed;
        CheckSpatial.Visibility = activeQ == AudioQuality.Spatial ? Visibility.Visible : Visibility.Collapsed;
        CheckHiRes.Visibility = activeQ == AudioQuality.HiRes ? Visibility.Visible : Visibility.Collapsed;
        CheckLossless.Visibility = activeQ == AudioQuality.Lossless ? Visibility.Visible : Visibility.Collapsed;
        CheckExHigh.Visibility = activeQ == AudioQuality.ExHigh ? Visibility.Visible : Visibility.Collapsed;
        CheckHigher.Visibility = !isQQ && activeQ == AudioQuality.Higher ? Visibility.Visible : Visibility.Collapsed;
        CheckStandard.Visibility = activeQ == AudioQuality.Standard ? Visibility.Visible : Visibility.Collapsed;

        // 未开通对应会员的档位轻微降低不透明度提示，但不锁死点击（选了会自动降级到最高可播音质）
        QualOptMaster.Opacity = HasMembershipForQuality(source, AudioQuality.Master) ? 1.0 : 0.62;
        QualOptSpatial.Opacity = HasMembershipForQuality(source, AudioQuality.Spatial) ? 1.0 : 0.62;
        QualOptHiRes.Opacity = HasMembershipForQuality(source, AudioQuality.HiRes) ? 1.0 : 0.62;
        QualOptLossless.Opacity = HasMembershipForQuality(source, AudioQuality.Lossless) ? 1.0 : 0.62;
        QualOptExHigh.Opacity = HasMembershipForQuality(source, AudioQuality.ExHigh) ? 1.0 : 0.62;
        QualOptHigher.Opacity = 1.0;
        QualOptStandard.Opacity = 1.0;
    }

    private bool _hasDraggedTrack;
    private double _pressStartX;

    private void ProgressTrack_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement track || track.ActualWidth <= 0)
            return;

        _isDraggingSlider = true;
        _hasDraggedTrack = false;
        _pressStartX = e.GetPosition(track).X;
        track.CaptureMouse();
        double ratio = Math.Clamp(_pressStartX / track.ActualWidth, 0.0, 1.0);
        ApplyProgressRatio(ratio, seekNow: true);
        e.Handled = true;
    }

    private void ProgressTrack_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_isDraggingSlider || sender is not FrameworkElement track || e.LeftButton != MouseButtonState.Pressed)
            return;

        double x = e.GetPosition(track).X;
        if (Math.Abs(x - _pressStartX) > 2)
            _hasDraggedTrack = true;

        double ratio = Math.Clamp(x / Math.Max(1, track.ActualWidth), 0.0, 1.0);
        ApplyProgressRatio(ratio, seekNow: false);
    }

    private void ProgressTrack_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isDraggingSlider || sender is not FrameworkElement track)
            return;

        if (_hasDraggedTrack)
        {
            double ratio = Math.Clamp(e.GetPosition(track).X / Math.Max(1, track.ActualWidth), 0.0, 1.0);
            ApplyProgressRatio(ratio, seekNow: true);
        }
        _isDraggingSlider = false;
        if (track.IsMouseCaptured)
            track.ReleaseMouseCapture();
        e.Handled = true;
    }

    private void ProgressTrack_LostMouseCapture(object sender, MouseEventArgs e)
    {
        _isDraggingSlider = false;
    }

    private void ApplyProgressRatio(double ratio, bool seekNow)
    {
        _currentProgressRatio = Math.Clamp(ratio, 0.0, 1.0);
        UpdateProgressBarVisuals(_currentProgressRatio);

        if (_player.Duration.TotalSeconds > 0)
        {
            var target = TimeSpan.FromSeconds(_player.Duration.TotalSeconds * _currentProgressRatio);
            var formatted = FormatTime(target);
            CurrentTimeText.Text = formatted;
            BigCurrentTimeText.Text = formatted;
            if (seekNow)
            {
                _manualScrollUntil = DateTime.MinValue;
                _player.Seek(target);
            }
        }
    }

    private bool _syncingVolume;
    private DateTime _lastVolumeSaveUtc = DateTime.MinValue;
    private void SaveVolumeThrottled()
    {
        if (!_settingsLoaded) return;
        _settings.Volume = _player.Volume;
        if (DateTime.UtcNow - _lastVolumeSaveUtc < TimeSpan.FromMilliseconds(600)) return;
        _lastVolumeSaveUtc = DateTime.UtcNow;
        AppSettingsService.Save(_settings);
    }

    private void VolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_syncingVolume) return;
        _syncingVolume = true;
        _player.Volume = e.NewValue;
        SaveVolumeThrottled();
        if (BigVolumeSlider != null) BigVolumeSlider.Value = e.NewValue;
        UpdateMuteGlyph();
        _syncingVolume = false;
    }

    private void BigVolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_syncingVolume) return;
        _syncingVolume = true;
        _player.Volume = e.NewValue;
        SaveVolumeThrottled();
        if (VolumeSlider != null) VolumeSlider.Value = e.NewValue;
        UpdateMuteGlyph();
        _syncingVolume = false;
    }

    private void VolumeArea_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        double step = e.Delta > 0 ? 0.05 : -0.05;
        if (_player.IsMuted && step > 0)
            _player.IsMuted = false;

        double next = Math.Clamp(VolumeSlider.Value + step, 0.0, 1.0);
        _syncingVolume = true;
        VolumeSlider.Value = next;
        if (BigVolumeSlider != null) BigVolumeSlider.Value = next;
        _player.Volume = next;
        UpdateMuteGlyph();
        _syncingVolume = false;
        e.Handled = true;
    }

    private void MuteBtn_Click(object sender, RoutedEventArgs e)
    {
        _player.IsMuted = !_player.IsMuted;
        UpdateMuteGlyph();
    }

    private void UpdateMuteGlyph()
    {
        if (MuteIcon == null) return;
        var key = (_player.IsMuted || _player.Volume <= 0.01) ? "IconMuteGeometry" : "IconVolumeGeometry";
        if (Application.Current.Resources[key] is Geometry geom)
            MuteIcon.Data = geom;
    }

    // 侧栏抽屉盖在内容上时，点窗口按钮（最小化/最大化/关闭）应当先把抽屉收掉，
// 否则最小化回来会看到抽屉还开着、内容仍是旧的。
    private void CollapseSidebarBeforeWindowAction()
    {
        if (_isSidebarDrawerOpen)
            SetSidebarDrawerOpen(false);
    }

    private void Minimize_Click(object sender, RoutedEventArgs e)
    {
        CollapseSidebarBeforeWindowAction();
        WindowState = WindowState.Minimized;
    }

    private void Maximize_Click(object sender, RoutedEventArgs e)
    {
        CollapseSidebarBeforeWindowAction();
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        CollapseSidebarBeforeWindowAction();
        Close();
    }

    private IntPtr WndProcHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int WM_ENTERSIZEMOVE = 0x0231;
        const int WM_EXITSIZEMOVE = 0x0232;

        if (msg == WM_ENTERSIZEMOVE)
        {
            // Pause GPU ambient animations while dragging/resizing so window drag stays buttery smooth
            StopSmoothScroll();
            PauseAmbientMotion();
        }
        else if (msg == WM_EXITSIZEMOVE)
        {
            ResumeAmbientMotion();
        }
        return IntPtr.Zero;
    }

    /// <summary>
    /// 环境光 Storyboard 的暂停/恢复必须成对，以前是“无条件 Pause、有条件 Resume”，
    /// 拖动几次之后动画就再也不动了。
    /// </summary>
    private void PauseAmbientMotion()
    {
        if (Resources["AmbientGlowStoryboard"] is Storyboard sb)
            sb.Pause(this);
        _ambientPaused = true;
    }

    private void ResumeAmbientMotion()
    {
        if (!_ambientPaused)
            return;

        _ambientPaused = false;
        if (_isLyricsViewOpen && _settings.EnableAmbientMotion && !_settings.UltraLowMemoryMode &&
            Resources["AmbientGlowStoryboard"] is Storyboard sb)
        {
            sb.Resume(this);
        }
    }

    private void Window_StateChanged(object? sender, EventArgs e)
    {
        MaxBtn.Content = WindowState == WindowState.Maximized ? "❐" : "□";
        // Compensate WindowChrome invisible border when maximized so edges aren't clipped
        MainShellGrid.Margin = WindowState == WindowState.Maximized
            ? new Thickness(7)
            : new Thickness(0);

        UpdateLowPowerBackgroundState();
    }

    private void Window_Activated(object? sender, EventArgs e)
    {
        if (_isOccludedByFullscreenApp)
        {
            _isOccludedByFullscreenApp = false;
            UpdateLowPowerBackgroundState();
        }
    }

    /// <summary>检测前台是否有游戏（独占 D3D/无边框全屏）或浏览器（如 Chrome F11/全屏视频）覆盖了本窗口所在显示器。</summary>
    private void CheckFullscreenOcclusion()
    {
        if (WindowState == WindowState.Minimized || !IsLoaded)
            return;

        bool occluded = DetectOtherAppFullscreen();
        if (occluded != _isOccludedByFullscreenApp)
        {
            _isOccludedByFullscreenApp = occluded;
            UpdateLowPowerBackgroundState();
        }
    }

    private bool DetectOtherAppFullscreen()
    {
        try
        {
            IntPtr myHwnd = new WindowInteropHelper(this).Handle;
            if (myHwnd == IntPtr.Zero)
                return false;

            IntPtr fgHwnd = GetForegroundWindow();
            if (fgHwnd == IntPtr.Zero || fgHwnd == myHwnd)
                return false;

            // 忽略本进程自身的子窗口/弹窗/桌面歌词窗口
            _ = GetWindowThreadProcessId(fgHwnd, out uint fgPid);
            if (fgPid == (uint)Environment.ProcessId)
                return false;

            // 忽略桌面与任务栏窗口
            int clsLen = GetClassName(fgHwnd, _fgClassBuf, _fgClassBuf.Length);
            if (clsLen > 0)
            {
                var cls = _fgClassBuf.AsSpan(0, clsLen);
                if (cls.SequenceEqual("Progman") || cls.SequenceEqual("WorkerW") || cls.SequenceEqual("Shell_TrayWnd"))
                    return false;
            }

            // 1. 系统原生通知状态：3 = 独占 D3D 全屏游戏，2 = 全屏应用/浏览器 F11/无边框全屏，4 = 演示模式
            int quns = 0;
            bool hasQuns = SHQueryUserNotificationState(out quns) == 0;
            if (hasQuns && quns == 3) // QUNS_RUNNING_D3D_FULL_SCREEN
                return true;

            // 2. 判断前景窗口是否和本播放器在同一个显示器上（双屏用户把播放器放副屏时绝不误伤）
            const uint MONITOR_DEFAULTTONEAREST = 2;
            IntPtr myMon = MonitorFromWindow(myHwnd, MONITOR_DEFAULTTONEAREST);
            IntPtr fgMon = MonitorFromWindow(fgHwnd, MONITOR_DEFAULTTONEAREST);
            if (myMon != fgMon)
                return false;

            // 2a. 全屏状态（Chrome F11 / 视频全屏 / 无边框全屏游戏）或同屏最大化窗口（如最大化 Chrome 成为焦点）
            if ((hasQuns && (quns == 2 || quns == 4)) || IsZoomed(fgHwnd))
                return true;

            // 3. 几何判定：前景窗口铺满工作区/整屏，或完全盖住播放器窗口区域
            if (GetWindowRect(fgHwnd, out RECT fgRect))
            {
                var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
                if (GetMonitorInfo(myMon, ref mi))
                {
                    int workW = mi.rcWork.Right - mi.rcWork.Left;
                    int workH = mi.rcWork.Bottom - mi.rcWork.Top;
                    int fgW = fgRect.Right - fgRect.Left;
                    int fgH = fgRect.Bottom - fgRect.Top;
                    if (workW > 0 && workH > 0 && fgW >= workW - 16 && fgH >= workH - 16)
                        return true;
                }

                if (GetWindowRect(myHwnd, out RECT myRect) &&
                    fgRect.Left <= myRect.Left + 8 &&
                    fgRect.Top <= myRect.Top + 8 &&
                    fgRect.Right >= myRect.Right - 8 &&
                    fgRect.Bottom >= myRect.Bottom - 8)
                {
                    return true;
                }
            }
        }
        catch { }
        return false;
    }

    private void UpdateLowPowerBackgroundState()
    {
        bool shouldSleep = WindowState == WindowState.Minimized || _isOccludedByFullscreenApp;
        if (shouldSleep == _isInLowPowerBackground)
            return;

        _isInLowPowerBackground = shouldSleep;
        bool showDesktopLyrics = IsDesktopLyricsEnabled;

        // 统一游戏/全屏/最小化后台低功耗模式：挂起 50ms UI tick、停止全部渲染与动效、释放闲置内存，音频无缝继续播放
        _player.SetBackgroundMode(shouldSleep, keepLyricTicks: shouldSleep && showDesktopLyrics);

        if (shouldSleep)
        {
            StopSmoothScroll();
            StopCoverRhythm();
            PauseAmbientMotion();
            _idleTrimTimer.Stop();

            // 隐藏底层主壳体，彻底阻断隐藏态下 VisualBrush + BlurEffect + 均衡器重绘（CPU 压至 ~0.1%-0.3%）
            MainShellGrid.Visibility = Visibility.Hidden;

            _playlistMemoryCache.Clear();
            ReleaseHiddenArtistVisuals();
            _imageCache.ClearLargePool();
            _lastSoftMeshBitmap = null;
            BigCoverPrevImage.Source = null;
            BigCoverImage.Source = null;
            LyricsMeshPrevImage.Source = null;
            LyricsMeshImage1.Source = null;
            LyricsMeshImage2.Source = null;
            if (!showDesktopLyrics)
                ReleaseLyricsCache();
            else if (WindowState == WindowState.Minimized)
                ShowDesktopLyricsWindow();

            _memoryTrimTimer.Interval = TimeSpan.FromSeconds(15);
            TrimIdleMemory(trimWorkingSet: true);
        }
        else
        {
            MainShellGrid.Visibility = _isLyricsViewOpen ? Visibility.Hidden : Visibility.Visible;
            if (showDesktopLyrics && _desktopLyricsWindow?.IsVisible == true)
                _desktopLyricsWindow.EnsureTopmostNoActivate();
            _idleTrimTimer.Start();
            _memoryTrimTimer.Interval = TimeSpan.FromSeconds(45);
            UpdateFullscreenProportions();
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, UpdateGlassBackdropRects);
            ResumeAmbientMotion();
            if (_isLyricsViewOpen)
                StartCoverRhythm();
            ReloadLyricsIfReleased();
            if (_player.CurrentTrack is TrackItem currentTrack && BigCoverImage.Source == null)
                _ = LoadArtworkAndAmbientAsync(currentTrack, _playTrackCts?.Token ?? CancellationToken.None);
        }
    }

    private bool IsDesktopLyricsEnabled => _settings.DesktopLyricsOnMinimize == true;

    private void DesktopLyricsToggleBtn_Click(object sender, RoutedEventArgs e)
    {
        SetDesktopLyricsEnabled(!IsDesktopLyricsEnabled, showToast: true);
    }

    private void SetDesktopLyricsEnabled(bool enabled, bool showToast)
    {
        _settings.DesktopLyricsOnMinimize = enabled;
        AppSettingsService.Save(_settings);

        if (enabled)
        {
            ShowDesktopLyricsWindow();
            if (WindowState == WindowState.Minimized)
                _player.SetBackgroundMode(true, keepLyricTicks: true);
        }
        else
        {
            HideDesktopLyricsWindow();
            if (WindowState == WindowState.Minimized)
                _player.SetBackgroundMode(true, keepLyricTicks: false);
        }

        UpdateDesktopLyricsToggleVisual();
        if (showToast)
        {
            ShowToast(enabled
                ? "已开启桌面顶层歌词（不最小化也可悬浮显示）"
                : "已关闭桌面顶层歌词");
        }
    }

    private void DesktopLyricsLockBtn_Click(object sender, RoutedEventArgs e)
    {
        SetDesktopLyricsClickThrough(!_settings.DesktopLyricsClickThrough, showToast: true);
    }

    private void SetDesktopLyricsClickThrough(bool enabled, bool showToast)
    {
        _settings.DesktopLyricsClickThrough = enabled;
        AppSettingsService.Save(_settings);

        _desktopLyricsWindow?.SetClickThrough(enabled);
        UpdateDesktopLyricsToggleVisual();

        if (showToast)
        {
            ShowToast(enabled
                ? "已开启桌面歌词鼠标穿透（仅悬浮显示，可直接点击后方应用）"
                : "已关闭鼠标穿透（悬停歌词可拖动、缩放和调透明度）");
        }
    }

    private void UpdateDesktopLyricsToggleVisual()
    {
        if (DesktopLyricsToggleBtn == null || DesktopLyricsToggleBtnText == null)
            return;

        bool on = IsDesktopLyricsEnabled;
        DesktopLyricsToggleBtnText.Text = on ? "桌面歌词 · 开" : "桌面歌词 · 关";
        if (on)
        {
            DesktopLyricsToggleBtn.Background = BrushGlassPillOnBg;
            DesktopLyricsToggleBtn.BorderBrush = BrushGlassPillOnBorder;
            DesktopLyricsToggleBtnText.Foreground = Brushes.White;
            DesktopLyricsToggleBtn.ToolTip = "桌面顶层歌词：已开启（支持随时悬浮显示，点击关闭）";
        }
        else
        {
            DesktopLyricsToggleBtn.Background = BrushGlassPillOffBg;
            DesktopLyricsToggleBtn.BorderBrush = BrushGlassPillOffBorder;
            DesktopLyricsToggleBtnText.Foreground = BrushGlassPillOffFg;
            DesktopLyricsToggleBtn.ToolTip = "桌面顶层歌词：已关闭（点击开启，不最小化也可悬浮显示）";
        }

        if (DesktopLyricsLockBtn != null && DesktopLyricsLockBtnText != null)
        {
            DesktopLyricsLockBtn.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
            bool lockOn = _settings.DesktopLyricsClickThrough;
            DesktopLyricsLockBtnText.Text = lockOn ? "鼠标穿透 · 开" : "鼠标穿透 · 关";
            if (lockOn)
            {
                DesktopLyricsLockBtn.Background = BrushGlassPillOnBg;
                DesktopLyricsLockBtn.BorderBrush = BrushGlassPillOnBorder;
                DesktopLyricsLockBtnText.Foreground = Brushes.White;
                DesktopLyricsLockBtn.ToolTip = "鼠标穿透已开启：歌词纯悬浮显示，鼠标可直接操作后方应用（点击关闭以调整位置/大小）";
            }
            else
            {
                DesktopLyricsLockBtn.Background = BrushGlassPillOffBg;
                DesktopLyricsLockBtn.BorderBrush = BrushGlassPillOffBorder;
                DesktopLyricsLockBtnText.Foreground = BrushGlassPillOffFg;
                DesktopLyricsLockBtn.ToolTip = "鼠标穿透已关闭：悬停歌词可调整大小/透明度/翻译（点击开启纯悬浮穿透）";
            }
        }
    }

    private void ShowDesktopLyricsWindow()
    {
        if (_desktopLyricsWindow != null && _desktopLyricsWindow.IsVisible)
        {
            _desktopLyricsWindow.EnsureTopmostNoActivate();
            return;
        }

        if (_desktopLyricsWindow == null)
        {
            _desktopLyricsWindow = new DesktopLyricsWindow();
            _desktopLyricsWindow.PrevRequested += () => PrevBtn_Click(this, new RoutedEventArgs());
            _desktopLyricsWindow.PlayPauseRequested += () => PlayPauseBtn_Click(this, new RoutedEventArgs());
            _desktopLyricsWindow.NextRequested += () => NextBtn_Click(this, new RoutedEventArgs());
            _desktopLyricsWindow.TranslateToggleRequested += () => LyricsTranslationBtn_Click(this, new RoutedEventArgs());
            _desktopLyricsWindow.ClickThroughRequested += () => SetDesktopLyricsClickThrough(true, showToast: false);
            _desktopLyricsWindow.RestoreMainRequested += () =>
            {
                if (WindowState == WindowState.Minimized)
                    WindowState = WindowState.Normal;
                Activate();
                _desktopLyricsWindow?.EnsureTopmostNoActivate();
            };
            _desktopLyricsWindow.HideRequested += () =>
            {
                SetDesktopLyricsEnabled(false, showToast: false);
            };
            _desktopLyricsWindow.ConfigChanged += cfg =>
            {
                _settings.DesktopLyricsStyle = cfg.Style;
                _settings.DesktopLyricsFontSize = cfg.ClassicFontSize;
                _settings.DesktopLyricsImmersiveFontSize = cfg.ImmersiveFontSize;
                _settings.DesktopLyricsOpacity = cfg.Opacity;
                _settings.DesktopLyricsWidth = cfg.ClassicWidth;
                _settings.DesktopLyricsHeight = cfg.ClassicHeight;
                _settings.DesktopLyricsImmersiveWidth = cfg.ImmersiveWidth;
                _settings.DesktopLyricsImmersiveHeight = cfg.ImmersiveHeight;
                _settings.DesktopLyricsLeft = cfg.Left;
                _settings.DesktopLyricsTop = cfg.Top;
                AppSettingsService.Save(_settings);
            };
        }

        _desktopLyricsWindow.ApplySavedConfig(
            _settings.DesktopLyricsStyle,
            _settings.DesktopLyricsFontSize,
            _settings.DesktopLyricsImmersiveFontSize,
            _settings.DesktopLyricsOpacity,
            _settings.DesktopLyricsWidth,
            _settings.DesktopLyricsHeight,
            _settings.DesktopLyricsImmersiveWidth,
            _settings.DesktopLyricsImmersiveHeight,
            _settings.DesktopLyricsLeft,
            _settings.DesktopLyricsTop,
            _settings.ShowLyricsTranslation,
            _settings.DesktopLyricsClickThrough);

        _desktopLyricsWindow.SetPlayState(_player.IsPlaying);
        if (_lyricsReleased)
            ReloadLyricsIfReleased();
        else if (_lyrics.Count == 0 && _player.CurrentTrack is TrackItem curTrack)
            _ = LoadLyricsAsync(curTrack, _playTrackCts?.Token ?? CancellationToken.None);

        _desktopLyricsWindow.Show();
        _desktopLyricsWindow.EnsureTopmostNoActivate();
        SyncDesktopLyricsContent(reloadList: true);
    }

    private void HideDesktopLyricsWindow()
    {
        if (_desktopLyricsWindow != null && _desktopLyricsWindow.IsVisible)
            _desktopLyricsWindow.Hide();
    }

    private void SyncDesktopLyricsContent(bool reloadList)
    {
        if (_desktopLyricsWindow == null || !_desktopLyricsWindow.IsVisible)
            return;

        if (reloadList)
            _desktopLyricsWindow.SetLyricsList(_lyrics, _player.CurrentTrack);

        bool hasTrans = _lyrics.Any(l => l.HasTranslation);
        _desktopLyricsWindow.SetTrackFallback(_player.CurrentTrack, hasTrans);
        _desktopLyricsWindow.SetTranslationState(_settings.ShowLyricsTranslation, hasTrans);
        _desktopLyricIndex = -2;
        UpdateDesktopLyricPosition(_player.Position);
    }

    private void UpdateDesktopLyricPosition(TimeSpan pos)
    {
        if (_desktopLyricsWindow == null || !_desktopLyricsWindow.IsVisible)
            return;

        if (_lyrics.Count == 0)
        {
            if (_desktopLyricIndex != -1)
            {
                _desktopLyricIndex = -1;
                _desktopLyricsWindow.UpdateActiveLine(-1, null);
            }
            return;
        }

        int newIndex = -1;
        for (int i = 0; i < _lyrics.Count; i++)
        {
            if (_lyrics[i].Time <= pos + TimeSpan.FromMilliseconds(120))
                newIndex = i;
            else
                break;
        }

        if (newIndex == _desktopLyricIndex)
            return;

        _desktopLyricIndex = newIndex;
        _desktopLyricsWindow.UpdateActiveLine(newIndex, newIndex >= 0 ? _lyrics[newIndex] : null);
    }

    private void SyncSidebarPlaylistGroups()
    {
        _createdPlaylists.Clear();
        _favPlaylists.Clear();
        foreach (var p in _userPlaylists)
        {
            if (p.Source == MusicSource.QQ)
            {
                if (p.IsMine) _createdPlaylists.Add(p);
                else _favPlaylists.Add(p);
                continue;
            }
            if (p.IsMine) _createdPlaylists.Add(p);
            else _favPlaylists.Add(p);
        }
        CreatedCountText.Text = _createdPlaylists.Count > 0 ? $"({_createdPlaylists.Count})" : string.Empty;
        FavCountText.Text = _favPlaylists.Count > 0 ? $"({_favPlaylists.Count})" : string.Empty;
        FavPlaylistsSection.Visibility = _favPlaylists.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SyncSidebarAlbumGroup()
    {
        AlbumsCountText.Text = _collectedAlbums.Count > 0 ? $"({_collectedAlbums.Count})" : string.Empty;
        FavAlbumsSection.Visibility = _collectedAlbums.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private bool _createdGroupOpen = true;
    private bool _favGroupOpen = true;
    private bool _albumsGroupOpen = true;

    private void ToggleCreatedHeader_Click(object sender, RoutedEventArgs e)
        => ToggleSidebarGroup(CreatedPlaylistsHost, CreatedPlaylistsTranslate, CreatedChevronRotate, ref _createdGroupOpen);

    private void ToggleFavHeader_Click(object sender, RoutedEventArgs e)
        => ToggleSidebarGroup(FavPlaylistsHost, FavPlaylistsTranslate, FavChevronRotate, ref _favGroupOpen);

    private void ToggleAlbumsHeader_Click(object sender, RoutedEventArgs e)
        => ToggleSidebarGroup(FavAlbumsHost, FavAlbumsTranslate, AlbumsChevronRotate, ref _albumsGroupOpen);

    /// <summary>侧边栏歌单/专辑分组的平滑手风琴展开与收起动画（高度 + 透明 + 微位移 + 箭头旋转）。</summary>
    private static void ToggleSidebarGroup(Border host, TranslateTransform slide, RotateTransform chevronRotate, ref bool isOpen)
    {
        isOpen = !isOpen;
        bool opening = isOpen;

        var ease = new CubicEase { EasingMode = opening ? EasingMode.EaseOut : EasingMode.EaseInOut };
        var heightDur = TimeSpan.FromMilliseconds(opening ? 240 : 210);
        var fadeDur = TimeSpan.FromMilliseconds(opening ? 210 : 165);
        var rotDur = TimeSpan.FromMilliseconds(200);

        chevronRotate.BeginAnimation(RotateTransform.AngleProperty,
            new DoubleAnimation(opening ? 0.0 : -90.0, rotDur) { EasingFunction = ease });

        if (opening)
        {
            host.BeginAnimation(MaxHeightProperty, null);
            host.MaxHeight = double.PositiveInfinity;
            host.Visibility = Visibility.Visible;

            double availW = host.ActualWidth > 10 ? host.ActualWidth : 236;
            host.Measure(new Size(availW, double.PositiveInfinity));
            double targetH = Math.Max(host.DesiredSize.Height, 1.0);
            double startH = host.ActualHeight > 0 && host.ActualHeight < targetH ? host.ActualHeight : 0.0;

            var heightAnim = new DoubleAnimation(startH, targetH, heightDur) { EasingFunction = ease };
            heightAnim.Completed += (_, _) =>
            {
                if (host.Visibility == Visibility.Visible && host.Opacity > 0.5)
                {
                    host.BeginAnimation(MaxHeightProperty, null);
                    host.MaxHeight = double.PositiveInfinity;
                }
            };
            host.BeginAnimation(MaxHeightProperty, heightAnim);
            host.BeginAnimation(OpacityProperty, new DoubleAnimation(host.Opacity < 0.9 ? host.Opacity : 0.0, 1.0, fadeDur) { EasingFunction = ease });
            slide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(-6.0, 0.0, fadeDur) { EasingFunction = ease });
        }
        else
        {
            double startH = host.ActualHeight > 0 ? host.ActualHeight : host.DesiredSize.Height;
            var heightAnim = new DoubleAnimation(startH, 0.0, heightDur) { EasingFunction = ease };
            heightAnim.Completed += (_, _) =>
            {
                if (host.Opacity <= 0.05)
                {
                    host.Visibility = Visibility.Collapsed;
                }
            };
            host.BeginAnimation(MaxHeightProperty, heightAnim);
            host.BeginAnimation(OpacityProperty, new DoubleAnimation(host.Opacity, 0.0, fadeDur) { EasingFunction = ease });
            slide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0.0, -6.0, fadeDur) { EasingFunction = ease });
        }
    }

    private async void FavPlaylistsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (FavPlaylistsList.SelectedItem is PlaylistItem pl)
        {
            UserPlaylistsList.SelectedItem = null;
            FavAlbumsList.SelectedItem = null;
            await OpenPlaylistAsync(pl);
        }
    }

    private async void FavAlbumsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (FavAlbumsList.SelectedItem is AlbumItem album)
        {
            UserPlaylistsList.SelectedItem = null;
            FavPlaylistsList.SelectedItem = null;
            await OpenAlbumAsync(album);
        }
    }

    private void FloatingGlass_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, UpdateGlassBackdropRects);
    }

    private void DailyBannerClipHost_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (DailyBannerClip != null && e.NewSize.Width > 0 && e.NewSize.Height > 0)
            DailyBannerClip.Rect = new Rect(0, 0, e.NewSize.Width, e.NewSize.Height);
    }

    private void Window_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateFullscreenProportions();
        UpdateTopBarCompactLayout();
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, UpdateGlassBackdropRects);
    }

    /// <summary>同步悬浮侧边栏与底部悬浮播放胶囊的实时毛玻璃采样坐标，让背后滚动的歌单精准透出色彩。</summary>
    private void UpdateGlassBackdropRects()
    {
        try
        {
            if (MainViewportLayer.ActualWidth <= 0 || MainViewportLayer.ActualHeight <= 0)
                return;

            if (UnifiedSidebar.ActualWidth > 0 && UnifiedSidebar.ActualHeight > 0)
            {
                var p = UnifiedSidebar.TranslatePoint(new Point(0, 0), MainViewportLayer);
                var vb = new Rect(p.X, p.Y, UnifiedSidebar.ActualWidth, UnifiedSidebar.ActualHeight);
                if (SidebarGlassBrush.Viewbox != vb)
                    SidebarGlassBrush.Viewbox = vb;
                var clip = new Rect(0, 0, Math.Max(0, SidebarGlassClipHost.ActualWidth), Math.Max(0, SidebarGlassClipHost.ActualHeight));
                if (SidebarGlassClip.Rect != clip)
                    SidebarGlassClip.Rect = clip;
            }

            if (TopPlayerBarBorder.ActualWidth > 0 && TopPlayerBarBorder.ActualHeight > 0)
            {
                var p = TopPlayerBarBorder.TranslatePoint(new Point(0, 0), MainViewportLayer);
                var vb = new Rect(p.X, p.Y, TopPlayerBarBorder.ActualWidth, TopPlayerBarBorder.ActualHeight);
                if (PlayerPillGlassBrush.Viewbox != vb)
                    PlayerPillGlassBrush.Viewbox = vb;
                var clip = new Rect(0, 0, Math.Max(0, PlayerPillGlassClipHost.ActualWidth), Math.Max(0, PlayerPillGlassClipHost.ActualHeight));
                if (PlayerPillGlassClip.Rect != clip)
                    PlayerPillGlassClip.Rect = clip;
            }
        }
        catch { }
    }

    // 窄窗口时先收掉音量滑杆，给中间的 LCD 胶囊留出空间，避免它压到两边的按钮。
    // 静音按钮保留，窄窗下仍然能一键静音。
    private void UpdateTopBarCompactLayout()
    {
        VolumeSlider.Visibility = ActualWidth < 1060 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void UpdateFullscreenProportions()
    {
        // Scale immersive lyrics artwork proportionally on large/fullscreen displays
        double coverSize = Math.Clamp(Math.Min(ActualWidth * 0.28, ActualHeight * 0.46), 280, 440);
        BigCoverContainer.Width = coverSize;
        BigCoverContainer.Height = coverSize;
        double coverRadius = Math.Round(coverSize * 0.068);
        BigCoverContainer.CornerRadius = new CornerRadius(coverRadius);
        BigCoverClip.Rect = new Rect(0, 0, coverSize, coverSize);
        BigCoverClip.RadiusX = coverRadius;
        BigCoverClip.RadiusY = coverRadius;
        ImmersiveLeftColumn.Width = coverSize + 14;
        if (_isCoverFocusMode && ImmersiveContentGrid.ActualWidth > 0)
        {
            ImmersiveLeftColumnTranslate.BeginAnimation(TranslateTransform.XProperty, null);
            ImmersiveLeftColumnTranslate.X = ImmersiveContentGrid.ActualWidth * 0.27;
        }
    }

    #region Settings Drawer

    private bool _isSettingsOpen;

    private void SettingsBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_isSettingsOpen)
            return;
        _isSettingsOpen = true;

        SettingsOverlay.Visibility = Visibility.Visible;
        SettingsCard.CacheMode = new BitmapCache();

        var fadeIn = new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(200)) { EasingFunction = SharedEaseOutQuart };
        fadeIn.Completed += (_, _) =>
        {
            if (_isSettingsOpen)
                SettingsCard.CacheMode = null;
        };
        SettingsOverlay.BeginAnimation(OpacityProperty, fadeIn);
        SettingsCardTranslate.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(18.0, 0.0, TimeSpan.FromMilliseconds(240)) { EasingFunction = SharedEaseOutQuart });

        RefreshSettingsDynamicInfo();
        // 延迟到首帧动画启动后再读进程内存与磁盘缓存快照，避免阻塞首帧掉帧
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            RefreshLiveMemoryLabel();
            RefreshLiveDiskCacheLabel();
        });
    }

    private void CloseSettingsPanel()
    {
        if (!_isSettingsOpen && SettingsOverlay.Visibility != Visibility.Visible)
            return;
        _isSettingsOpen = false;

        SettingsCard.CacheMode = new BitmapCache();
        var fadeOut = new DoubleAnimation(SettingsOverlay.Opacity, 0.0, TimeSpan.FromMilliseconds(160)) { EasingFunction = SharedEaseInCubic };
        fadeOut.Completed += (_, _) =>
        {
            if (!_isSettingsOpen)
            {
                SettingsCard.CacheMode = null;
                SettingsOverlay.Visibility = Visibility.Collapsed;
            }
        };
        SettingsOverlay.BeginAnimation(OpacityProperty, fadeOut);
        SettingsCardTranslate.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(0.0, 14.0, TimeSpan.FromMilliseconds(160)) { EasingFunction = SharedEaseInCubic });
    }

    private void CloseSettings_Click(object sender, RoutedEventArgs e) => CloseSettingsPanel();

    private void SettingsCategory_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string category }) return;
        var pages = new Dictionary<string, (string Title, string Subtitle, StackPanel Page)>
        {
            ["Account"] = ("账号", "网易云与 QQ 登录、会员状态和收藏同步", SettingsAccountPage),
            ["Sources"] = ("音源", "本机音源管理与导入结果", SettingsSourcesPage),
            ["Playback"] = ("播放", "解析模式、播放上报与性能选项", SettingsPlaybackPage),
            ["Appearance"] = ("外观", "配色、歌词效果与播放器表现", SettingsAppearancePage),
            ["About"] = ("关于", "快捷键与 PureTune 信息", SettingsAboutPage)
        };
        if (!pages.TryGetValue(category, out var selected)) return;
        foreach (var page in pages.Values) page.Page.Visibility = Visibility.Collapsed;
        selected.Page.Visibility = Visibility.Visible;
        selected.Page.Opacity = 0;
        var pageTranslate = selected.Page.RenderTransform as TranslateTransform ?? new TranslateTransform();
        selected.Page.RenderTransform = pageTranslate;
        pageTranslate.Y = 8;
        selected.Page.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(170)) { EasingFunction = SharedEaseOutQuart });
        pageTranslate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(8, 0, TimeSpan.FromMilliseconds(190)) { EasingFunction = SharedEaseOutQuart });
        SettingsCategoryTitle.Text = selected.Title;
        SettingsSubtitleText.Text = selected.Subtitle;
        SettingsContentScroll.ScrollToTop();
        foreach (var nav in new[] { "Account", "Sources", "Playback", "Appearance", "About" }
                     .Select(tag => FindDescendant<Button>(SettingsCard, button => Equals(button.Tag, tag)))
                     .OfType<Button>())
        {
            bool active = Equals(nav.Tag, category);
            nav.Background = active ? (System.Windows.Media.Brush)FindResource("ThemeHoverBrush") : System.Windows.Media.Brushes.Transparent;
            nav.Foreground = (System.Windows.Media.Brush)FindResource(active ? "ThemeTextPrimary" : "ThemeTextSecondary");
        }
    }

    private void SettingsBackdrop_MouseDown(object sender, MouseButtonEventArgs e) => CloseSettingsPanel();

    private void SettingsCard_MouseDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
    }

    private void ThemePreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is string preset)
        {
            ApplyThemePreset(preset, save: true);
        }
    }

    private void ApplyThemePreset(string preset, bool save)
    {
        // PureTune keeps its original white and red visual system across all pages.
        preset = "RosePaper";

        _settings.ThemePreset = preset;
        CurrentThemeText.Text = preset switch
        {
            "Porcelain" => "当前方案：极简纯白（纯白 · 克制蓝）",
            "RosePaper" => "当前方案：雅致红白（纯白 · 绯红）",
            "WarmSand" => "当前方案：暖纸素白（素白 · 琥珀）",
            "Carbon" => "当前方案：石墨深灰（纯灰 · 亮蓝）",
            "PureBlack" => "当前方案：纯粹极黑（纯黑 · 绯红）",
            _ => "当前方案：流光沉浸（随当前封面动态取色）"
        };
        ApplyPaletteToVisuals(ResolveEffectivePalette(_lastCoverPalette));
        UpdateThemeCardHighlights();
        if (save) AppSettingsService.Save(_settings);
    }

    private void UpdateThemeCardHighlights()
    {
        if (ThemeCardPorcelain == null) return;
        var accent = Application.Current.Resources["ThemeAccentBrush"] as Brush ?? BrushNeteaseRed;
        var border = Application.Current.Resources["ThemeBorderBrush"] as Brush ?? BrushGlassPillOffBorder;

        (Button Btn, string Key)[] cards =
        [
            (ThemeCardPorcelain, "Porcelain"),
            (ThemeCardRosePaper, "RosePaper"),
            (ThemeCardWarmSand, "WarmSand"),
            (ThemeCardCarbon, "Carbon"),
            (ThemeCardPureBlack, "PureBlack"),
            (ThemeCardDynamic, "Dynamic")
        ];
        foreach (var (btn, key) in cards)
        {
            bool active = string.Equals(_settings.ThemePreset, key, StringComparison.OrdinalIgnoreCase);
            btn.BorderBrush = active ? accent : border;
            btn.BorderThickness = active ? new Thickness(1.8) : new Thickness(1.0);
        }
    }

    private void UpdateFadePresetVisuals()
    {
        if (FadeOpt0 == null) return;
        var activeBg = Application.Current.Resources["ThemeAccentBrush"] as Brush ?? BrushNeteaseRed;
        var normalFg = Application.Current.Resources["ThemeTextSecondary"] as Brush ?? Brushes.Gray;
        int ms = _settings.PauseFadeMs;

        (Button Btn, int Value)[] opts =
        [
            (FadeOpt0, 0),
            (FadeOpt400, 400),
            (FadeOpt650, 650),
            (FadeOpt1000, 1000)
        ];
        foreach (var (btn, val) in opts)
        {
            bool active = ms == val;
            btn.Background = active ? activeBg : Brushes.Transparent;
            btn.Foreground = active ? Brushes.White : normalFg;
            btn.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
        }
    }

    private void UpdateFpsPresetVisuals()
    {
        if (FpsOpt60 == null) return;
        var activeBg = Application.Current.Resources["ThemeAccentBrush"] as Brush ?? BrushNeteaseRed;
        var normalFg = Application.Current.Resources["ThemeTextSecondary"] as Brush ?? Brushes.Gray;
        int fps = _settings.TargetFps;

        (Button Btn, int Value)[] opts =
        [
            (FpsOpt60, 60),
            (FpsOpt120, 120),
            (FpsOpt144, 144)
        ];
        foreach (var (btn, val) in opts)
        {
            bool active = fps == val;
            btn.Background = active ? activeBg : Brushes.Transparent;
            btn.Foreground = active ? Brushes.White : normalFg;
            btn.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
        }
    }

    private void RefreshSettingsDynamicInfo()
    {
        if (AppVersionText != null) AppVersionText.Text = $"PureTune v{_releaseUpdates.CurrentVersion} · .NET 10 Native WPF · BASS Gapless Engine";
        UpdateQualityBadgeTexts();
        UpdateThemeCardHighlights();
        UpdateFadePresetVisuals();
        UpdateFpsPresetVisuals();

        if (_api.CurrentUser.IsLoggedIn)
        {
            string vip = _api.CurrentUser.VipType > 0 ? "黑胶 VIP · " : string.Empty;
            SettingsNeteaseAccountText.Text = $"{vip}{_api.CurrentUser.Nickname}";
            SettingsNeteaseAuthBtn.Content = "退出登录";
        }
        else
        {
            SettingsNeteaseAccountText.Text = "未登录网易云账号";
            SettingsNeteaseAuthBtn.Content = "扫码登录";
        }
        SettingsNeteaseEntitlementText.Text = _api.CurrentUser.IsLoggedIn
            ? $"登录：已登录 · 播放：可请求 · 会员权益：{(_api.CurrentUser.VipType > 0 ? "账号资料标记会员（权益待验证）" : "未知/未验证")}"
            : "登录：未登录 · 播放：未就绪 · 会员权益：未知";

        if (_qq.HasCookie)
        {
            string nick = string.IsNullOrEmpty(_qq.Nickname) ? "已登录" : _qq.Nickname;
            string vip = _qq.IsVip ? $"{_qq.VipLabel} · " : string.Empty;
            QQCookieStatusText.Text = $"{vip}{nick}";
            SettingsQQAuthBtn.Content = "退出登录";
        }
        else
        {
            QQCookieStatusText.Text = "未登录 QQ 音乐账号";
            SettingsQQAuthBtn.Content = "扫码登录";
        }
        SettingsQQEntitlementText.Text = _qq.HasCookie
            ? $"登录：已登录 · 播放：可请求 · 会员权益：{(_qq.IsVip ? _qq.VipLabel + "（会员标记已观察，未验证权益/期限）" : "未知/未验证")}"
            : "登录：未登录 · 播放：未就绪 · 会员权益：未知";
    }

    private async void CheckUpdate_Click(object sender, RoutedEventArgs e)
    {
        CheckUpdateBtn.IsEnabled = false;
        UpdateStatusText.Text = "正在检查 GitHub Releases…";
        try
        {
            var info = await _releaseUpdates.CheckLatestAsync();
            if (!info.IsUpdateAvailable)
            {
                UpdateStatusText.Text = $"当前版本 v{info.CurrentVersion} · 已是最新版 v{info.LatestVersion}";
                return;
            }
            UpdateStatusText.Text = $"发现最新版 v{info.LatestVersion}（当前 v{info.CurrentVersion}）";
            if (string.IsNullOrWhiteSpace(info.DownloadUrl))
            {
                if (MessageBox.Show(this, $"发现 PureTune v{info.LatestVersion}，是否打开下载页面？", "发现更新", MessageBoxButton.YesNo, MessageBoxImage.Information) == MessageBoxResult.Yes)
                    Process.Start(new ProcessStartInfo(info.ReleaseUrl) { UseShellExecute = true });
                return;
            }
            ShowToast($"发现 v{info.LatestVersion}，正在自动下载并覆盖更新…");
            var progress = new Progress<double>(pct => UpdateStatusText.Text = $"正在下载 v{info.LatestVersion}… {pct:0}%");
            var installer = await _releaseUpdates.DownloadInstallerAsync(info, progress);
            UpdateStatusText.Text = "下载完成，正在自动覆盖更新，应用将重启…";
            Process.Start(new ProcessStartInfo(installer) { UseShellExecute = true });
            // 旧版主动退场，避免覆盖时文件被占用、升级后新旧窗口并存
            await Task.Delay(800);
            Application.Current.Shutdown();
        }
        catch (Exception ex)
        {
            UpdateStatusText.Text = $"检查更新失败：{ex.Message}";
        }
        finally { CheckUpdateBtn.IsEnabled = true; }
    }

    private void RefreshLiveDiskCacheLabel()
    {
        if (LiveDiskCacheText == null) return;
        _ = Task.Run(() => _imageCache.GetDiskCacheStats()).ContinueWith(t =>
        {
            if (!t.IsCompletedSuccessfully) return;
            var (bytes, count) = t.Result;
            double mb = bytes / (1024.0 * 1024.0);
            Dispatcher.BeginInvoke(() =>
            {
                if (LiveDiskCacheText != null)
                    LiveDiskCacheText.Text = $"封面磁盘缓存：{mb:0.1} MB（{count} 张）";
            });
        });
    }

    private void ClearCoverCache_Click(object sender, RoutedEventArgs e)
    {
        _ = Task.Run(() => _imageCache.ClearDiskCache()).ContinueWith(t =>
        {
            int removed = t.IsCompletedSuccessfully ? t.Result : 0;
            Dispatcher.BeginInvoke(() =>
            {
                RefreshLiveDiskCacheLabel();
                RefreshLiveMemoryLabel();
                ShowToast(removed > 0 ? $"已清理 {removed} 张封面缓存" : "封面缓存已清空");
            });
        });
    }

    private void OpenAppDataDir_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "CloudLitePlayer");
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo("explorer.exe", dir) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ShowToast($"无法打开目录：{ex.Message}");
        }
    }

    private void OpenGitHubRepo_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo("https://github.com/buyikun/PureTune") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ShowToast($"无法打开链接：{ex.Message}");
        }
    }

    private async void SettingsNeteaseAuth_Click(object sender, RoutedEventArgs e)
    {
        if (_api.CurrentUser.IsLoggedIn)
        {
            _api.Logout();
            await ApplyUserProfileAsync(_api.CurrentUser);
            SaveStartupCache();
            RefreshSettingsDynamicInfo();
            ShowToast("已退出网易云账号");
        }
        else
        {
            CloseSettingsPanel();
            bool ok = await ShowLoginOverlayAsync(MusicSource.Netease);
            if (ok)
            {
                await ApplyUserProfileAsync(_api.CurrentUser);
                SaveStartupCache();
                ShowToast($"欢迎回来，{_api.CurrentUser.Nickname}");
            }
        }
    }

    private async void SettingsQQAuth_Click(object sender, RoutedEventArgs e)
    {
        if (_qq.HasCookie)
        {
            _qqPlaylistLoadGeneration++;
            _qqLikedIdsLoaded = false;
            _qqLikedExternalIds.Clear();
            _qq.ClearCookie();
            RemovePlaylistsFromSource(MusicSource.QQ);
            SyncSidebarPlaylistGroups();
            if (_activeSource == MusicSource.QQ)
                await RefreshAccountPanelAsync();
            UpdateSourceVisuals();
            RefreshSettingsDynamicInfo();
            ShowToast("已退出 QQ 音乐账号");
        }
        else
        {
            CloseSettingsPanel();
            bool ok = await ShowLoginOverlayAsync(MusicSource.QQ);
            if (ok)
            {
                if (_activeSource == MusicSource.QQ)
                    await RefreshAccountPanelAsync();
                UpdateSourceVisuals();
                ShowToast("QQ 音乐登录成功");
            }
        }
    }

    private void CrossPlatformLikeSync_Changed(object sender, RoutedEventArgs e)
    {
        if (_initializingSettings || CrossPlatformLikeSyncCheckBox == null)
            return;

        _settings.CrossPlatformLikeSync = CrossPlatformLikeSyncCheckBox.IsChecked == true;
        _settings.FavoriteSyncConfigured = true;
        AppSettingsService.Save(_settings);
        ShowToast(_settings.CrossPlatformLikeSync
            ? "已开启跨平台收藏同步，后续收藏会尝试匹配另一平台"
            : "已关闭跨平台收藏同步");
    }

    private void PerformanceOption_Changed(object sender, RoutedEventArgs e)
    {
        if (_initializingSettings) return;

        _settings.UltraLowMemoryMode = false;
        _settings.EnableAmbientMotion = true;
        _settings.EnableLyricBlur = ChkLyricBlur.IsChecked == true;

        if (!_settings.EnableLyricBlur)
        {
            foreach (var l in _lyrics) l.BlurRadius = 0;
        }

        AppSettingsService.Save(_settings);
        RefreshLiveMemoryLabel();
    }

    private void FpsPreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is string s && int.TryParse(s, out int fps))
        {
            _settings.TargetFps = fps;
            CurrentFpsText.Text = $"当前刷新率：{fps} Hz";
            UpdateFpsPresetVisuals();
            ApplyAmbientFrameRate(fps);
            AppSettingsService.Save(_settings);
            ShowToast($"刷新率已设为 {fps} Hz（重启应用后全界面生效）");
        }
    }

    private void FadePreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is string s && int.TryParse(s, out int ms))
        {
            _settings.PauseFadeMs = ms;
            _player.PauseFadeMs = ms;
            UpdateFadePresetVisuals();
            AppSettingsService.Save(_settings);
            ShowToast(ms <= 0 ? "已关闭暂停淡出" : $"暂停淡出已设为 {ms / 1000.0:0.##} 秒");
        }
    }

    private void FreeMemoryNow_Click(object sender, RoutedEventArgs e)
    {
        _playlistMemoryCache.Clear();
        TrimIdleMemory();
        RefreshLiveMemoryLabel();
        ShowToast("已释放闲置内存");
    }

    private void RefreshLiveMemoryLabel()
    {
        try
        {
            using var proc = Process.GetCurrentProcess();
            double mb = Math.Round(proc.WorkingSet64 / 1048576.0, 1);
            LiveMemoryText.Text = $"当前物理内存：{mb} MB";
        }
        catch { }
    }

    #endregion

    private void ImmersiveLyricsLayer_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_isLyricsViewOpen) return;
        var pos = e.GetPosition(ImmersiveLyricsLayer);
        if (Math.Abs(pos.X - _lastMousePos.X) < 3 && Math.Abs(pos.Y - _lastMousePos.Y) < 3)
            return;
        _lastMousePos = pos;

        if (_isImmersiveIdle)
            SetImmersiveIdleState(false);

        _idleHideTimer.Stop();
        _idleHideTimer.Start();
    }

    private void ImmersiveLyricsLayer_MouseLeave(object sender, MouseEventArgs e)
    {
        if (_isLyricsViewOpen && !_isDraggingSlider)
        {
            _idleHideTimer.Stop();
            _idleHideTimer.Start();
        }
    }

    private void SetImmersiveIdleState(bool idle)
    {
        if (_isImmersiveIdle == idle)
            return;
        _isImmersiveIdle = idle;

        var dur = TimeSpan.FromMilliseconds(idle ? 550 : 240);
        var ease = SharedEaseOutCubic;

        ImmersiveTopBar.BeginAnimation(OpacityProperty, new DoubleAnimation(idle ? 0.0 : 1.0, dur) { EasingFunction = ease });
        ImmersiveTopBar.IsHitTestVisible = !idle;

        ImmersiveControlsPanel.BeginAnimation(OpacityProperty, new DoubleAnimation(idle ? 0.0 : 1.0, dur) { EasingFunction = ease });
        ImmersiveControlsPanel.IsHitTestVisible = !idle;

        // Smoothly center the album artwork slightly downward when controls fade away
        var coverYAnim = new DoubleAnimation(idle ? 54.0 : 0.0, TimeSpan.FromMilliseconds(idle ? 600 : 320)) { EasingFunction = ease };
        BigCoverTranslate.BeginAnimation(TranslateTransform.YProperty, coverYAnim);
        BigCoverAuraTranslate.BeginAnimation(TranslateTransform.YProperty, coverYAnim);
    }

    private void OnTrackFinished(TrackItem track, int playedSeconds)
    {
        if (_scrobbledTrackId == track.Id)
            return;
        _scrobbledTrackId = track.Id;
        ReportTrackToSource(track, playedSeconds);
    }

    private void ReportCurrentTrackDurationIfNeeded()
    {
        var prev = _player.CurrentTrack;
        if (prev == null || _scrobbledTrackId == prev.Id)
            return;

        int secs = (int)_player.Position.TotalSeconds;
        if (secs >= 15)
        {
            _scrobbledTrackId = prev.Id;
            ReportTrackToSource(prev, secs);
        }
    }

    private void ReportTrackToSource(TrackItem track, int playedSeconds)
    {
        if (!_settings.ReportPlaybackToSource || playedSeconds < 15) return;
        string source = string.IsNullOrEmpty(track.LXSourceId) ? (track.Source == MusicSource.QQ ? "tx" : "wy") : track.LXSourceId;
        if (source == "wy" && _api.CurrentUser.IsLoggedIn)
        {
            long id = long.TryParse(track.LXTrackId, out var lxId) ? lxId : track.Id;
            _ = _api.ScrobbleTrackAsync(id, _currentSourcePlaylistId, playedSeconds);
        }
        else if (source == "tx" && _qq.HasCookie)
        {
            // QQ 客户端中目前只核实到 PlayRecentlyRead.GetPlayRecentlyInfo 与 SoundPowerSvr.QueryLevelDetailPage 读取接口，没有可信写入接口。
            DiagnosticLogger.Info("Scrobble", "QQ 播放上报暂未实现：未找到可核实的官方写入接口");
        }
    }

    private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        // 关窗前的最后一次“收听上报”必须在后台线程发起并稍等片刻：
        // 以前是先 fire-and-forget 再 Dispose HttpClient，请求会被直接取消，记录静默丢失。
        try
        {
            var prev = _player.CurrentTrack;
            int secs = (int)_player.Position.TotalSeconds;
            if (prev != null && _scrobbledTrackId != prev.Id && secs >= 15)
            {
                _scrobbledTrackId = prev.Id;
                if (_settings.ReportPlaybackToSource)
                {
                    string source = string.IsNullOrEmpty(prev.LXSourceId) ? (prev.Source == MusicSource.QQ ? "tx" : "wy") : prev.LXSourceId;
                    if (source == "wy" && _api.CurrentUser.IsLoggedIn)
                    {
                        long id = long.TryParse(prev.LXTrackId, out var lxId) ? lxId : prev.Id;
                        var flush = Task.Run(() => _api.ScrobbleTrackAsync(id, _currentSourcePlaylistId, secs));
                        flush.Wait(TimeSpan.FromMilliseconds(800));
                    }
                    else if (source == "tx" && _qq.HasCookie)
                        DiagnosticLogger.Info("Scrobble", "QQ 播放上报暂未实现：未找到可核实的官方写入接口");
                }
            }
        }
        catch { }

        try
        {
            _settings.Volume = _player.Volume;
            if (_player.CurrentTrack is TrackItem closingTrack && _player.Position.TotalSeconds > 3)
            {
                _settings.LastPositionSeconds = _player.Position.TotalSeconds;
                _settings.LastPositionTrackKey = closingTrack.CatalogTrackKey;
            }
            AppSettingsService.Save(_settings);
        }
        catch { }

        try { SaveStartupCache(); } catch { }

        _playTrackCts?.Cancel();
        _playTrackCts?.Dispose();
        _filterCts?.Cancel();
        _filterCts?.Dispose();
        _memoryTrimTimer.Stop();
        _idleTrimTimer.Stop();
        _fullscreenWatchTimer.Stop();
        _idleHideTimer.Stop();
        try { _desktopLyricsWindow?.Close(); } catch { }
        _desktopLyricsWindow = null;
        StopSmoothScroll();
        StopCoverRhythm();
        _peakMeter.Dispose();
        _player.Dispose();
        _api.Dispose();
        _imageCache.Dispose();
        _qq.Dispose();
    }

    /// <summary>
    /// 供 App 的全局异常兜底调用。只提示、不抛出、不阻塞。
    /// </summary>
    public void NotifyUnhandledError()
        => ShowToast("操作出错了，已写入日志（%APPDATA%\\CloudLitePlayer\\crash.log）");

    private async void ShowToast(string message)
    {
        _toastCts?.Cancel();
        _toastCts = new CancellationTokenSource();
        var ct = _toastCts.Token;

        ToastText.Text = message;
        ToastBanner.Visibility = Visibility.Visible;
        try
        {
            await Task.Delay(2600, ct);
            ToastBanner.Visibility = Visibility.Collapsed;
        }
        catch (OperationCanceledException) { }
    }

    private static string FormatTime(TimeSpan ts)
        => ts.TotalHours >= 1 ? $"{(int)ts.TotalHours}:{ts.Minutes:D2}:{ts.Seconds:D2}" : $"{ts.Minutes:D2}:{ts.Seconds:D2}";

    #endregion

    #region Apple Music Cover Rhythm Effect

    private readonly AudioPeakMeter _peakMeter = new();
    private bool _isCoverRhythmHooked;
    private long _lastBeatTicks;
    private double _beatEnvelope;
    private double _beatEnergyAvg;
    private double _beatPunch;
    private double _rhythmPhase;
    private double _fluidPhase;
    private System.Windows.Media.Imaging.BitmapSource? _lastSoftMeshBitmap;

    /// <summary>
    /// 在后台线程把专辑封面预模糊为一张 40x40 冻结位图（仅 6KB 内存，耗时 <0.4ms）。
    /// 渲染时交给 GPU 双线性放大即可得到丝滑高斯流光，彻底消除全屏 BlurEffect 的掉帧与显存暴涨。
    /// </summary>
    private static System.Windows.Media.Imaging.BitmapSource? CreateSoftMeshBitmap(System.Windows.Media.Imaging.BitmapSource source)
    {
        try
        {
            // 64x64 冻结位图仅占 ~16KB 内存，保留封面的真实色块与层次感，配合两次 radius=2 模糊呈现出柔和液态流光
            const int size = 64;
            var scaled = new System.Windows.Media.Imaging.TransformedBitmap(source, new ScaleTransform(
                (double)size / Math.Max(1, source.PixelWidth),
                (double)size / Math.Max(1, source.PixelHeight)));
            var fmt = new System.Windows.Media.Imaging.FormatConvertedBitmap(scaled, PixelFormats.Bgra32, null, 0);
            int stride = size * 4;
            var buf = new byte[size * stride];
            var tmp = new byte[size * stride];
            fmt.CopyPixels(buf, stride, 0);

            const int r = 2;
            const int div = r * 2 + 1;
            for (int pass = 0; pass < 2; pass++)
            {
                // Horizontal pass
                for (int y = 0; y < size; y++)
                {
                    int row = y * stride;
                    for (int x = 0; x < size; x++)
                    {
                        int b = 0, g = 0, rr = 0;
                        for (int k = -r; k <= r; k++)
                        {
                            int sx = Math.Clamp(x + k, 0, size - 1) * 4;
                            b += buf[row + sx];
                            g += buf[row + sx + 1];
                            rr += buf[row + sx + 2];
                        }
                        int dst = row + x * 4;
                        tmp[dst] = (byte)(b / div);
                        tmp[dst + 1] = (byte)(g / div);
                        tmp[dst + 2] = (byte)(rr / div);
                        tmp[dst + 3] = 255;
                    }
                }
                // Vertical pass
                for (int x = 0; x < size; x++)
                {
                    int col = x * 4;
                    for (int y = 0; y < size; y++)
                    {
                        int b = 0, g = 0, rr = 0;
                        for (int k = -r; k <= r; k++)
                        {
                            int sy = Math.Clamp(y + k, 0, size - 1) * stride + col;
                            b += tmp[sy];
                            g += tmp[sy + 1];
                            rr += tmp[sy + 2];
                        }
                        int dst = y * stride + col;
                        buf[dst] = (byte)(b / div);
                        buf[dst + 1] = (byte)(g / div);
                        buf[dst + 2] = (byte)(rr / div);
                        buf[dst + 3] = 255;
                    }
                }
            }

            // 适度提饱和度并柔化过亮区域，让不同封面色彩情绪更鲜明同时保证白色歌词清晰可读
            for (int i = 0; i < buf.Length; i += 4)
            {
                double b = buf[i];
                double g = buf[i + 1];
                double rr = buf[i + 2];
                double lum = 0.299 * rr + 0.587 * g + 0.114 * b;
                const double sat = 1.24;
                rr = lum + (rr - lum) * sat;
                g = lum + (g - lum) * sat;
                b = lum + (b - lum) * sat;
                // 压低极亮高光（如纯白封面），避免白色歌词对比度下降
                double scale = lum > 170 ? (170.0 / lum) * 0.92 : 0.88;
                buf[i] = (byte)Math.Clamp(b * scale, 10, 225);
                buf[i + 1] = (byte)Math.Clamp(g * scale, 10, 225);
                buf[i + 2] = (byte)Math.Clamp(rr * scale, 10, 225);
            }

            var wb = System.Windows.Media.Imaging.BitmapSource.Create(size, size, 96, 96, PixelFormats.Bgra32, null, buf, stride);
            wb.Freeze();
            return wb;
        }
        catch
        {
            return null;
        }
    }

    private void StartCoverRhythm()
    {
        if (_settings.UltraLowMemoryMode || !_settings.EnableAmbientMotion)
        {
            ResetCoverRhythmVisuals();
            return;
        }

        if (LyricsMeshImage1.Source == null && _lastSoftMeshBitmap != null)
        {
            LyricsMeshImage1.Source = _lastSoftMeshBitmap;
            LyricsMeshImage2.Source = _lastSoftMeshBitmap;
        }

        _lastBeatTicks = Stopwatch.GetTimestamp();
        if (!_isCoverRhythmHooked)
        {
            _isCoverRhythmHooked = true;
            CompositionTarget.Rendering += OnCoverRhythmRendering;
        }
    }

    private void StopCoverRhythm()
    {
        if (_isCoverRhythmHooked)
        {
            _isCoverRhythmHooked = false;
            CompositionTarget.Rendering -= OnCoverRhythmRendering;
        }
        ResetCoverRhythmVisuals();
    }

    private void ResetCoverRhythmVisuals()
    {
        _beatEnvelope = 0;
        _beatEnergyAvg = 0;
        _beatPunch = 0;
        if (BigCoverBeatScale != null)
        {
            BigCoverBeatScale.ScaleX = 1.0;
            BigCoverBeatScale.ScaleY = 1.0;
        }
        if (BigCoverBeatRotate != null)
            BigCoverBeatRotate.Angle = 0.0;
        if (BigCoverAuraScale != null)
        {
            BigCoverAuraScale.ScaleX = 1.0;
            BigCoverAuraScale.ScaleY = 1.0;
        }
        if (BigCoverAura != null)
            BigCoverAura.Opacity = 0.24;
        if (BigCoverSheen != null)
            BigCoverSheen.Opacity = 0.08;
        if (BigCoverSheenTranslate != null)
            BigCoverSheenTranslate.X = 0;
        if (LyricsMeshLayer != null)
            LyricsMeshLayer.Opacity = 0.74;
        if (AmbientBlobsLayer != null)
            AmbientBlobsLayer.Opacity = 0.62;
        if (Blob1Scale != null) { Blob1Scale.ScaleX = 1.0; Blob1Scale.ScaleY = 1.0; }
        if (Blob2Scale != null) { Blob2Scale.ScaleX = 1.0; Blob2Scale.ScaleY = 1.0; }
        if (Blob3Scale != null) { Blob3Scale.ScaleX = 1.0; Blob3Scale.ScaleY = 1.0; }
        if (Blob4Scale != null) { Blob4Scale.ScaleX = 1.0; Blob4Scale.ScaleY = 1.0; }
    }

    private void OnCoverRhythmRendering(object? sender, EventArgs e)
    {
        if (!_isLyricsViewOpen || WindowState == WindowState.Minimized || _isInLowPowerBackground || _settings.UltraLowMemoryMode || !_settings.EnableAmbientMotion)
        {
            StopCoverRhythm();
            return;
        }

        long now = Stopwatch.GetTimestamp();
        double rawDt = (now - _lastBeatTicks) / (double)Stopwatch.Frequency;
        // 封面律动与慢速呼吸最高 36Hz 采样即可极其丝滑，避免 144Hz 反复调 CoreAudio GetPeak 拉高 CPU
        double minFrameInterval = 1.0 / Math.Clamp(_settings.TargetFps, 30, 36);
        if (rawDt < minFrameInterval * 0.85)
            return;
        double dt = Math.Clamp(rawDt, 0.001, 0.05);
        _lastBeatTicks = now;

        // 暂停态下律动包络完全回落后自动挂起每帧回调（零空闲 CPU），点击播放立即无缝恢复
        if (!_player.IsPlaying && _beatEnvelope < 0.002 && _beatPunch < 0.002)
        {
            StopCoverRhythm();
            return;
        }

        double targetEnergy = 0.0;
        double targetPunch = 0.0;

        if (_player.IsPlaying)
        {
            _rhythmPhase += dt;
            float peak = _peakMeter.GetPeak();
            if (peak >= 0f)
            {
                // 实时音频能量跟随：快速捕捉鼓点/人声峰值，平滑回落
                double level = Math.Pow(Math.Clamp(peak, 0f, 1f), 0.85);
                _beatEnergyAvg += (level - _beatEnergyAvg) * (1.0 - Math.Exp(-3.2 * dt));
                double transient = Math.Max(0.0, level - _beatEnergyAvg * 0.92);
                targetEnergy = level;
                targetPunch = Math.Min(1.0, transient * 2.6);
            }
            else
            {
                // 若系统音频接口不可用，退回柔和有机呼吸律动
                targetEnergy = 0.25 + 0.18 * (0.5 + 0.5 * Math.Sin(_rhythmPhase * 2.4));
                targetPunch = 0.12 * Math.Pow(0.5 + 0.5 * Math.Sin(_rhythmPhase * 4.2), 3);
            }
        }

        // 帧率无关的指数平滑（60Hz / 120Hz / 144Hz 观感完全一致）
        double envRate = targetEnergy > _beatEnvelope ? 15.0 : 5.5;
        _beatEnvelope += (targetEnergy - _beatEnvelope) * (1.0 - Math.Exp(-envRate * dt));

        double punchRate = targetPunch > _beatPunch ? 22.0 : 7.5;
        _beatPunch += (targetPunch - _beatPunch) * (1.0 - Math.Exp(-punchRate * dt));

        // 柔和呼吸 + 节拍脉冲：Apple Music 克制而有生命力的封面律动
        double breath = _player.IsPlaying ? 0.0045 * Math.Sin(_rhythmPhase * 1.9) : 0.0;
        double coverScale = 1.0 + breath + _beatEnvelope * 0.018 + _beatPunch * 0.022;
        BigCoverBeatScale.ScaleX = coverScale;
        BigCoverBeatScale.ScaleY = coverScale;

        // 极轻微的律动浮摆（±0.42°），增加立体呼吸感而不眩晕
        double tilt = _player.IsPlaying
            ? Math.Sin(_rhythmPhase * 1.35) * (0.22 + _beatEnvelope * 0.24)
            : 0.0;
        BigCoverBeatRotate.Angle = tilt;

        // 封面背光光晕随鼓点扩散与提亮（独立于 BigCoverContainer 外部，不破坏封面 BitmapCache）
        double auraScale = 0.98 + _beatEnvelope * 0.14 + _beatPunch * 0.12;
        BigCoverAuraScale.ScaleX = auraScale;
        BigCoverAuraScale.ScaleY = auraScale;
        BigCoverAura.Opacity = Math.Clamp(0.20 + _beatEnvelope * 0.42 + _beatPunch * 0.26, 0.16, 0.86);

        // Apple Music 流光色块 & 模糊封面液态旋转背景（随音频能量加速流动、缩放、提亮）
        double flowSpeed = _player.IsPlaying
            ? (0.55 + _beatEnvelope * 1.65 + _beatPunch * 2.1)
            : 0.12;
        _fluidPhase += dt * flowSpeed;

        Mesh1Rotate.Angle = (_fluidPhase * 9.5) % 360.0;
        Mesh2Rotate.Angle = (120.0 - _fluidPhase * 7.2) % 360.0;
        double mesh1Scale = 1.82 + _beatEnvelope * 0.14 + _beatPunch * 0.10 + 0.05 * Math.Sin(_fluidPhase * 0.7);
        double mesh2Scale = 2.12 + _beatEnvelope * 0.16 + 0.06 * Math.Cos(_fluidPhase * 0.55);
        Mesh1Scale.ScaleX = mesh1Scale;
        Mesh1Scale.ScaleY = mesh1Scale;
        Mesh2Scale.ScaleX = mesh2Scale;
        Mesh2Scale.ScaleY = mesh2Scale;
        LyricsMeshLayer.Opacity = Math.Clamp(0.68 + _beatEnvelope * 0.16 + _beatPunch * 0.08, 0.64, 0.90);

        // 4 团动态流光色球随鼓点呼吸膨胀、交错游走（作为封面流光的补光层，避免盖住封面肌理）
        double b1 = 0.96 + _beatEnvelope * 0.18 + _beatPunch * 0.14 + 0.05 * Math.Sin(_fluidPhase * 0.9);
        double b2 = 0.96 + _beatEnvelope * 0.16 + _beatPunch * 0.10 + 0.05 * Math.Cos(_fluidPhase * 0.75);
        double b3 = 0.95 + _beatEnvelope * 0.20 + _beatPunch * 0.16 + 0.06 * Math.Sin(_fluidPhase * 1.1 + 1.2);
        double b4 = 0.92 + _beatEnvelope * 0.24 + _beatPunch * 0.20 + 0.07 * Math.Cos(_fluidPhase * 1.3 + 2.1);
        Blob1Scale.ScaleX = b1; Blob1Scale.ScaleY = b1;
        Blob2Scale.ScaleX = b2; Blob2Scale.ScaleY = b2;
        Blob3Scale.ScaleX = b3; Blob3Scale.ScaleY = b3;
        Blob4Scale.ScaleX = b4; Blob4Scale.ScaleY = b4;
        Blob4Translate.X = Math.Sin(_fluidPhase * 0.85) * 190.0;
        Blob4Translate.Y = Math.Cos(_fluidPhase * 0.65) * 130.0;
        AmbientBlobsLayer.Opacity = Math.Clamp(0.54 + _beatEnvelope * 0.16 + _beatPunch * 0.08, 0.50, 0.76);
    }

    #endregion

    #region Play Queue Drawer & Global Shortcuts

    private bool _isQueueOpen;

    private void QueueBtn_Click(object sender, RoutedEventArgs e)
    {
        SetQueueOpen(!_isQueueOpen);
    }

    private void CloseQueueBtn_Click(object sender, RoutedEventArgs e)
    {
        SetQueueOpen(false);
    }

    private void QueueOverlayBackdrop_MouseDown(object sender, MouseButtonEventArgs e)
    {
        SetQueueOpen(false);
    }

    private void QueuePanel_MouseDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
    }

    private void SetQueueOpen(bool open)
    {
        if (_isQueueOpen == open) return;
        _isQueueOpen = open;

        var ease = SharedEaseOutCubic;
        var dur = TimeSpan.FromMilliseconds(open ? 210 : 170);

        if (open)
        {
            if (_isSidebarDrawerOpen)
                SetSidebarDrawerOpen(false);

            RefreshQueueList();
            QueueOverlay.Visibility = Visibility.Visible;
            QueueOverlay.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, dur) { EasingFunction = ease });
            QueuePanelTranslate.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(340, 0, dur) { EasingFunction = ease });
        }
        else
        {
            QueuePanelTranslate.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(0, 340, dur) { EasingFunction = ease });
            var fadeOut = new DoubleAnimation(1, 0, dur) { EasingFunction = ease };
            fadeOut.Completed += (_, _) =>
            {
                if (!_isQueueOpen)
                    QueueOverlay.Visibility = Visibility.Collapsed;
            };
            QueueOverlay.BeginAnimation(OpacityProperty, fadeOut);
        }
    }

    private void RefreshQueueList()
    {
        var queue = _player.Queue;
        QueueListBox.ItemsSource = null;
        QueueListBox.ItemsSource = queue;
        if (queue.Count > 0 && !string.IsNullOrWhiteSpace(_queueSourceName))
        {
            QueueSourceText.Text = $"来自：{_queueSourceName}";
            QueueSourceText.ToolTip = _queueSourceName;
            QueueSourceText.Visibility = Visibility.Visible;
        }
        else
        {
            QueueSourceText.Text = string.Empty;
            QueueSourceText.ToolTip = null;
            QueueSourceText.Visibility = Visibility.Collapsed;
        }
        QueueCountText.Text = $"共 {queue.Count} 首歌曲";

        if (_player.CurrentTrack is TrackItem current)
        {
            QueueListBox.SelectedItem = current;
            QueueListBox.ScrollIntoView(current);
        }
    }

    private async void QueueListBox_Click(object sender, MouseButtonEventArgs e)
    {
        if (QueueListBox.SelectedItem is TrackItem track && track.Id != _player.CurrentTrack?.Id)
        {
            await PlayTrackAsync(track);
            RefreshQueueList();
        }
    }

    private async void QueueListBox_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (QueueListBox.SelectedItem is TrackItem track)
        {
            await PlayTrackAsync(track);
            RefreshQueueList();
        }
    }

    private void Window_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        MarkUserActivity();

        // 鼠标侧键返回（XButton1）：浏览歌单 / 歌手 / 专辑后一键返回上一页
        if (e.ChangedButton == MouseButton.XButton1)
        {
            if (BackNavBtn.IsEnabled)
            {
                BackNavBtn_Click(this, new RoutedEventArgs());
                e.Handled = true;
            }
        }
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        MarkUserActivity();

        // 输入框内打字时不拦截快捷键（Esc 除外）
        bool isTyping = Keyboard.FocusedElement is System.Windows.Controls.Primitives.TextBoxBase;

        if (e.Key == Key.Escape)
        {
            if (LoginOverlay.Visibility == Visibility.Visible)
            {
                LoginClose_Click(this, new RoutedEventArgs());
                e.Handled = true;
                return;
            }
            if (SettingsOverlay.Visibility == Visibility.Visible)
            {
                CloseSettings_Click(this, new RoutedEventArgs());
                e.Handled = true;
                return;
            }
            if (ArtistBioOverlay.Visibility == Visibility.Visible)
            {
                CloseArtistBio_Click(this, new RoutedEventArgs());
                e.Handled = true;
                return;
            }
            if (_isQueueOpen)
            {
                SetQueueOpen(false);
                e.Handled = true;
                return;
            }
            if (_isLyricsViewOpen)
            {
                CloseLyricsView_Click(this, new RoutedEventArgs());
                e.Handled = true;
                return;
            }
            return;
        }

        if (isTyping)
            return;

        bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;

        switch (e.Key)
        {
            case Key.Space:
                if (_player.CurrentTrack != null)
                {
                    _player.TogglePlayPause();
                    e.Handled = true;
                }
                break;

            case Key.Right:
                if (ctrl)
                {
                    NextBtn_Click(this, new RoutedEventArgs());
                    e.Handled = true;
                }
                else if (_player.CurrentTrack != null)
                {
                    _player.Seek(_player.Position + TimeSpan.FromSeconds(5));
                    e.Handled = true;
                }
                break;

            case Key.Left:
                if (ctrl)
                {
                    PrevBtn_Click(this, new RoutedEventArgs());
                    e.Handled = true;
                }
                else if (_player.CurrentTrack != null)
                {
                    _player.Seek(_player.Position - TimeSpan.FromSeconds(5));
                    e.Handled = true;
                }
                break;

            case Key.Up when ctrl:
                VolumeSlider.Value = Math.Clamp(VolumeSlider.Value + 0.05, 0.0, 1.0);
                e.Handled = true;
                break;

            case Key.Down when ctrl:
                VolumeSlider.Value = Math.Clamp(VolumeSlider.Value - 0.05, 0.0, 1.0);
                e.Handled = true;
                break;
        }
    }

    private void StatsRankRow_Click(object sender, MouseButtonEventArgs e)
    {
    }

    private void CarouselScrollBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not string tag)
            return;
        var parts = tag.Split(':');
        if (parts.Length != 2 || !double.TryParse(parts[1], out double delta))
            return;
        if (FindName(parts[0]) is not ScrollViewer sv)
            return;

        SmoothScrollHorizontal(sv, delta);
    }

    private void CarouselScroll_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is not ScrollViewer sv)
            return;

        // 按住 Shift 滚轮时横向丝滑滚动歌单；普通滚轮直接冒泡给外层 DiscoverView 做纵向滚动
        if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0)
        {
            SmoothScrollHorizontal(sv, e.Delta > 0 ? -320 : 320);
            e.Handled = true;
            return;
        }

        e.Handled = true;
        var forward = new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta)
        {
            RoutedEvent = UIElement.MouseWheelEvent,
            Source = sender
        };
        DiscoverView.RaiseEvent(forward);
    }

    private readonly Dictionary<ScrollViewer, (double Current, double Target)> _globalSmoothScrolls = [];
    private bool _isGlobalSmoothHooked;
    private long _lastGlobalScrollTicks;

    private void Window_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        MarkUserActivity();

        // 音量区域 / Shift 横向滚轮由各自处理器接管，不抢占
        if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0)
            return;

        if (e.OriginalSource is not DependencyObject origin)
            return;

        // 跳过音量滑杆区
        DependencyObject? cur = origin;
        while (cur != null)
        {
            if (cur is Slider)
                return;
            if (cur is FrameworkElement fe && fe.ToolTip is string tip && tip.Contains("音量"))
                return;
            cur = VisualTreeHelper.GetParent(cur);
        }

        // 查找最近的纵向可滚动 ScrollViewer（跳过横向歌单轮播栏，让纵滑直达外层 DiscoverView）
        ScrollViewer? targetSv = FindVerticalScrollViewer(origin);
        if (targetSv == null || targetSv.ScrollableHeight <= 0.5)
            return;

        // 歌词页手动滚轮时暂停自动居中 3.5 秒
        if (ReferenceEquals(targetSv, LyricsScrollViewer))
        {
            StopSmoothScroll();
            _manualScrollUntil = DateTime.UtcNow.AddSeconds(3.5);
        }

        double current = targetSv.VerticalOffset;
        double baseTarget = _globalSmoothScrolls.TryGetValue(targetSv, out var state) && Math.Abs(state.Current - current) < 8
            ? state.Target
            : current;

        double nextTarget = Math.Clamp(baseTarget - e.Delta * 0.92, 0.0, targetSv.ScrollableHeight);
        _globalSmoothScrolls[targetSv] = (current, nextTarget);

        if (!_isGlobalSmoothHooked)
        {
            _isGlobalSmoothHooked = true;
            _lastGlobalScrollTicks = Stopwatch.GetTimestamp();
            CompositionTarget.Rendering += OnGlobalSmoothScrollRendering;
        }

        e.Handled = true;
    }

    private static ScrollViewer? FindVerticalScrollViewer(DependencyObject start)
    {
        DependencyObject? cur = start;
        while (cur != null)
        {
            if (cur is ScrollViewer sv &&
                sv.VerticalScrollBarVisibility != ScrollBarVisibility.Disabled &&
                sv.ScrollableHeight > 0.5)
            {
                return sv;
            }
            cur = VisualTreeHelper.GetParent(cur);
        }
        return null;
    }

    private readonly List<ScrollViewer> _scrollActiveKeys = new(4);
    private readonly List<ScrollViewer> _scrollFinishedKeys = new(4);

    private void OnGlobalSmoothScrollRendering(object? sender, EventArgs e)
    {
        if (_globalSmoothScrolls.Count == 0)
        {
            _isGlobalSmoothHooked = false;
            CompositionTarget.Rendering -= OnGlobalSmoothScrollRendering;
            return;
        }

        long now = Stopwatch.GetTimestamp();
        double dt = Math.Clamp((now - _lastGlobalScrollTicks) / (double)Stopwatch.Frequency, 0.001, 0.05);
        _lastGlobalScrollTicks = now;

        // 帧率无关的指数惯性阻尼（60Hz / 120Hz / 144Hz 均为丝滑无极阻尼手感；复用缓冲列表，每帧零堆分配）
        double factor = 1.0 - Math.Exp(-13.5 * dt);
        _scrollActiveKeys.Clear();
        _scrollFinishedKeys.Clear();
        foreach (var key in _globalSmoothScrolls.Keys)
            _scrollActiveKeys.Add(key);

        for (int i = 0; i < _scrollActiveKeys.Count; i++)
        {
            var sv = _scrollActiveKeys[i];
            if (!_globalSmoothScrolls.TryGetValue(sv, out var state))
                continue;

            double target = Math.Clamp(state.Target, 0.0, sv.ScrollableHeight);
            double diff = target - state.Current;

            if (Math.Abs(diff) < 0.35 || !sv.IsVisible)
            {
                sv.ScrollToVerticalOffset(target);
                _scrollFinishedKeys.Add(sv);
            }
            else
            {
                double next = state.Current + diff * factor;
                sv.ScrollToVerticalOffset(next);
                _globalSmoothScrolls[sv] = (next, target);
            }
        }

        for (int i = 0; i < _scrollFinishedKeys.Count; i++)
            _globalSmoothScrolls.Remove(_scrollFinishedKeys[i]);

        if (_globalSmoothScrolls.Count == 0)
        {
            _isGlobalSmoothHooked = false;
            CompositionTarget.Rendering -= OnGlobalSmoothScrollRendering;
        }
    }

    private void SmoothScrollHorizontal(ScrollViewer sv, double delta)
    {
        double start = sv.HorizontalOffset;
        double target = Math.Clamp(start + delta, 0, sv.ScrollableWidth);
        if (Math.Abs(target - start) < 1)
            return;

        long startTicks = Stopwatch.GetTimestamp();
        const double durationSec = 0.30;
        EventHandler? handler = null;
        handler = (_, _) =>
        {
            double elapsed = (Stopwatch.GetTimestamp() - startTicks) / (double)Stopwatch.Frequency;
            double t = Math.Clamp(elapsed / durationSec, 0.0, 1.0);
            double eased = 1.0 - Math.Pow(1.0 - t, 3.0); // CubicEase Out
            sv.ScrollToHorizontalOffset(start + (target - start) * eased);
            if (t >= 1.0)
                CompositionTarget.Rendering -= handler;
        };
        CompositionTarget.Rendering += handler;
    }

    #endregion
}
