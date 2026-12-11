using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using Microsoft.Win32;

namespace CloudLitePlayer.Views;

public partial class InstallerWindow : Window
{
    private const string RegistryKeyPath = @"Software\CloudLitePlayer";
    private const string RegistryDirValue = "InstallDir";

    private readonly string _selfExe;
    private string _installDir = string.Empty;
    private string _targetExe = string.Empty;
    private bool _isUpgrade;

    public InstallerWindow()
    {
        InitializeComponent();

        _selfExe = Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule?.FileName ?? string.Empty;
        var initialDir = ResolveInitialInstallDir();
        ApplyInstallDir(initialDir);

        // 升级场景全自动：打开即覆盖更新并重启，不再等用户点按钮；首次安装才停在向导选目录。
        if (_isUpgrade)
        {
            SubtitleText.Text = "正在自动覆盖更新，登录状态与设置 100% 保留…";
            Loaded += async (_, _) =>
            {
                await Task.Delay(400);
                ActionBtn_Click(this, new RoutedEventArgs());
            };
        }
    }

    private static string ResolveInitialInstallDir()
    {
        // 1. If previously installed, remember the exact directory for seamless in-place upgrade
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RegistryKeyPath);
            if (key?.GetValue(RegistryDirValue) is string saved && !string.IsNullOrWhiteSpace(saved))
                return saved;
        }
        catch { }

        // 2. Prefer non-C fixed drive (D:\CloudLitePlayer, E:\CloudLitePlayer, ...)
        try
        {
            var nonCDrive = DriveInfo.GetDrives()
                .Where(d => d.IsReady && d.DriveType == DriveType.Fixed &&
                            !d.Name.StartsWith("C:", StringComparison.OrdinalIgnoreCase))
                .OrderBy(d => d.Name)
                .FirstOrDefault();

            if (nonCDrive != null)
                return Path.Combine(nonCDrive.RootDirectory.FullName, "CloudLitePlayer");
        }
        catch { }

        // 3. Fallback only if machine has only a C: drive
        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "CloudLitePlayer");
    }

    private void ApplyInstallDir(string dir)
    {
        _installDir = dir.TrimEnd('\\');
        _targetExe = Path.Combine(_installDir, "app", "PureTune.exe");
        _isUpgrade = File.Exists(_targetExe);

        PathText.Text = _installDir;
        if (_isUpgrade)
        {
            TitleText.Text = "更新 CloudLite Music";
            SubtitleText.Text = "已自动定位到上次安装目录，点击下方按钮将关闭旧程序并原地覆盖更新，登录状态与设置 100% 保留。";
            ActionBtnText.Text = "一键覆盖更新";
        }
        else
        {
            TitleText.Text = "安装 CloudLite Music";
            SubtitleText.Text = "默认安装到非 C 盘目录，可自由更改位置 · 免环境依赖，自动创建桌面快捷方式。";
            ActionBtnText.Text = "立即安装";
        }
    }

    private void BrowseBtn_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog
        {
            Title = "选择 CloudLite Music 安装目录",
            InitialDirectory = Directory.Exists(_installDir)
                ? _installDir
                : Path.GetDirectoryName(_installDir) ?? "D:\\"
        };

        if (dlg.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dlg.FolderName))
        {
            var chosen = dlg.FolderName;
            // Automatically append \CloudLitePlayer if user picks a root or generic folder
            if (!chosen.EndsWith("PureTune", StringComparison.OrdinalIgnoreCase) &&
                !File.Exists(Path.Combine(chosen, "app", "PureTune.exe")))
            {
                chosen = Path.Combine(chosen, "CloudLitePlayer");
            }
            ApplyInstallDir(chosen);
        }
    }

    private async void ActionBtn_Click(object sender, RoutedEventArgs e)
    {
        ActionBtn.IsEnabled = false;
        BrowseBtn.IsEnabled = false;
        try
        {
            int selfPid = Environment.ProcessId;

            // 1. Close any running installed CloudLitePlayer instances
            SetProgress(0.20, "正在关闭运行中的旧版本...");
            await Task.Run(() =>
            {
                foreach (var proc in Process.GetProcessesByName("PureTune"))
                {
                    if (proc.Id == selfPid) continue;
                    try
                    {
                        proc.Kill(entireProcessTree: false);
                        proc.WaitForExit(3000);
                    }
                    catch { }
                }
            });
            await Task.Delay(350);

            // 2. Copy the complete app/runtime payload, preserving user data outside installDir.
            SetProgress(0.55, _isUpgrade ? "正在原地覆盖更新程序..." : "正在安装程序文件...");
            Directory.CreateDirectory(_installDir);

            var runtimeInstaller = Path.Combine(AppContext.BaseDirectory, "runtime", "dotnet-runtime.exe");
            if (File.Exists(runtimeInstaller))
            {
                SetProgress(0.35, "正在安装 .NET Desktop Runtime...");
                var runtimeProcess = Process.Start(new ProcessStartInfo(runtimeInstaller, "/install /quiet /norestart") { UseShellExecute = true });
                if (runtimeProcess != null)
                {
                    await runtimeProcess.WaitForExitAsync();
                    if (runtimeProcess.ExitCode is not 0 and not 3010)
                        throw new InvalidOperationException($".NET Desktop Runtime 安装失败（{runtimeProcess.ExitCode}）");
                }
            }

            await Task.Run(() =>
            {
                var sourceApp = Path.Combine(AppContext.BaseDirectory, "app");
                if (!Directory.Exists(sourceApp))
                    sourceApp = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
                if (!Directory.Exists(sourceApp)) throw new InvalidOperationException("安装包缺少 app 目录");
                foreach (var sourceFile in Directory.EnumerateFiles(sourceApp, "*", SearchOption.AllDirectories))
                {
                    var relative = Path.GetRelativePath(sourceApp, sourceFile);
                    if (relative.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase)) continue;
                    var destination = Path.Combine(_installDir, "app", relative);
                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    CopyWithRetry(sourceFile, destination);
                }
            });

            // Save install path in HKCU so future updates automatically find and overwrite it
            try
            {
                using var key = Registry.CurrentUser.CreateSubKey(RegistryKeyPath);
                key?.SetValue(RegistryDirValue, _installDir);
            }
            catch { }

            // 3. Create / overwrite Desktop & Start Menu shortcuts (never duplicates)
            SetProgress(0.85, "正在更新桌面与开始菜单快捷方式...");
            await Task.Run(() =>
            {
                var desktopLnk = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                    "CloudLite Music.lnk");
                var startMenuLnk = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.Programs),
                    "CloudLite Music.lnk");

                var appDir = Path.GetDirectoryName(_targetExe)!;
                CreateShortcut(desktopLnk, _targetExe, appDir, "PureTune 音乐播放器");
                CreateShortcut(startMenuLnk, _targetExe, appDir, "PureTune 音乐播放器");
            });

            SetProgress(1.0, _isUpgrade ? "更新完成！正在启动最新版本..." : "安装完成！正在启动 CloudLite Music...");
            await Task.Delay(450);

            Process.Start(new ProcessStartInfo
            {
                FileName = _targetExe,
                WorkingDirectory = Path.GetDirectoryName(_targetExe)!,
                UseShellExecute = true
            });

            Application.Current.Shutdown();
        }
        catch (Exception ex)
        {
            StatusText.Text = $"安装/更新失败：{ex.Message}";
            ActionBtn.IsEnabled = true;
            BrowseBtn.IsEnabled = true;
            ActionBtnText.Text = "重试";
        }
    }

    private static void CopyWithRetry(string sourceFile, string destination)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                File.Copy(sourceFile, destination, overwrite: true);
                return;
            }
            catch (IOException) when (attempt < 20)
            {
                // 旧进程刚被杀/杀软扫描时文件可能短暂锁定：先把锁定的旧文件改名挪走再拷
                try
                {
                    if (File.Exists(destination))
                    {
                        var stale = destination + ".old-" + Guid.NewGuid().ToString("N")[..8];
                        File.Move(destination, stale);
                        try { File.Delete(stale); } catch { }
                        continue;
                    }
                }
                catch { }
                Thread.Sleep(500);
            }
        }
    }

    private void SetProgress(double ratio, string status)
    {
        StatusText.Text = status;
        ProgressFill.Width = Math.Max(0, 364 * Math.Clamp(ratio, 0.0, 1.0));
    }

    private static void CreateShortcut(string shortcutPath, string targetPath, string workingDir, string description)
    {
        try
        {
            var shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType == null) return;
            dynamic? shell = Activator.CreateInstance(shellType);
            if (shell == null) return;

            dynamic shortcut = shell.CreateShortcut(shortcutPath);
            shortcut.TargetPath = targetPath;
            shortcut.WorkingDirectory = workingDir;
            shortcut.Description = description;
            shortcut.IconLocation = $"{targetPath},0";
            shortcut.Save();
            Marshal.FinalReleaseComObject(shortcut);
            Marshal.FinalReleaseComObject(shell);
        }
        catch { }
    }

    private void Header_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
            DragMove();
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Application.Current.Shutdown();
}
