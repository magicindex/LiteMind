using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using LiteMind.Client.App.Platform;
using LiteMind.Client.Core;

namespace LiteMind.Client.App;

public partial class MainWindow : Window
{
    private readonly IInputService _hooks = PlatformFactory.InputService;
    private readonly IInputBackend _input = PlatformFactory.Input;
    private readonly IWindowProbe _windows = PlatformFactory.WindowLocator;
    private readonly IOverlay _overlay;
    private readonly IScreenMatcher _matcher = PlatformFactory.CreateScreenMatcher();
    /// <summary>实际注入执行器的找图器：登录后若服务端开启 serverVision，会把 _matcher 包成服务端兜底装饰器。</summary>
    private IScreenMatcher _effectiveMatcher;
    /// <summary>服务端是否开启了 serverVision 兜底（登录时从 /api/settings 拉取并缓存）。</summary>
    private bool _serverVisionEnabled;
    /// <summary>服务端是否开启了 serverOcr 文字识别（定位文字/文字附近点击/文字判断）。</summary>
    private bool _ocrEnabled;
    private readonly ClientSettings _settings;

    private ServerClient? _server;
    private ExecutionReporter? _executionReporter;
    private List<ProjectDoc> _projects = new();
    /// <summary>与 _projects 平行：true 表示该行是尚未上传服务器的本地项目（列表显示 LOCAL 标志）。</summary>
    private List<bool> _projectLocalOnly = new();
    /// <summary>与 _projects 平行：true 表示该行是本次运行期间缓存的服务器项目（退出软件后失效）。</summary>
    private List<bool> _projectCached = new();
    /// <summary>服务器项目的会话缓存：连接后下拉到内存，退出软件前可离线执行，重启后需重新拉取。</summary>
    private readonly Dictionary<string, ProjectDoc> _serverCache = new();
    private List<StepDoc> _lastRecording = new();
    private CancellationTokenSource? _runCts;
    private System.Threading.Timer? _heartbeatTimer;
    private int _heartbeatBusy;
    private long _heartbeatDueTicks;
    /// <summary>最近一次心跳错误文本与时间：相同错误 60 秒内只记一次日志，避免刷屏。</summary>
    private string? _lastHeartbeatError;
    private DateTime _lastHeartbeatErrorAt;
    private System.Threading.Timer? _assignmentTimer;
    private int _promptOpen;
    /// <summary>远程任务轮询是否正在进行：请求超时（15s）比轮询周期（5s）长，忙时直接跳过避免叠加。</summary>
    private int _pollBusy;
    private bool _recording;
    /// <summary>录制中的人工卡片弹窗是否打开：期间按停止快捷键只关闭弹窗，不结束录制。</summary>
    private bool _humanDialogOpen;
    private string _recordingAction = "";
    private int _recordingCount;
    private bool _miniByRecording;
    private bool _miniByExecution;
    private bool _miniByFlow;
    private int _runTotalLoops;
    private int _runCurrentLoop;
    private string _currentStepName = "";
    /// <summary>当前执行到的卡片序号（从 1 开始），显示在 mini 右侧圆环里，便于快速定位出错卡片。</summary>
    private int _currentStepIndex;
    private string _lastLogLine = "";
    /// <summary>日志框只保留最近 300 行：执行命令的日志会持续累积，不设上限会一直涨内存。</summary>
    private const int MaxLogLines = 300;
    private readonly Queue<string> _logLines = new();
    private readonly BoundedLogBuffer _logBuffer = new(MaxPendingLogLines);
    private DispatcherTimer? _logFlushTimer;
    private int _logFlushScheduled;
    /// <summary>UI 卡住时也只保留最近 500 条待显示日志，避免后台任务把 Dispatcher 和内存一起压垮。</summary>
    private const int MaxPendingLogLines = 500;
    private string? _activeAssignmentId;
    private TrayIcon? _tray;
    private bool _exiting;
    private bool _mini;
    private PixelPoint _savedPosition;
    private double _savedWidth = 1020;
    private double _savedHeight = 720;
    private bool _savedTopmost;
    private PixelPoint? _miniDragOrigin;
    private Point _miniDragStart;
    private bool _miniGoldWasActive;
    private DispatcherTimer? _positionSaveTimer;

    public MainWindow()
    {
        InitializeComponent();

        TransparencyLevelHint = new[] { WindowTransparencyLevel.Transparent };
        ProjectsList.AddHandler(PointerPressedEvent, OnProjectsPointerPressed, RoutingStrategies.Tunnel);

        _overlay = PlatformFactory.CreateOverlay();
        // 默认直接用本地找图器；登录后若服务端开启 serverVision，会包装成服务端兜底装饰器。
        _effectiveMatcher = _matcher;
        // 覆盖层的倒计时事件本来就在 UI 线程触发，直接更新，避免每帧再向 Dispatcher 投递一次。
        _overlay.CountdownStarted += () =>
        {
            if (_runCts != null) MiniRing.IsVisible = true;
        };
        _overlay.CountdownProgress += p =>
        {
            if (_runCts != null) MiniRing.Progress = p;
        };
        _overlay.CountdownEnded += () => MiniRing.Progress = 0;
        _settings = SettingsStore.Load();
        // 服务器项目只在本次运行期间缓存：上次运行落盘的服务器副本启动时清掉，连接后重新拉取。
        LocalProjectStore.PurgeSynced();
        // 启动时优先回到上次拖动后的位置；没有记录或该位置已不在任何屏幕内则保持居中显示。
        RestoreSavedWindowPosition();
        PositionChanged += (_, _) => ScheduleSaveWindowPosition();
        UpdateServerDisplay();

        _hooks.ToggleRecordingRequested += () => Dispatcher.UIThread.Post(() => ToggleRecording());
        _hooks.StopRecordingRequested += () => Dispatcher.UIThread.Post(() =>
        {
            // 录制中的人工弹窗打开时，停止快捷键交给弹窗自行处理（Esc 关闭弹窗并恢复录制）。
            if (_humanDialogOpen)
            {
                return;
            }
            if (_recording)
            {
                StopRecording();
            }
        });
        _hooks.HumanStepRecorded += request => Dispatcher.UIThread.Post(async () =>
        {
            await HandleRecordedHumanStepAsync(request);
        });
        _hooks.TextStepRecorded += request => Dispatcher.UIThread.Post(async () =>
        {
            await HandleRecordedTextStepAsync(request);
        });
        _hooks.StopRequested += () => Dispatcher.UIThread.Post(() => StopExecution());
        _hooks.Log += message => Dispatcher.UIThread.Post(() => AppendLog(message));
        _hooks.ActionReported += message => Dispatcher.UIThread.Post(() =>
        {
            _recordingAction = message;
            UpdateRecordingMiniText();
        });
        _hooks.StepCountChanged += count => Dispatcher.UIThread.Post(() =>
        {
            _recordingCount = count;
            UpdateRecordingMiniText();
        });
        _hooks.SetShortcuts(_settings.Shortcuts);
        _hooks.Start();

        Opened += OnOpened;
        AutoStartBox.IsChecked = AutoStart.IsEnabled();
        FindImagePositioningBox.IsChecked = _settings.FindImagePositioning;
        AutoAcceptBox.IsChecked = _settings.AutoAcceptTasks;
        HighPrecisionTaskBox.IsChecked = _settings.HighPrecisionTask;
        ApplyShortcutLabels();
        ReportShortcutIssuesOnStartup();
        Closing += OnClosing;
    }

    private async void OnOpened(object? sender, EventArgs e)
    {
        // 窗口从托盘恢复时会再次触发 Opened，初始化只做一次，避免重复创建托盘图标与重复连接
        Opened -= OnOpened;
        try
        {
            VersionText.Text = $"{AppInfo.Product} · {AppInfo.VersionDisplay} · 开发者 {AppInfo.Author} · 分发协议 {AppInfo.License}";
            if (!PlatformFactory.HasInputPermission)
            {
                AppendLog("未获得「辅助功能」权限：请到 系统设置 → 隐私与安全性 → 辅助功能 勾选 LiteMind 并重启客户端，否则无法录制全局键鼠、F9/F10/Esc 热键不可用。");
            }
            // 先完成首帧渲染，再把托盘和键鼠钩子放到后台优先级初始化，缩短窗口可见耗时。
            Dispatcher.UIThread.Post(() =>
            {
                _hooks.Start();
                SetupTray();
            }, DispatcherPriority.Background);
            // 单机模式：启动不连接服务器，直接进入本地项目库，可独立录制/保存/执行。
            if (_settings.OfflineMode)
            {
                EnterStandalone();
            }
            else
            {
                await ConnectAsync();
            }
        }
        catch (Exception ex)
        {
            AppendLocalLog($"初始化主窗口失败：{ex.Message}");
        }
    }

    private void SetupTray()
    {
        // 托盘图标只创建一次：重复创建会在通知区域留下多个相同图标
        if (_tray != null)
        {
            return;
        }
        var menu = new NativeMenu();

        var showItem = new NativeMenuItem("显示主窗口");
        showItem.Click += (_, _) => Dispatcher.UIThread.Post(ShowFromTray);

        var recordItem = new NativeMenuItem("开始录制");
        recordItem.Click += (_, _) => Dispatcher.UIThread.Post(() =>
        {
            if (!_recording)
            {
                StartRecording();
            }
        });

        var stopItem = new NativeMenuItem("停止录制");
        stopItem.Click += (_, _) => Dispatcher.UIThread.Post(() =>
        {
            if (_recording)
            {
                StopRecording();
            }
        });

        var exitItem = new NativeMenuItem("退出");
        exitItem.Click += (_, _) => Dispatcher.UIThread.Post(ExitApp);

        menu.Items.Add(showItem);
        menu.Items.Add(new NativeMenuItemSeparator());
        menu.Items.Add(recordItem);
        menu.Items.Add(stopItem);
        menu.Items.Add(new NativeMenuItemSeparator());
        menu.Items.Add(exitItem);

        _tray = new TrayIcon
        {
            Icon = new WindowIcon(AssetLoader.Open(new Uri("avares://LiteMind.Client.App/Assets/litemind.png"))),
            ToolTipText = "弱机智能 LiteMind",
            Menu = menu,
            IsVisible = true
        };
        _tray.Clicked += (_, _) => Dispatcher.UIThread.Post(ShowFromTray);
    }

    private void ShowFromTray()
    {
        Show();
        WindowState = WindowState.Normal;
        RestoreAfterRestore();
        Activate();
    }

    /// <summary>恢复上次记录的窗口位置；没有记录或该位置已不在任何屏幕内时返回，保持启动居中。</summary>
    private void RestoreSavedWindowPosition()
    {
        if (_settings.WindowLeft is not { } left || _settings.WindowTop is not { } top)
        {
            return;
        }
        var saved = new PixelPoint(left, top);
        if (!IsPositionOnScreen(saved))
        {
            return;
        }
        WindowStartupLocation = WindowStartupLocation.Manual;
        Position = saved;
    }

    /// <summary>从最小化或托盘恢复时，若系统把窗口挪到了屏幕外，重新放到上次记录的位置或屏幕中央。</summary>
    private void RestoreAfterRestore()
    {
        if (_mini)
        {
            return;
        }
        if (IsPositionOnScreen(Position))
        {
            return;
        }
        if (_settings.WindowLeft is { } left && _settings.WindowTop is { } top)
        {
            var saved = new PixelPoint(left, top);
            if (IsPositionOnScreen(saved))
            {
                Position = saved;
                return;
            }
        }
        if (Screens.Primary is { } screen)
        {
            var area = screen.WorkingArea;
            var scale = screen.Scaling;
            Position = new PixelPoint(
                area.X + (int)Math.Round((area.Width - Bounds.Width * scale) / 2),
                area.Y + (int)Math.Round((area.Height - Bounds.Height * scale) / 2));
        }
    }

    /// <summary>判断窗口左上角是否落在某块屏幕的可用区域内（保留标题栏拖动区域，避免窗口整体在屏幕外）。</summary>
    private bool IsPositionOnScreen(PixelPoint position)
    {
        const int minVisibleWidth = 120;
        const int minVisibleHeight = 40;
        foreach (var screen in Screens.All)
        {
            var area = screen.WorkingArea;
            if (position.X + minVisibleWidth > area.X && position.X < area.Right
                && position.Y + minVisibleHeight > area.Y && position.Y < area.Bottom)
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>拖动/缩放过程中频繁写盘没有意义，停止变化 500ms 后再记录窗口位置。</summary>
    private void ScheduleSaveWindowPosition()
    {
        if (_positionSaveTimer == null)
        {
            _positionSaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            _positionSaveTimer.Tick += (_, _) =>
            {
                _positionSaveTimer?.Stop();
                SaveWindowPosition();
            };
        }
        _positionSaveTimer.Stop();
        _positionSaveTimer.Start();
    }

    /// <summary>把当前窗口左上角记录到设置里；mini 模式、最小化状态和屏幕外的坐标不记录。</summary>
    private void SaveWindowPosition()
    {
        if (_mini || WindowState != WindowState.Normal)
        {
            return;
        }
        var position = Position;
        // 最小化时系统会把窗口坐标推到 -32000 附近，这类值直接丢弃。
        if (position.X < -10000 || position.Y < -10000 || !IsPositionOnScreen(position))
        {
            return;
        }
        if (_settings.WindowLeft == position.X && _settings.WindowTop == position.Y)
        {
            return;
        }
        _settings.WindowLeft = position.X;
        _settings.WindowTop = position.Y;
        SettingsStore.Save(_settings);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == WindowStateProperty && WindowState == WindowState.Normal)
        {
            RestoreAfterRestore();
        }
    }

    private void ExitApp()
    {
        if (_exiting)
        {
            return;
        }
        _exiting = true;
        // 托盘退出必须结束整个应用，而不是只关主窗口；隐藏的流程/动效窗口也可能持有消息循环。
        _runCts?.Cancel();
        _heartbeatTimer?.Dispose();
        _assignmentTimer?.Dispose();
        _tray?.Dispose();
        _tray = null;
        if (Application.Current?.ApplicationLifetime is Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.Shutdown();
            return;
        }
        Close();
    }

    private async Task ConnectAsync()
    {
        // 已处于单机模式：不连接服务器，直接使用本地项目库。
        if (_settings.OfflineMode)
        {
            EnterStandalone();
            return;
        }
        try
        {
            // 服务器地址与账号改在登录窗口填写；主界面只读显示组合地址。
            // 无记住的会话令牌（或尚未保存服务器地址）时先弹窗认证，
            // 弹窗内可修改服务器地址——回调会据此重建 ServerClient。
            if (string.IsNullOrEmpty(_settings.SessionToken) || string.IsNullOrEmpty(_settings.ServerUrl))
            {
                if (!await ShowClientLoginAsync())
                {
                    // 用户取消认证：进入单机模式，离网功能照常可用。
                    EnterStandalone();
                    return;
                }
            }
            else
            {
                _server?.Dispose();
                _server = new ServerClient(_settings.ServerUrl, _settings.ClientToken);
                _server.SetSessionToken(_settings.SessionToken);
            }

            RegisterResult result;
            try
            {
                result = await RegisterCurrentAsync();
            }
            catch (ApiException ex) when (ex.StatusCode == 401)
            {
                // 记住的会话已失效：清除后重新认证一次。
                ClearSessionToken();
                if (!await ShowClientLoginAsync())
                {
                    EnterStandalone();
                    return;
                }
                result = await RegisterCurrentAsync();
            }

            _server.SetToken(result.Token);
            _settings.ClientToken = result.Token;
            _settings.OfflineMode = false;
            SettingsStore.Save(_settings);

            SetStatusText("已连接 · " + result.Name);
            AppendLog($"已连接 {_settings.ServerUrl}，终端 ID {result.ClientId}");
            StartHeartbeat();
            StartAssignmentPolling();
            // 联网后先同步服务器项目到本地库，再询问是否有本地项目需要上传。
            await SyncProjectsAsync();
            // 根据注册响应里的 serverVision 开关，决定是否把本地找图器包装成服务端兜底装饰器。
            ApplyServerVision(result.ServerVision);
            // 记录服务端 OCR 开关：定位文字 / 文字附近点击 / 文字判断步骤依赖它。
            _ocrEnabled = result.ServerOcr;
        }
        catch (Exception ex)
        {
            AppendLog("连接失败：" + ex.Message);
            // 连接失败：回退到本地项目库，保证离网时仍可录制/保存/执行；
            // 不持久化 OfflineMode，下次启动会再试一次服务器。
            EnterStandalone(persist: false);
        }
    }

    /// <summary>进入单机模式：断开并清理服务器相关资源，加载本地项目库。
    /// persist=false 用于连接失败的临时回退，不记住选择（下次启动仍尝试连接服务器）。</summary>
    private void EnterStandalone(bool persist = true)
    {
        _server?.Dispose();
        _server = null;
        // 单机/连接失败时回退纯本地找图器（服务端不可达，兜底无意义）。
        _effectiveMatcher = _matcher;
        _serverVisionEnabled = false;
        _ocrEnabled = false;
        _heartbeatTimer?.Dispose();
        _heartbeatTimer = null;
        _assignmentTimer?.Dispose();
        _assignmentTimer = null;
        if (persist)
        {
            _settings.OfflineMode = true;
            SettingsStore.Save(_settings);
        }
        UpdateServerDisplay();
        SetStatusText("单机模式 · 本地项目库");
        AppendLog(persist
            ? "已进入单机模式：不连接服务器，项目保存在本地，可手工执行选中项目。"
            : "服务器不可用，已切换到本地项目库（仍可录制、保存、执行选中项目）。");
        _ = RefreshProjectsAsync();
    }

    /// <summary>
    /// 根据服务端 serverVision 开关切换找图器：开启则把本地 _matcher 包成服务端兜底装饰器；
    /// 关闭则回退纯本地。需要 _server 已连接（非 null）。
    /// </summary>
    private void ApplyServerVision(bool enabled)
    {
        _serverVisionEnabled = enabled;
        if (enabled && _server != null)
        {
            _effectiveMatcher = new ServerVisionMatcher(
                _matcher, _server,
                PlatformFactory.CaptureRegionGray,
                AppendLog);
            AppendLog("服务端视觉识别已启用：本地找图失败时将由服务端重算兜底。");
        }
        else
        {
            _effectiveMatcher = _matcher;
        }
    }

    /// <summary>从本地项目库加载项目到列表（单机模式专用）。</summary>
    private void LoadLocalProjects()
    {
        try
        {
            // 本地项目每次都加载；本次运行已从服务器下拉的项目追加在后面（缓存行）。
            _projects = LocalProjectStore.List();
            _projectLocalOnly = Enumerable.Repeat(false, _projects.Count).ToList();
            _projectCached = Enumerable.Repeat(false, _projects.Count).ToList();
            foreach (var cached in _serverCache.Values.OrderByDescending(p => p.UpdatedAt))
            {
                if (_projects.Any(p => p.Id == cached.Id))
                {
                    continue;
                }
                _projects.Add(cached);
                _projectLocalOnly.Add(false);
                _projectCached.Add(true);
            }
            ShowProjects();
            AppendLog(_serverCache.Count > 0
                ? $"已加载 {_projects.Count} 个本地项目（含 {_serverCache.Count} 个本次会话缓存的服务器项目，关闭软件后需重新拉取）"
                : $"已加载 {_projects.Count} 个本地项目（{LocalProjectStore.FolderPath}）");
        }
        catch (Exception ex)
        {
            AppendLog("加载本地项目失败：" + ex.Message);
        }
    }

    /// <summary>按 _projects 与来源标志生成列表显示文本：未上传本地项目带 LOCAL，会话缓存的服务器项目带「缓存」。</summary>
    private void ShowProjects()
    {
        ProjectsList.ItemsSource = _projects
            .Select((project, i) => IsLocalRow(i)
                ? $"〔LOCAL〕{project.Name}（{project.Steps.Count} 节点）"
                : IsCachedRow(i)
                    ? $"{project.Name}（{project.Steps.Count} 节点 · 缓存）"
                    : $"{project.Name}（{project.Steps.Count} 节点）")
            .ToList();
    }

    /// <summary>该行是否是仅存在于本地（未上传服务器）的项目。</summary>
    private bool IsLocalRow(int index) => index >= 0 && index < _projectLocalOnly.Count && _projectLocalOnly[index];

    /// <summary>该行是否是本次运行期间从服务器下拉的缓存项目。</summary>
    private bool IsCachedRow(int index) => index >= 0 && index < _projectCached.Count && _projectCached[index];

    /// <summary>读取用于执行/编辑的项目：优先本地文件，其次会话缓存，最后列表里的对象。</summary>
    private ProjectDoc GetLocalOrCached(int index)
    {
        var id = _projects[index].Id;
        return LocalProjectStore.Get(id) ?? _serverCache.GetValueOrDefault(id) ?? _projects[index];
    }

    /// <summary>把服务器项目放入本次运行的内存缓存（退出软件后失效）。</summary>
    private void CacheProject(ProjectDoc project)
    {
        if (string.IsNullOrEmpty(project.Id))
        {
            return;
        }
        _serverCache[project.Id] = project;
    }

    /// <summary>重新拉取单个服务器项目并刷新会话缓存；失败不影响界面。</summary>
    private async Task RefreshCacheEntryAsync(string projectId)
    {
        var server = _server;
        if (server == null || string.IsNullOrEmpty(projectId))
        {
            return;
        }
        try
        {
            CacheProject(await server.GetProjectAsync(projectId, CancellationToken.None));
        }
        catch
        {
            // 拉取失败保持旧缓存。
        }
    }

    /// <summary>在线读取单个项目：成功则刷新会话缓存；服务器暂时不可用但本次运行已缓存过该项目时，
    /// 回退到缓存继续执行，避免网络抖动导致已下拉的项目无法使用。</summary>
    private async Task<ProjectDoc> FetchOnlineProjectAsync(string projectId)
    {
        try
        {
            var project = await _server!.GetProjectAsync(projectId, CancellationToken.None);
            CacheProject(project);
            return project;
        }
        catch (Exception ex)
        {
            var cached = _serverCache.GetValueOrDefault(projectId);
            if (cached == null)
            {
                throw;
            }
            AppendLog($"从服务器读取项目失败（{ex.Message}），已使用本次会话缓存继续。");
            return cached;
        }
    }

    /// <summary>刷新主界面只读的服务器地址显示：http://ip:端口@用户名。</summary>
    private void UpdateServerDisplay()
    {
        if (_settings.OfflineMode && _server == null)
        {
            ServerDisplayBox.Text = "单机模式 · 本地项目库（不连接服务器）";
            return;
        }
        var url = _settings.ServerUrl ?? "";
        var user = _settings.Username ?? "";
        ServerDisplayBox.Text = string.IsNullOrEmpty(user) ? url : $"{url}@{user}";
    }

    /// <summary>弹出账号认证窗；成功则把会话令牌写入 ServerClient，并按「记住我」决定是否持久化。返回 false 表示用户取消。</summary>
    private async Task<bool> ShowClientLoginAsync()
    {
        if (_exiting)
        {
            return false;
        }
        // 等待连接期间主窗口可能被关闭到托盘 / 隐藏：以隐藏窗口为 Owner 的模态窗会定位到屏幕外，
        // 表现为「点了没反应」。这里先确保主窗口可见并激活再弹认证窗。
        if (!IsVisible)
        {
            Show();
        }
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }
        Activate();
        var win = new ClientLoginWindow(_settings.ServerUrl, _settings.AuthUsername,
            async (url, u, p) =>
            {
                // 用户可能在认证窗里改了服务器地址：用新地址重建客户端再登录。
                _server?.Dispose();
                _server = new ServerClient(url, _settings.ClientToken);
                _settings.ServerUrl = url;
                return await _server.LoginAsync(u, p, CancellationToken.None);
            });
        var res = await win.ShowDialog<LoginResult?>(this);
        if (res == null || !res.Ok)
        {
            return false;
        }
        var remember = win.RememberMe;
        _settings.ServerUrl = win.ServerUrl;
        _settings.SessionToken = remember ? _server!.SessionToken : "";
        _settings.AuthUsername = remember ? res.Username : "";
        _settings.Username = res.Username;
        SettingsStore.Save(_settings);
        UpdateServerDisplay();
        return true;
    }

    /// <summary>采集当前主屏幕的分辨率与 DPI 缩放（供录制基线 / 执行环境校验复用）。</summary>
    private ScreenInfo CaptureCurrentScreenInfo()
    {
        var screen = Screens.Primary;
        var b = screen?.Bounds ?? new PixelRect(0, 0, 0, 0);
        return new ScreenInfo { Width = b.Width, Height = b.Height, DpiScale = screen?.Scaling ?? 1.0 };
    }

    /// <summary>用当前 ServerClient 会话令牌向服务器注册本终端。</summary>
    private async Task<RegisterResult> RegisterCurrentAsync()
    {
        var screen = Screens.Primary;
        var bounds = screen?.Bounds ?? new PixelRect(0, 0, 1920, 1080);
        var scale = screen?.Scaling ?? 1.0;
        return await _server!.RegisterAsync(new RegisterRequest
        {
            Name = string.IsNullOrWhiteSpace(_settings.ClientName) ? Environment.MachineName : _settings.ClientName,
            Owner = _settings.Username,
            Hostname = Environment.MachineName,
            Os = RuntimeInformation.OSDescription,
            Version = AppInfo.Version,
            Screen = CaptureCurrentScreenInfo()
        }, CancellationToken.None);
    }

    /// <summary>清除已记住的会话令牌（内存与落盘），用于 401 过期后强制重新认证。</summary>
    private void ClearSessionToken()
    {
        _settings.SessionToken = "";
        _server?.SetSessionToken("");
        SettingsStore.Save(_settings);
    }

    private void StartHeartbeat()
    {
        _heartbeatTimer?.Dispose();
        Interlocked.Exchange(ref _heartbeatDueTicks, 0);
        _heartbeatTimer = new System.Threading.Timer(async _ =>
        {
            // async Timer 回调可能跨周期重叠；同一时间只允许一个心跳请求。
            if (Interlocked.Exchange(ref _heartbeatBusy, 1) == 1)
            {
                return;
            }
            try
            {
                var server = _server;
                if (server == null)
                {
                    return;
                }
                var aid = _activeAssignmentId;
                var nowTicks = DateTime.UtcNow.Ticks;
                if (nowTicks < Interlocked.Read(ref _heartbeatDueTicks))
                {
                    return;
                }
                // 执行中或人工操作中 2 秒一次，确保管理端停止指令和终端状态及时生效；空闲 10 秒一次。
                var busy = aid != null || ClientActivity.State != ClientActivity.Idle;
                var interval = busy ? TimeSpan.FromSeconds(2) : TimeSpan.FromSeconds(10);
                Interlocked.Exchange(ref _heartbeatDueTicks, DateTime.UtcNow.Add(interval).Ticks);
                string? stepLabel = null;
                if (aid != null)
                {
                    // 优先上报最新执行日志（管理端小卡片实时显示）；没有日志时退回步骤描述。
                    var log = _lastLogLine;
                    if (!string.IsNullOrWhiteSpace(log))
                    {
                        stepLabel = log;
                    }
                    else
                    {
                        var name = _currentStepName;
                        stepLabel = $"循环 {_runCurrentLoop}/{_runTotalLoops} · {(string.IsNullOrWhiteSpace(name) ? "准备中" : name)}";
                    }
                }
                var cancelIds = await server.HeartbeatAsync(CancellationToken.None, aid, _runCurrentLoop, stepLabel);
                // 心跳恢复正常：清空上次错误，之后再失败会重新记录一条日志。
                _lastHeartbeatError = null;
                // 管理端点击「停止」：取消当前远程流程，效果等同按 Esc。
                if (aid != null && cancelIds.Contains(aid))
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        // 网络回调可能晚于任务收尾，旧任务的取消指令不能影响下一次执行。
                        if (_activeAssignmentId != aid)
                        {
                            return;
                        }
                        AppendLog("收到管理端停止指令，正在停止当前流程…");
                        _runCts?.Cancel();
                    });
                }
                Dispatcher.UIThread.Post(() =>
                {
                    // 网络恢复：从“连接失败”切回绿色已连接；执行中不覆盖其状态。
                    if (StatusText.Text == "连接失败" && _runCts == null)
                    {
                        SetStatusText("已连接 · 空闲");
                    }
                });
            }
            catch (Exception ex)
            {
                // 心跳每 2~10 秒一次，同样的失败若逐条写日志会把界面刷满：
                // 相同错误 60 秒内只记一次，恢复后再失败会重新记录。
                var msg = ex.Message;
                var now = DateTime.UtcNow;
                var firstOrChanged = msg != _lastHeartbeatError || (now - _lastHeartbeatErrorAt).TotalSeconds >= 60;
                _lastHeartbeatError = msg;
                if (firstOrChanged)
                {
                    _lastHeartbeatErrorAt = now;
                }
                Dispatcher.UIThread.Post(() =>
                {
                    if (firstOrChanged)
                    {
                        AppendLog("心跳失败：" + msg);
                    }
                    // 网络不通：执行中保留“执行中”，其余情况置红。
                    if (_runCts == null)
                    {
                        SetStatusText("连接失败");
                    }
                });
            }
            finally
            {
                Interlocked.Exchange(ref _heartbeatBusy, 0);
            }
        }, null, TimeSpan.Zero, TimeSpan.FromSeconds(1));
    }

    private async Task RefreshProjectsAsync()
    {
        // 单机模式：从本地项目库加载，不走网络。
        if (_server == null)
        {
            LoadLocalProjects();
            return;
        }
        try
        {
            var serverProjects = (await _server.GetProjectsAsync(CancellationToken.None))
                .OrderByDescending(project => project.UpdatedAt)
                .ToList();
            // 服务器项目在前，未上传的本地项目追加在后面并标 LOCAL，方便手动上传。
            // 即使与服务器项目同名也照常显示（否则用户看不到这些未上传的项目）。
            var pending = LocalProjectStore.List()
                .Where(p => !p.Uploaded)
                .OrderByDescending(p => p.UpdatedAt)
                .ToList();
            _projects = serverProjects.Concat(pending).ToList();
            _projectLocalOnly = Enumerable.Repeat(false, serverProjects.Count)
                .Concat(Enumerable.Repeat(true, pending.Count))
                .ToList();
            _projectCached = Enumerable.Repeat(false, _projects.Count).ToList();
            ShowProjects();
            AppendLog(pending.Count > 0
                ? $"已加载 {serverProjects.Count} 个服务器项目，另有 {pending.Count} 个本地项目未上传（标 LOCAL）"
                : $"已加载 {serverProjects.Count} 个项目");
        }
        catch (Exception ex)
        {
            AppendLog("刷新项目失败：" + ex.Message);
        }
    }

    /// <summary>按当前连接状态重新加载项目列表：离线读本地库，在线读服务器并附上未上传的本地项目。</summary>
    private async Task ReloadProjectsAsync()
    {
        if (_server == null)
        {
            LoadLocalProjects();
        }
        else
        {
            await RefreshProjectsAsync();
        }
    }

    /// <summary>联网后的项目同步：
    /// 1) 把服务器项目下拉到内存缓存：本次运行期间可离线执行，关闭软件后失效、下次连接重新拉取；
    /// 2) 发现未上传的本地项目时先询问，确认后再逐个上传，重名由用户选择处理方式。</summary>
    private async Task SyncProjectsAsync()
    {
        var server = _server;
        if (server == null)
        {
            return;
        }
        try
        {
            var serverProjects = (await server.GetProjectsAsync(CancellationToken.None)).ToList();
            // 只移除服务器上已不存在的缓存项；单个项目拉取失败时保留旧缓存，避免断网后丢项目。
            var serverIds = new HashSet<string>(serverProjects.Select(p => p.Id), StringComparer.Ordinal);
            foreach (var stale in _serverCache.Keys.Where(id => !serverIds.Contains(id)).ToList())
            {
                _serverCache.Remove(stale);
            }
            foreach (var serverProject in serverProjects)
            {
                try
                {
                    // 列表接口可能不含卡片，取完整项目再缓存。
                    var full = serverProject.Steps.Count > 0
                        ? serverProject
                        : await server.GetProjectAsync(serverProject.Id, CancellationToken.None);
                    _serverCache[serverProject.Id] = full;
                }
                catch (Exception ex)
                {
                    AppendLog($"下载项目「{serverProject.Name}」失败：{ex.Message}");
                }
            }
            AppendLog($"已从服务器下拉 {_serverCache.Count} 个项目到本地缓存（本次运行可离线执行，关闭软件后需重新拉取）。");

            var pending = LocalProjectStore.List()
                .Where(p => !p.Uploaded)
                .OrderByDescending(p => p.UpdatedAt)
                .ToList();
            if (pending.Count > 0)
            {
                var choice = await new ChoiceWindow(
                    "发现本地项目",
                    $"本地有 {pending.Count} 个尚未上传到服务器的项目：\n{string.Join("、", pending.Select(p => p.Name))}\n\n是否上传到服务器？",
                    new[] { "上传到服务器", "暂不上传" }).ShowDialog<int>(this);
                if (choice == 0)
                {
                    foreach (var local in pending)
                    {
                        await PromptUploadLocalAsync(server, local, serverProjects);
                    }
                }
                else
                {
                    AppendLog($"已发现 {pending.Count} 个未上传的本地项目（列表标 LOCAL），本次未上传。");
                }
            }
        }
        catch (Exception ex)
        {
            AppendLog("项目同步失败：" + ex.Message);
        }
        finally
        {
            await RefreshProjectsAsync();
        }
    }
    /// <summary>上传单个未同步的本地项目；重名时让用户选择重命名上传 / 覆盖服务器项目 / 跳过。</summary>
    private async Task PromptUploadLocalAsync(ServerClient server, ProjectDoc local, List<ProjectDoc> serverProjects)
    {
        try
        {
            var name = local.Name;
            while (true)
            {
                var conflict = serverProjects.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.Ordinal));
                if (conflict == null)
                {
                    break;
                }
                var action = await new ChoiceWindow(
                    "项目重名",
                    $"服务器已存在同名项目「{conflict.Name}」，本地项目「{local.Name}」如何处理？",
                    new[] { "重命名后上传", "覆盖服务器项目", "跳过" }).ShowDialog<int>(this);
                if (action == 0)
                {
                    var input = await new NamePromptWindow(
                        local.Name + " 副本",
                        "重命名后上传",
                        "输入新的项目名称",
                        "用新名称上传，服务器上的同名项目保持不变。").ShowDialog<string?>(this);
                    if (string.IsNullOrWhiteSpace(input))
                    {
                        AppendLog($"已跳过本地项目「{local.Name}」。");
                        return;
                    }
                    // 新名称可能仍与服务器项目重名：回到循环重新校验。
                    name = input.Trim();
                    continue;
                }
                if (action == 1)
                {
                    await server.UpdateProjectAsync(conflict.Id, name, local.Steps, CancellationToken.None);
                    MarkUploaded(local, conflict.Id);
                    CacheProject(new ProjectDoc
                    {
                        Id = conflict.Id,
                        Name = name,
                        Steps = local.Steps,
                        CreatedAt = conflict.CreatedAt,
                        UpdatedAt = DateTimeOffset.Now,
                        Uploaded = true,
                        ServerId = conflict.Id
                    });
                    AppendLog($"本地项目「{local.Name}」已覆盖服务器同名项目。");
                    return;
                }
                AppendLog($"已跳过本地项目「{local.Name}」。");
                return;
            }

            var created = await server.UploadProjectAsync(name, local.Steps, CancellationToken.None);
            MarkUploaded(local, created.Id);
            CacheProject(new ProjectDoc
            {
                Id = created.Id,
                Name = name,
                Steps = local.Steps,
                CreatedAt = created.CreatedAt,
                UpdatedAt = created.UpdatedAt,
                Uploaded = true,
                ServerId = created.Id
            });
            serverProjects.Add(created);
            AppendLog($"本地项目「{name}」已上传到服务器。");
        }
        catch (Exception ex)
        {
            AppendLog($"上传本地项目「{local.Name}」失败：{ex.Message}");
        }
    }

    private static void MarkUploaded(ProjectDoc local, string serverId)
    {
        local.Uploaded = true;
        local.ServerId = serverId;
        LocalProjectStore.Save(local);
    }

    private void ToggleRecording()
    {
        if (_recording)
        {
            StopRecording();
        }
        else
        {
            StartRecording();
        }
    }

    private void StartRecording()
    {
        if (int.TryParse((ClickDelayBox.Text ?? "").Trim(), out var delayMs))
        {
            delayMs = Math.Max(0, delayMs);
            ClickDelayBox.Text = delayMs.ToString();
            _hooks.SetClickDelayMs(delayMs);
        }
        _hooks.StartRecording(HomeBeforeRecordBox.IsChecked == true);
        _recording = true;
        _recordingAction = "";
        _recordingCount = 0;
        RecordButtonText.Text = "停止录制 (" + _settings.Shortcuts.Get(ShortcutAction.ToggleRecording) + ")";
        _miniByRecording = EnterMiniMode();
        UpdateMiniTheme();
        UpdateRecordingMiniText();
        AppendLog($"开始录制。按 {_settings.Shortcuts.Get(ShortcutAction.ToggleRecording)} 或 {_settings.Shortcuts.Get(ShortcutAction.StopExecution)} 停止，" +
                  $"按 {_settings.Shortcuts.Get(ShortcutAction.InsertHumanAssist)} / {_settings.Shortcuts.Get(ShortcutAction.InsertHumanInput)} / " +
                  $"{_settings.Shortcuts.Get(ShortcutAction.InsertHumanChoice)} 插入人工卡片，" +
                  $"{_settings.Shortcuts.Get(ShortcutAction.InsertText)} 录入文本。");
    }

    private void StopRecording()
    {
        _lastRecording = _hooks.StopRecording();
        _recording = false;
        RecordButtonText.Text = "开始录制 (" + _settings.Shortcuts.Get(ShortcutAction.ToggleRecording) + ")";
        if (_miniByRecording)
        {
            _miniByRecording = false;
            ExitMiniMode();
        }
        UpdateMiniTheme();
        SetStatusText(StatusText.Text ?? (_server == null ? "单机模式 · 空闲" : "已连接 · 空闲"));
        Activate();
        AppendLog($"录制结束，共 {_lastRecording.Count} 个节点。");
        if (string.IsNullOrWhiteSpace(ProjectNameBox.Text))
        {
            ProjectNameBox.Text = "录制 " + DateTime.Now.ToString("MM-dd HH:mm");
        }
    }

    /// <summary>录制/执行时统一使用右下角简约胶囊窗体；返回是否由本次调用进入 mini。</summary>
    private bool EnterMiniMode()
    {
        if (_mini)
        {
            return false;
        }
        OnMiniClick(null, new RoutedEventArgs());
        return true;
    }

    private void ExitMiniMode()
    {
        if (_mini)
        {
            OnExpandClick(null, new RoutedEventArgs());
        }
    }

    /// <summary>
    /// mini 胶囊三态配色：绿色=正常/空闲，红色=录制中，黄色=自动化任务执行中。
    /// 同时驱动鎏金旋转边界与倒数动环的显隐；非 mini 或非执行态时鎏金停止动画。
    /// </summary>
    private void UpdateMiniTheme()
    {
        if (_recording)
        {
            MiniPill.Background = new SolidColorBrush(Color.Parse("#FFF6FA"));
            MiniPill.BorderBrush = new SolidColorBrush(Color.Parse("#F7C8DA"));
            MiniExpandButton.Background = new SolidColorBrush(Color.Parse("#FCE3EE"));
            MiniExpandGlyph.Stroke = new SolidColorBrush(Color.Parse("#D6337A"));
            MiniBrandText.Foreground = new SolidColorBrush(Color.Parse("#B4527F"));
            MiniStatusText.Foreground = new SolidColorBrush(Color.Parse("#9D174D"));
            MiniDot.Background = new SolidColorBrush(Color.Parse("#EC4899"));
            MiniDot.IsVisible = true;
            MiniRing.IsVisible = false;
            MiniStepIndex.IsVisible = false;
            MiniLoopText.IsVisible = false;
            MiniEscHint.IsVisible = true;
            MiniEscHint.Foreground = new SolidColorBrush(Color.Parse("#B4527F"));
            MiniGold.IsActive = false;
        }
        else if (_runCts != null)
        {
            MiniPill.Background = new SolidColorBrush(Color.Parse("#FFFBEB"));
            MiniPill.BorderBrush = new SolidColorBrush(Color.Parse("#F3D98A"));
            MiniExpandButton.Background = new SolidColorBrush(Color.Parse("#FEF3C7"));
            MiniExpandGlyph.Stroke = new SolidColorBrush(Color.Parse("#B45309"));
            MiniBrandText.Foreground = new SolidColorBrush(Color.Parse("#B45309"));
            MiniStatusText.Foreground = new SolidColorBrush(Color.Parse("#78350F"));
            MiniDot.IsVisible = false;
            MiniRing.IsVisible = true;
            MiniLoopText.Foreground = new SolidColorBrush(Color.Parse("#B45309"));
            MiniEscHint.IsVisible = true;
            MiniEscHint.Foreground = new SolidColorBrush(Color.Parse("#B45309"));
            MiniGold.IsActive = _mini;
        }
        else
        {
            MiniPill.Background = new SolidColorBrush(Color.Parse("#FCFDFC"));
            MiniPill.BorderBrush = new SolidColorBrush(Color.Parse("#E7EDE9"));
            MiniExpandButton.Background = new SolidColorBrush(Color.Parse("#E8F7EF"));
            MiniExpandGlyph.Stroke = new SolidColorBrush(Color.Parse("#087544"));
            MiniBrandText.Foreground = new SolidColorBrush(Color.Parse("#5E6B64"));
            MiniStatusText.Foreground = new SolidColorBrush(Color.Parse("#101C16"));
            MiniDot.IsVisible = true;
            MiniRing.IsVisible = false;
            MiniStepIndex.IsVisible = false;
            MiniLoopText.IsVisible = false;
            MiniEscHint.IsVisible = false;
            MiniGold.IsActive = false;
        }
    }

    /// <summary>执行中刷新 mini 右侧循环次数与中央文本（当前步骤 · 循环 i/total）。</summary>
    private void UpdateExecutionMiniText()
    {
        if (!_mini || _runCts == null)
        {
            return;
        }
        var name = string.IsNullOrWhiteSpace(_currentStepName) ? "执行中" : _currentStepName;
        // 右侧圆环中央显示当前卡片序号，方便一眼定位执行到第几步、出错在哪张卡片。
        MiniStepIndex.Text = _currentStepIndex > 0 ? _currentStepIndex.ToString() : "";
        MiniStepIndex.IsVisible = _currentStepIndex > 0;
        MiniRing.ShowCenterDot = _currentStepIndex <= 0;
        if (_runTotalLoops > 1)
        {
            MiniStatusText.Text = $"{name} · 循环 {_runCurrentLoop}/{_runTotalLoops}";
            var remaining = Math.Max(1, _runTotalLoops - _runCurrentLoop + 1);
            MiniLoopText.Text = $"剩余 {remaining} 次";
            MiniLoopText.IsVisible = true;
        }
        else
        {
            MiniStatusText.Text = name;
            MiniLoopText.IsVisible = false;
        }
    }

    private void UpdateRecordingMiniText()
    {
        if (!_mini || !_recording)
        {
            return;
        }
        var text = string.IsNullOrWhiteSpace(_recordingAction) ? "录制中" : "录制中 · " + _recordingAction;
        if (_recordingCount > 0)
        {
            text += $" · {_recordingCount} 节点";
        }
        MiniStatusText.Text = text;
        MiniDot.Background = new SolidColorBrush(Color.Parse("#EC4899"));
    }

    private void StopExecution()
    {
        if (_runCts == null)
        {
            AppendLog("当前没有正在执行的任务。");
            return;
        }
        _runCts.Cancel();
        AppendLog("已请求停止执行。");
    }

    private void OnConnectClick(object? sender, RoutedEventArgs e)
    {
        // 用户主动点“连接服务器”：退出单机模式，尝试连接。
        _settings.OfflineMode = false;
        SettingsStore.Save(_settings);
        _ = ConnectAsync();
    }

    private void OnRefreshClick(object? sender, RoutedEventArgs e) => _ = RefreshProjectsAsync();

    private void OnRecordClick(object? sender, RoutedEventArgs e) => ToggleRecording();

    private void OnStopClick(object? sender, RoutedEventArgs e) => StopExecution();

    private void OnStopRecordClick(object? sender, RoutedEventArgs e)
    {
        if (_recording)
        {
            StopRecording();
        }
        else
        {
            AppendLog("当前没有正在录制。");
        }
    }

    private void OnAutoStartClick(object? sender, RoutedEventArgs e)
    {
        var enabled = AutoStartBox.IsChecked == true;
        AutoStart.SetEnabled(enabled);
        AppendLog(enabled ? "已开启开机自启（后台启动到托盘）。" : "已关闭开机自启。");
    }

    private void OnFindImagePositioningClick(object? sender, RoutedEventArgs e)
    {
        _settings.FindImagePositioning = FindImagePositioningBox.IsChecked == true;
        SettingsStore.Save(_settings);
        AppendLog(_settings.FindImagePositioning
            ? "已开启找图定位：点击/拖动前用参考模板校正落点（手动校准过的节点仍按精确坐标执行）。"
            : "已切换为高精度定位：严格按录制/校准坐标点击，不做找图校正。");
    }

    private void OnAutoAcceptClick(object? sender, RoutedEventArgs e)
    {
        _settings.AutoAcceptTasks = AutoAcceptBox.IsChecked == true;
        SettingsStore.Save(_settings);
        AppendLog(_settings.AutoAcceptTasks
            ? "已开启自动接受任务：收到远程任务后倒计时 10 秒自动执行（弹窗内可点「忽略」或按 Esc 取消）。"
            : "已关闭自动接受任务：收到远程任务需手动确认。");
    }

    private void OnHighPrecisionTaskClick(object? sender, RoutedEventArgs e)
    {
        _settings.HighPrecisionTask = HighPrecisionTaskBox.IsChecked == true;
        SettingsStore.Save(_settings);
        AppendLog(_settings.HighPrecisionTask
            ? "已开启高精度任务：任何卡片异常都会暂停并弹窗，由人工选择继续（重试当前卡片）或退出。"
            : "已关闭高精度任务：卡片异常按原重试/失败策略处理。");
    }

    /// <summary>缩放到屏幕右下角的 mini 模式。</summary>
    private void OnMiniClick(object? sender, RoutedEventArgs e)
    {
        if (_mini)
        {
            return;
        }
        _savedPosition = Position;
        _savedWidth = Width;
        _savedHeight = Height;
        _savedTopmost = Topmost;
        _mini = true;

        FullView.IsVisible = false;
        MiniView.IsVisible = true;
        MinWidth = 0;
        MinHeight = 0;
        CanResize = false;
        Topmost = true;
        SystemDecorations = SystemDecorations.None;
        Background = Avalonia.Media.Brushes.Transparent;
        Width = 300;
        Height = 64;

        var screen = Screens.Primary;
        if (screen != null)
        {
            var area = screen.WorkingArea;
            var scale = screen.Scaling;
            Position = new PixelPoint(
                area.Right - (int)Math.Round(Width * scale) - 24,
                area.Bottom - (int)Math.Round(Height * scale) - 24);
        }
        if (_recording)
        {
            UpdateRecordingMiniText();
        }
        UpdateMiniTheme();
        AppendLog("已切换到 mini 模式，点击圆形“展开窗口”恢复完整页面。");
    }

    /// <summary>从 mini 模式恢复到完整页面。</summary>
    private void OnExpandClick(object? sender, RoutedEventArgs e)
    {
        if (!_mini)
        {
            return;
        }
        _mini = false;

        MiniView.IsVisible = false;
        FullView.IsVisible = true;
        MinWidth = 880;
        MinHeight = 620;
        CanResize = true;
        Topmost = _savedTopmost;
        SystemDecorations = SystemDecorations.Full;
        Background = new SolidColorBrush(Color.Parse("#F3F6F4"));
        Width = _savedWidth > 0 ? _savedWidth : 1020;
        Height = _savedHeight > 0 ? _savedHeight : 720;
        Position = _savedPosition;
        UpdateMiniTheme();
    }

    private void OnMiniExpandPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            return;
        }
        e.Handled = true;
        OnExpandClick(null, new RoutedEventArgs());
    }

    private void OnMiniPillPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            return;
        }
        _miniDragOrigin = Position;
        _miniDragStart = e.GetPosition(this);
        e.Pointer.Capture(MiniPill);
        e.Handled = true;
        // 拖动期间暂停鎏金旋转动画，避免 16ms 重绘与窗口移动叠加造成频闪/卡顿。
        _miniGoldWasActive = MiniGold.IsActive;
        MiniGold.IsActive = false;
    }

    private void OnMiniPillPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_miniDragOrigin is not { } origin)
        {
            return;
        }
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            _miniDragOrigin = null;
            return;
        }
        var position = e.GetPosition(this);
        var scale = RenderScaling;
        var dx = (position.X - _miniDragStart.X) * scale;
        var dy = (position.Y - _miniDragStart.Y) * scale;
        // 节流：累计位移不足 2 物理像素时不更新窗口位置，减少合成器重绘压力。
        if (Math.Abs(dx) < 2 && Math.Abs(dy) < 2)
        {
            return;
        }
        Position = new PixelPoint(
            origin.X + (int)Math.Round(dx),
            origin.Y + (int)Math.Round(dy));
    }

    private void OnMiniPillPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        _miniDragOrigin = null;
        e.Pointer.Capture(null);
        // 松手后恢复鎏金旋转动画（若原状态为激活）。
        if (_miniGoldWasActive)
        {
            MiniGold.IsActive = true;
        }
    }

    private void SetStatusText(string text)
    {
        StatusText.Text = text;
        MiniStatusText.Text = text;
        // 已连接绿色、执行中琥珀色、单机模式蓝色、网络不通（未连接/连接失败）红色。
        var color = text.StartsWith("执行中") ? "#F59E0B"
            : text.StartsWith("已连接") ? "#22C55E"
            : text.StartsWith("单机") ? "#0EA5E9"
            : "#EF4444";
        var brush = new SolidColorBrush(Color.Parse(color));
        StatusDot.Fill = brush;
        MiniDot.Background = brush;
    }

    private void OnClearRecordingClick(object? sender, RoutedEventArgs e)
    {
        _hooks.ClearRecording();
        _lastRecording = new();
        ProjectNameBox.Text = "";
        AppendLog("已新建录制（清除上一次未保存的录制）。");
    }

    /// <summary>新建录制快捷键（默认 Ctrl+N，可在快捷键设置里改）：主窗口聚焦且非录制、非文本输入时触发。</summary>
    private void OnMainWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (_recording || e.Source is TextBox)
        {
            return;
        }
        // 新建录制的按键可在快捷键设置里自定义（默认 Ctrl+N）。
        var pressed = AvaloniaShortcutKeys.Compose(e);
        if (pressed != null && ShortcutKeys.Matches(_settings.Shortcuts.NewRecording, pressed))
        {
            OnClearRecordingClick(null, new RoutedEventArgs());
            e.Handled = true;
        }
    }

    /// <summary>打开全局快捷键设置页；保存后立即生效并写入配置文件。</summary>
    private async void OnShortcutsClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            var dialog = new ShortcutSettingsWindow(_settings.Shortcuts);
            var result = await dialog.ShowDialog<ShortcutSettings?>(this);
            if (result == null)
            {
                return;
            }
            _settings.Shortcuts = result;
            SettingsStore.Save(_settings);
            _hooks.SetShortcuts(_settings.Shortcuts);
            ApplyShortcutLabels();
            AppendLog("快捷键设置已保存并生效。");
        }
        catch (Exception ex)
        {
            AppendLocalLog($"保存快捷键设置失败：{ex.Message}");
        }
    }

    /// <summary>启动时检查已保存的快捷键：有冲突或风险时在日志里提示，避免用户不知道按键为何异常。</summary>
    private void ReportShortcutIssuesOnStartup()
    {
        var result = ShortcutKeys.Validate(_settings.Shortcuts);
        if (result.Errors.Count > 0)
        {
            AppendLocalLog("检测到快捷键冲突（同一按键被多个动作占用或按键无效），请打开右上角「快捷键」修正。");
        }
        if (result.Warnings.Count > 0)
        {
            AppendLocalLog("快捷键提示：存在系统保留组合键或 Esc 复用，可在右上角「快捷键」中调整。");
        }
    }

    /// <summary>把当前快捷键显示到录制区按钮与提示文案上。</summary>
    private void ApplyShortcutLabels()
    {
        var shortcuts = _settings.Shortcuts;
        var toggle = shortcuts.Get(ShortcutAction.ToggleRecording);
        var stop = shortcuts.Get(ShortcutAction.StopExecution);
        var newRecording = shortcuts.Get(ShortcutAction.NewRecording);
        RecordButtonText.Text = (_recording ? "停止录制 (" : "开始录制 (") + toggle + ")";
        StopRecordText.Text = "停止录制 (" + stop + ")";
        NewRecordingText.Text = "新建录制 (" + newRecording + ")";
        MiniEscHint.Text = "按 " + stop + " 退出";
        ShortcutHintText.Text = $"{toggle} 开始 / 停止录制，{stop} 停止录制 / 停止执行，{newRecording} 新建录制；" +
                                $"录制中 {shortcuts.Get(ShortcutAction.InsertHumanAssist)} / {shortcuts.Get(ShortcutAction.InsertHumanInput)} / " +
                                $"{shortcuts.Get(ShortcutAction.InsertHumanChoice)} 插入人工卡片，{shortcuts.Get(ShortcutAction.InsertText)} 录入文本";
    }

    private async void OnSaveProjectClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (_lastRecording.Count == 0)
            {
                AppendLog("没有可保存的录制。");
                return;
            }

            var autoName = "录制 " + DateTime.Now.ToString("MM-dd HH:mm");
            var dialog = new NamePromptWindow(autoName);
            var name = await dialog.ShowDialog<string?>(this);
            if (name == null)
            {
                return;
            }
            name = name.Trim();
            if (name.Length == 0)
            {
                name = autoName;
            }

            // 单机模式：保存到本地项目库。
            if (_server == null)
            {
                try
                {
                    var project = new ProjectDoc
                    {
                        Id = Guid.NewGuid().ToString("N"),
                        Name = name,
                        Steps = _lastRecording,
                        CreatedAt = DateTimeOffset.Now,
                        UpdatedAt = DateTimeOffset.Now,
                        RecordedScreen = CaptureCurrentScreenInfo()
                    };
                    LocalProjectStore.Save(project);
                    ProjectNameBox.Text = name;
                    AppendLog($"已保存到本地项目库「{project.Name}」，ID {project.Id}");
                    LoadLocalProjects();
                }
                catch (Exception ex)
                {
                    AppendLog("保存失败：" + ex.Message);
                }
                return;
            }

            try
            {
                var project = await _server.UploadProjectAsync(name, _lastRecording, CancellationToken.None);
                ProjectNameBox.Text = name;
                // 放进本次会话缓存：断网后仍可执行，重启后随连接重新拉取。
                CacheProject(new ProjectDoc
                {
                    Id = project.Id,
                    Name = project.Name,
                    Steps = _lastRecording,
                    CreatedAt = project.CreatedAt,
                    UpdatedAt = project.UpdatedAt,
                    Uploaded = true,
                    ServerId = project.Id
                });
                AppendLog($"已保存项目「{project.Name}」，ID {project.Id}");
                await RefreshProjectsAsync();
            }
            catch (Exception ex)
            {
                AppendLog("保存失败：" + ex.Message);
            }
        }
        catch (Exception ex)
        {
            AppendLocalLog($"保存项目失败：{ex.Message}");
        }
    }

    private async void OnDeleteProjectClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            var index = ProjectsList.SelectedIndex;
            if (index < 0 || index >= _projects.Count)
            {
                AppendLog("请先选择一个项目。");
                return;
            }
            var project = _projects[index];

            // 单机模式或仅本地的项目：本地删除只需确认，无需服务器密码。
            if (_server == null || IsLocalRow(index))
            {
                var cachedOnly = _server == null && IsCachedRow(index);
                var confirm = new ConfirmWindow(
                    "删除项目",
                    cachedOnly
                        ? $"从本地缓存移除「{project.Name}」？服务器上的项目不受影响，重新连接后会再次拉取。"
                        : $"删除本地项目「{project.Name}」？此操作不可恢复。",
                    "删除");
                var ok = await confirm.ShowDialog<bool>(this);
                if (!ok)
                {
                    return;
                }
                if (cachedOnly)
                {
                    _serverCache.Remove(project.Id);
                    AppendLog($"已从本地缓存移除「{project.Name}」。");
                    await ReloadProjectsAsync();
                    return;
                }
                if (LocalProjectStore.Delete(project.Id))
                {
                    AppendLog($"已删除本地项目「{project.Name}」。");
                    await ReloadProjectsAsync();
                }
                else
                {
                    AppendLog("删除失败：文件不存在或无法删除。");
                }
                return;
            }

            var prompt = new PasswordPromptWindow(
                "删除项目",
                $"删除「{project.Name}」",
                "此操作不可恢复。请输入服务器登录密码以验证身份：",
                "确认删除");
            var password = await prompt.ShowDialog<string?>(this);
            if (password == null)
            {
                return;
            }
            if (string.IsNullOrEmpty(password))
            {
                AppendLog("未输入密码，已取消删除。");
                return;
            }
            try
            {
                await _server.DeleteProjectAsync(project.Id, password, CancellationToken.None);
                _serverCache.Remove(project.Id);
                AppendLog($"已删除项目「{project.Name}」。");
                await RefreshProjectsAsync();
            }
            catch (Exception ex)
            {
                var msg = ex.Message;
                if (msg.Contains("密码不正确"))
                {
                    msg = "服务器登录密码不正确";
                }
                AppendLog("删除失败：" + msg);
            }
        }
        catch (Exception ex)
        {
            AppendLocalLog($"删除项目失败：{ex.Message}");
        }
    }

    private void StartAssignmentPolling()
    {
        _assignmentTimer?.Dispose();
        _assignmentTimer = new System.Threading.Timer(async _ => await PollAssignmentsAsync(), null, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5));
    }

    private async Task PollAssignmentsAsync()
    {
        var server = _server;
        if (server == null || Volatile.Read(ref _promptOpen) != 0)
        {
            return;
        }
        // 轮询周期 5 秒短于请求超时：网络慢时上一轮还没回来，这里直接跳过，
        // 避免多轮轮询叠加、同一任务被重复弹出或重复 ack。
        if (Interlocked.CompareExchange(ref _pollBusy, 1, 0) != 0)
        {
            return;
        }
        try
        {
            var list = await server.GetAssignmentsAsync(CancellationToken.None);
            var item = list.FirstOrDefault();
            if (item == null || Interlocked.CompareExchange(ref _promptOpen, 1, 0) != 0)
            {
                return;
            }
            Dispatcher.UIThread.Post(() => ShowAssignmentPrompt(item));
        }
        catch
        {
            // 轮询失败不打断使用，下个周期继续。
        }
        finally
        {
            Interlocked.Exchange(ref _pollBusy, 0);
        }
    }

    private void ShowAssignmentPrompt(AssignmentDoc assignment)
    {
        if (_runCts != null)
        {
            Interlocked.Exchange(ref _promptOpen, 0);
            _ = DeclineAssignmentAsync(assignment, "已有任务在执行，已自动忽略远程任务。");
            return;
        }

        if (_settings.AutoAcceptTasks)
        {
            AppendLog($"收到远程任务「{assignment.ProjectName}」，循环 {assignment.Loops} 次，将在 10 秒后自动执行（可在弹窗点「忽略」或按 Esc 取消）。");
        }
        var prompt = new AssignmentPromptWindow(assignment.ProjectName, assignment.Loops, _settings.AutoAcceptTasks ? 10 : null);
        prompt.Accepted += automatic => _ = AcceptAssignmentAsync(assignment, automatic);
        prompt.Declined += () => _ = DeclineAssignmentAsync(assignment);
        prompt.Closed += (_, _) => Interlocked.Exchange(ref _promptOpen, 0);
        try
        {
            prompt.Show();
        }
        catch (Exception ex)
        {
            // 弹窗创建/显示失败必须清掉“是否有弹窗”的标志，
            // 否则后续轮询会被永久挡住，远程任务再也收不到。
            Interlocked.Exchange(ref _promptOpen, 0);
            AppendLocalLog("远程任务弹窗显示失败：" + ex.Message);
            _ = DeclineAssignmentAsync(assignment, "客户端弹窗显示失败，已自动忽略。");
        }
    }

    private async Task AcceptAssignmentAsync(AssignmentDoc assignment, bool automatic)
    {
        var server = _server;
        if (server == null)
        {
            return;
        }
        try
        {
            await server.AckAssignmentAsync(assignment.Id, "accepted", CancellationToken.None, automatic ? "auto" : "manual");
        }
        catch (Exception ex)
        {
            AppendLog("接受远程任务失败：" + ex.Message);
            return;
        }

        try
        {
            AppendLog($"已接受远程任务「{assignment.ProjectName}」，循环 {assignment.Loops} 次。");
            var project = await FetchOnlineProjectAsync(assignment.ProjectId);
            await RunProjectAsync(project, Math.Max(1, assignment.Loops), assignment.Id);
            await AckRemoteResultAsync(server, assignment.Id, "done");
            AppendLog("远程任务执行完成。");
        }
        catch (OperationCanceledException)
        {
            await AckRemoteResultAsync(server, assignment.Id, "canceled");
            AppendLog("远程任务已停止。");
        }
        catch (Exception ex)
        {
            await AckRemoteResultAsync(server, assignment.Id, "failed");
            AppendLog("远程任务执行失败：" + ex.Message);
        }
    }

    private async Task ReportManualReviewStateAsync(bool waiting, string? reason)
    {
        var server = _server;
        if (server == null)
        {
            return;
        }
        var updates = new List<Task>();
        if (_activeAssignmentId is { } assignmentId)
        {
            updates.Add(server.AckAssignmentAsync(assignmentId, waiting ? "waiting_review" : "running", CancellationToken.None));
        }
        if (_executionReporter?.ExecutionId is { } executionId)
        {
            updates.Add(server.UpdateExecutionStatusAsync(executionId, waiting ? "waiting_review" : "running", waiting ? reason : null, CancellationToken.None));
        }
        if (updates.Count == 0)
        {
            return;
        }
        try
        {
            await Task.WhenAll(updates);
        }
        catch (Exception ex)
        {
            AppendLog((waiting ? "等待人工复核" : "恢复执行") + "状态上报失败：" + ex.Message);
        }
    }

    private async Task AckRemoteResultAsync(ServerClient server, string assignmentId, string status)
    {
        try
        {
            await server.AckAssignmentAsync(assignmentId, status, CancellationToken.None);
        }
        catch (Exception ex)
        {
            AppendLog($"远程任务状态回传失败（{status}）：" + ex.Message);
        }
    }

    private async Task DeclineAssignmentAsync(AssignmentDoc assignment, string? reason = null)
    {
        try
        {
            if (_server != null)
            {
                await _server.AckAssignmentAsync(assignment.Id, "declined", CancellationToken.None);
            }
            AppendLog(reason ?? $"已忽略远程任务「{assignment.ProjectName}」。");
        }
        catch (Exception ex)
        {
            AppendLog("忽略远程任务失败：" + ex.Message);
        }
    }

    private async Task RunProjectAsync(ProjectDoc project, int loops, string? assignmentId = null, string? source = null)
    {
        if (_runCts != null)
        {
            throw new InvalidOperationException("已有任务在执行");
        }
        loops = Math.Max(1, loops);
        // 来源：显式传入优先（如积木流程页调试=debug）；否则远程任务=remote(自动执行)，其余=manual(手动执行)。
        var effectiveSource = source ?? (assignmentId == null ? "manual" : "remote");
        var reporter = _server == null
            ? null
            : new ExecutionReporter(_server, project.Id, assignmentId, effectiveSource, loops);
        _executionReporter = reporter;
        if (reporter != null)
        {
            reporter.Diagnostic += AppendLocalLog;
        }
        var executionStatus = "completed";
        string? executionError = null;
        _runTotalLoops = loops;
        _runCurrentLoop = 0;
        _currentStepName = "";
        _currentStepIndex = 0;
        _lastLogLine = "";
        _activeAssignmentId = assignmentId;
        // 交给服务端终端页展示：远程任务=自动化，其余（手动执行/调试）=人工任务。
        ClientActivity.Set(assignmentId == null ? ClientActivity.Manual : ClientActivity.Automation, project.Name);
        // 任务开始立即唤醒心跳：远程任务用于尽快领取停止指令，人工任务用于尽快刷新终端状态。
        Interlocked.Exchange(ref _heartbeatDueTicks, 0);
        _runCts = new CancellationTokenSource();
        _hooks.ExecutionActive = true;
        _miniByExecution = EnterMiniMode();
        MiniRing.Progress = 0;
        SetStatusText($"执行中 · {project.Name}");
        UpdateMiniTheme();
        UpdateExecutionMiniText();
        try
        {
            _hooks.SetMouseLock(true); // 锁定物理鼠标：仅程序注入的键鼠动作可通过，按 Esc 可停止并解锁
            var executor = new StepExecutor(
                _input,
                _windows,
                _overlay,
                _ => null,
                AppendLog,
                step =>
                {
                    var name = string.IsNullOrWhiteSpace(step.Name) ? step.Type : step.Name;
                    // 序号在 UI 线程上算，避免执行线程与界面同时访问卡片列表。
                    Dispatcher.UIThread.Post(() =>
                    {
                        _currentStepName = name;
                        _currentStepIndex = project.Steps.IndexOf(step) + 1;
                        UpdateExecutionMiniText();
                    });
                },
                matcher: _effectiveMatcher,
                findImagePositioning: _settings.FindImagePositioning,
                onException: _settings.HighPrecisionTask
                    ? (step, error, ct) => ConfirmHighPrecisionExceptionAsync(project, step, error, ct)
                    : null,
                onHuman: (step, index, total, ct) => PromptHumanStepAsync(project, step, index, total, ct),
                captureGray: PlatformFactory.CaptureRegionGray,
                server: _server,
                ocrEnabled: _ocrEnabled,
                probeScreen: CaptureCurrentScreenInfo);
            for (var i = 0; i < loops; i++)
            {
                _runCurrentLoop = i + 1;
                Dispatcher.UIThread.Post(UpdateExecutionMiniText);
                if (loops > 1)
                {
                    AppendLog($"[循环 {i + 1}/{loops}] {project.Name}");
                }
                await executor.RunAsync(project, _runCts.Token);
            }
            SetStatusText(_server == null ? "单机模式 · 空闲" : "已连接 · 空闲");
        }
        catch (OperationCanceledException)
        {
            executionStatus = "canceled";
            throw;
        }
        catch (Exception ex)
        {
            executionStatus = "failed";
            executionError = ex.Message;
            throw;
        }
        finally
        {
            _hooks.SetMouseLock(false); // 执行完成或 Esc 停止后恢复物理鼠标
            _hooks.SetKeyboardLock(false); // 人工节点锁定的物理键盘一并恢复
            _hooks.ExecutionActive = false;
            MiniRing.IsVisible = false;
            MiniRing.Progress = 0;
            MiniStepIndex.IsVisible = false;
            MiniStepIndex.Text = "";
            MiniRing.ShowCenterDot = true;
            _currentStepIndex = 0;
            MiniLoopText.IsVisible = false;
            _runCts?.Dispose();
            _runCts = null;
            UpdateMiniTheme();
            if (_miniByExecution)
            {
                _miniByExecution = false;
                ExitMiniMode();
                SetStatusText(StatusText.Text ?? (_server == null ? "单机模式 · 空闲" : "已连接 · 空闲"));
            }
            // 远程任务兜底：ESC 取消或异常退出时确保服务器端 Assignment 状态同步，
            // 避免任务永远卡在 accepted/running 导致管理端显示"进行中"。
            // 注意：Execution 用 "completed"，Assignment 用 "done"，需要映射。
            if (assignmentId != null && _server != null)
            {
                var assignmentStatus = executionStatus switch
                {
                    "completed" => "done",
                    _ => executionStatus
                };
                try
                {
                    await _server.AckAssignmentAsync(assignmentId, assignmentStatus, CancellationToken.None);
                }
                catch (Exception ex)
                {
                    AppendLocalLog($"Assignment 状态回传失败（{assignmentStatus}）：{ex.Message}");
                }
            }
            // 只有本次执行仍然「持有」全局状态时才清理，避免收尾期间的网络等待中
            // 用户又启动了新任务，旧任务的 finally 把新任务的状态清掉。
            if (ReferenceEquals(_executionReporter, reporter))
            {
                _executionReporter = null;
                _activeAssignmentId = null;
                ClientActivity.Reset();
                // 任务结束后立即上报一次闲置状态，不等下一个心跳周期。
                Interlocked.Exchange(ref _heartbeatDueTicks, 0);
            }
            if (reporter != null)
            {
                try
                {
                    await reporter.FinishAsync(executionStatus, executionError);
                }
                catch (Exception ex)
                {
                    AppendLocalLog("执行记录收尾失败：" + ex.Message);
                }
                reporter.Diagnostic -= AppendLocalLog;
                // 用异步释放：Dispose 会同步等待服务器确认（最长 30 秒），
                // 在 UI 线程上同步等待会导致整个界面卡死。
                await reporter.DisposeAsync();
            }
        }
    }

    /// <summary>
    /// 高精度任务的异常人工确认：执行线程在这里等待弹窗结果，任务因此停在失败卡片。
    /// 继续 = 重试当前卡片；退出 = 抛出原异常并结束本次执行。
    /// </summary>
    private Task<bool> ConfirmHighPrecisionExceptionAsync(ProjectDoc project, StepDoc step, Exception error, CancellationToken ct)
    {
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Dispatcher.UIThread.Post(async () =>
        {
            if (ct.IsCancellationRequested)
            {
                completion.TrySetResult(false);
                return;
            }
            var index = Math.Max(1, project.Steps.IndexOf(step) + 1);
            var name = string.IsNullOrWhiteSpace(step.Name) ? step.Type : step.Name;
            SetStatusText("已暂停 · 等待人工确认");
            // 执行期物理鼠标处于锁定状态；先解锁，否则用户点不到确认弹窗。
            // 人工节点可能已锁定物理键盘，这里临时放行，继续执行时恢复原状态。
            var keyboardWasLocked = _hooks.KeyboardLocked;
            _hooks.SetMouseLock(false);
            _hooks.SetKeyboardLock(false);
            var findImageIssue = error.Message.StartsWith("找图", StringComparison.Ordinal);
            // 只有带落点的卡片才提供「修正坐标」；快捷键、等待这类卡片没有坐标可改。
            var canCorrect = SupportsCoordinatePick(step);
            var (currentX, currentY) = CurrentPointOf(step);
            var correctLine = canCorrect
                ? "· 修正坐标：在屏幕上重新拾取这张卡的落点（自动关闭找图校正），然后继续执行。\n"
                : "";
            var options = (findImageIssue
                    ? "· 继续任务：本次运行该卡片不再找图，直接按录制坐标执行，循环时也不会再暂停。\n" +
                      "· 关闭找图并继续：把这张卡的「找图定位」关掉（保存后以后运行也不再找图），然后继续执行。\n"
                    : "· 继续任务：重试当前卡片；再次异常会再次暂停。\n")
                + correctLine
                + "· 退出任务：结束本次执行并上报失败。";

            // 复核弹窗固定居中（用主屏幕工作区计算，与主窗口位置、mini 状态都无关）；
            // 修正坐标被取消时会重建一个同样的弹窗继续等待选择。
            HighPrecisionReviewWindow BuildDialog(string note)
            {
                var body = $"卡片 {index}/{project.Steps.Count}「{name}」执行异常：\n{error.Message}\n\n"
                    + (canCorrect ? $"当前落点：({currentX}, {currentY})\n\n" : "")
                    + note;
                var window = new HighPrecisionReviewWindow(
                    "高精度任务 · 需要人工判断",
                    body,
                    canCorrect,
                    // 找图类故障才提供「关闭找图并继续」：直接关掉这张卡的找图定位。
                    allowDisableFindImage: findImageIssue,
                    confirmText: "继续任务",
                    correctText: "修正坐标",
                    cancelText: "退出任务")
                {
                    Width = 540,
                    Height = findImageIssue ? 460 : 380,
                    SizeToContent = SizeToContent.Manual,
                    Topmost = true,
                    WindowStartupLocation = WindowStartupLocation.Manual
                };
                // 直接用主屏幕工作区计算物理像素坐标：与主窗口位置、mini 状态都无关。
                void CenterOnScreen()
                {
                    if (Screens.Primary is not { } primary)
                    {
                        return;
                    }
                    var area = primary.WorkingArea;
                    var scale = primary.Scaling;
                    window.Position = new PixelPoint(
                        area.X + (int)Math.Round((area.Width - window.Width * scale) / 2),
                        area.Y + (int)Math.Round((area.Height - window.Height * scale) / 2));
                }
                CenterOnScreen();
                // 平台在首帧布局后可能重新摆放窗口，显示完成后再校正一次。
                window.Opened += (_, _) => CenterOnScreen();
                return window;
            }

            Window? open = null;
            // Esc / 管理端停止会取消执行，同时关掉确认弹窗，避免执行线程一直等待。
            using var registration = ct.Register(() => Dispatcher.UIThread.Post(() =>
            {
                if (open is { IsVisible: true } dialog)
                {
                    dialog.Close(HighPrecisionReviewChoice.Abort);
                }
            }));
            _ = ReportManualReviewStateAsync(true, error.Message);
            try
            {
                var resume = false;
                var note = "任务已暂停。请人工检查目标窗口和屏幕状态后选择：\n" + options;
                while (true)
                {
                    var dialog = BuildDialog(note);
                    open = dialog;
                    var choice = await dialog.ShowDialog<HighPrecisionReviewChoice>(this);
                    open = null;
                    if (choice == HighPrecisionReviewChoice.DisableFindImage)
                    {
                        // 找图故障时人工要求关掉这张卡的找图定位：之后严格按精确坐标执行。
                        DisableFindImage(step);
                        AppendLog($"已关闭卡片 {index}/{project.Steps.Count}「{name}」的找图定位，按精确坐标继续执行"
                            + "（在积木编辑页保存后长期生效）。");
                        resume = true;
                        break;
                    }
                    if (choice != HighPrecisionReviewChoice.Correct)
                    {
                        resume = choice == HighPrecisionReviewChoice.Continue;
                        break;
                    }
                    // 修正坐标：关掉复核弹窗，用全屏虚拟鼠标重新拾取这张卡的落点。
                    SetStatusText("已暂停 · 修正坐标中");
                    var picked = await PickPointForStepAsync(step, ct);
                    if (picked is { } point)
                    {
                        AppendLog($"已修正卡片 {index}/{project.Steps.Count}「{name}」落点：({point.X}, {point.Y})，"
                            + "该卡已关闭找图校正，按新坐标继续执行（长期生效请在积木编辑页重新拾取并保存）。");
                        resume = true;
                        break;
                    }
                    if (ct.IsCancellationRequested)
                    {
                        break;
                    }
                    note = "已取消修正坐标，任务仍处于暂停状态。请重新选择：\n" + options;
                    SetStatusText("已暂停 · 等待人工确认");
                }
                if (resume)
                {
                    _ = ReportManualReviewStateAsync(false, null);
                    _hooks.SetMouseLock(true);
                    if (keyboardWasLocked)
                    {
                        _hooks.SetKeyboardLock(true);
                    }
                    SetStatusText($"执行中 · {project.Name}");
                }
                completion.TrySetResult(resume);
            }
            catch (Exception ex)
            {
                AppendLocalLog("高精度任务确认弹窗失败：" + ex.Message);
                completion.TrySetResult(false);
            }
        });
        return completion.Task;
    }

    /// <summary>这张卡的落点能否在复核时重新拾取：快捷键、等待等没有坐标的卡片不需要。</summary>
    private static bool SupportsCoordinatePick(StepDoc step)
        => step.Type is "click" or "drag" or "text" or "mouse_home"
            or "human_assist" or "human_input" or "human_choice";

    /// <summary>卡片当前的实际落点：鼠标归零取参数里的 x / y，其余取绝对坐标。</summary>
    private static (int X, int Y) CurrentPointOf(StepDoc step)
    {
        if (step.Type == "mouse_home")
        {
            return (StepParamInt(step, "x"), StepParamInt(step, "y"));
        }
        var absolute = step.Locator?.Absolute;
        return absolute == null ? (0, 0) : (absolute.X, absolute.Y);
    }

    private static int StepParamInt(StepDoc step, string key)
        => step.Params != null && step.Params.TryGetValue(key, out var value)
            && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)
                ? number
                : 0;

    /// <summary>
    /// 人工复核时的坐标修正：弹出全屏虚拟鼠标重新拾取落点，确认后写回当前卡片并关闭找图校正
    /// （避免下一次又被模板匹配拉偏）。返回命中的绝对坐标；取消返回 null。
    /// </summary>
    private static async Task<(int X, int Y)?> PickPointForStepAsync(StepDoc step, CancellationToken ct)
    {
        var completion = new TaskCompletionSource<(int X, int Y)?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var (x, y) = CurrentPointOf(step);
        var picker = new VirtualCursorWindow(x, y);
        using var registration = ct.Register(() => Dispatcher.UIThread.Post(() =>
        {
            if (picker.IsVisible)
            {
                picker.Close();
            }
        }));
        picker.Confirmed += (px, py) =>
        {
            ApplyCorrectedPoint(step, px, py);
            completion.TrySetResult((px, py));
        };
        picker.Cancelled += () => completion.TrySetResult(null);
        picker.Show();
        return await completion.Task;
    }

    /// <summary>把重新拾取的落点写回卡片：改为绝对坐标并关闭找图校正，保证点击位置与拾取位置完全一致。</summary>
    private static void ApplyCorrectedPoint(StepDoc step, int x, int y)
    {
        if (step.Type == "mouse_home")
        {
            step.Params ??= new Dictionary<string, JsonElement>();
            step.Params["x"] = JsonSerializer.SerializeToElement(x);
            step.Params["y"] = JsonSerializer.SerializeToElement(y);
            return;
        }
        step.Locator ??= new LocatorDoc();
        step.Locator.Absolute = new AbsoluteDoc { X = x, Y = y };
        step.Locator.Mode = "absolute";
        step.Locator.Window = null;
        step.Locator.Offset = null;
        DisableFindImage(step);
    }

    /// <summary>关闭单张卡片的找图定位：执行时严格按录制/校准坐标落点。</summary>
    private static void DisableFindImage(StepDoc step)
    {
        step.Params ??= new Dictionary<string, JsonElement>();
        step.Params["findImage"] = JsonSerializer.SerializeToElement(false);
    }

    /// <summary>
    /// 回放人工节点：执行器已把光标激活到目标点并点过录入点，这里解锁物理键鼠弹出置顶窗口。
    /// 点「继续」后重新锁定键鼠；录入内容由执行器粘贴回录入点。返回 null（Esc 取消）表示停止本次执行。
    /// </summary>
    private Task<string?> PromptHumanStepAsync(ProjectDoc project, StepDoc step, int index, int total, CancellationToken ct)
    {
        var completion = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        Dispatcher.UIThread.Post(async () =>
        {
            if (ct.IsCancellationRequested)
            {
                completion.TrySetResult(null);
                return;
            }
            var isInput = step.Type == "human_input";
            var isChoice = step.Type == "human_choice";
            var label = isInput ? "人工输入" : isChoice ? "人工选择" : "人工辅助";
            var name = string.IsNullOrWhiteSpace(step.Name) ? label : step.Name;
            var prompt = GetStepParam(step, "prompt", "请完成人工操作后点击「继续」。");
            SetStatusText($"已暂停 · 等待{label}");
            // 人工阶段必须放开物理键鼠，否则用户无法操作弹窗与目标程序。
            _hooks.SetMouseLock(false);
            _hooks.SetKeyboardLock(false);
            var dialog = new HumanStepWindow(
                label + "中",
                $"卡片 {index}/{total}「{name}」\n{prompt}",
                initialText: isInput ? GetStepParam(step, "default", "") : null,
                options: isChoice ? SplitChoiceOptions(GetStepParam(step, "options", "")) : null,
                confirmText: isInput || isChoice ? "继续执行" : "人工辅助完成");
            // 服务端停止任务或按 Esc 取消时关掉弹窗，避免执行线程一直等待。
            using var registration = ct.Register(() => Dispatcher.UIThread.Post(() =>
            {
                if (dialog.IsVisible)
                {
                    dialog.Close(null);
                }
            }));
            _ = ReportManualReviewStateAsync(true, $"等待{label}：{name}");
            try
            {
                var value = await dialog.ShowDialog<string?>(this);
                if (value != null)
                {
                    // 人工完成后重新接管键鼠，继续执行后续卡片（录入内容由执行器粘贴）。
                    _hooks.SetMouseLock(true);
                    _hooks.SetKeyboardLock(true);
                    SetStatusText($"执行中 · {project.Name}");
                    _ = ReportManualReviewStateAsync(false, null);
                }
                completion.TrySetResult(value);
            }
            catch (Exception ex)
            {
                AppendLocalLog($"{label}弹窗失败：" + ex.Message);
                completion.TrySetResult(null);
            }
        });
        return completion.Task;
    }

    /// <summary>
    /// 录制中的人工节点：录制已暂停，弹窗等人工完成后，把录入内容粘贴回目标点，再恢复录制。
    /// </summary>
    private async Task HandleRecordedHumanStepAsync(HumanStepRequest request)
    {
        var label = request.Type == "human_input" ? "人工输入" : request.Type == "human_choice" ? "人工选择" : "人工辅助";
        if (_humanDialogOpen)
        {
            // 已有一个人工弹窗在等待：忽略重复触发，避免叠加出两个模态窗。
            _hooks.ResumeRecordingAfterHuman();
            return;
        }
        _humanDialogOpen = true;
        try
        {
            var dialog = new HumanStepWindow(
                label + "中",
                $"已插入「{label}」卡片（{request.X}, {request.Y}）\n{request.Prompt}",
                initialText: request.Type == "human_input" ? request.Prefill : null,
                options: request.Type == "human_choice" ? request.Options : null,
                confirmText: "录入完成");
            var value = await dialog.ShowDialog<string?>(this);
            if (value != null && value.Length > 0 && request.Type is "human_input" or "human_choice")
            {
                await PasteIntoPointAsync(request.X, request.Y, value);
            }
            AppendLog($"[{label}] 卡片已插入，继续录制");
        }
        catch (Exception ex)
        {
            AppendLocalLog($"{label}弹窗失败：" + ex.Message);
        }
        finally
        {
            _humanDialogOpen = false;
            _hooks.ResumeRecordingAfterHuman();
        }
    }

    /// <summary>
    /// 录制中按文本快捷键：弹出录入框（录制已暂停），提交后把内容写回文本卡片并粘贴到目标输入点，然后恢复录制。
    /// </summary>
    private async Task HandleRecordedTextStepAsync(TextStepRequest request)
    {
        if (_humanDialogOpen)
        {
            // 已有弹窗在等待：移除这次插入的空文本卡片，恢复录制。
            _hooks.RemoveRecordedStep(request.Step);
            _hooks.ResumeRecordingAfterHuman();
            return;
        }
        _humanDialogOpen = true;
        try
        {
            var dialog = new HumanStepWindow(
                "文本录入中",
                $"已插入文本卡片（{request.X}, {request.Y}）。\n请输入要输入到该位置的文本，提交后自动粘贴并写入卡片。",
                initialText: "",
                options: null,
                confirmText: "提交并粘贴");
            var value = await dialog.ShowDialog<string?>(this);
            if (!string.IsNullOrEmpty(value))
            {
                request.Step.Params["content"] = System.Text.Json.JsonSerializer.SerializeToElement(value);
                request.Step.Params["via"] = System.Text.Json.JsonSerializer.SerializeToElement("paste");
                await PasteIntoPointAsync(request.X, request.Y, value);
                AppendLog($"[文本] 已录入内容并粘贴到 ({request.X}, {request.Y})，继续录制");
            }
            else
            {
                // 取消录入：移除刚插入的空文本卡片，避免留下无效节点。
                _hooks.RemoveRecordedStep(request.Step);
                AppendLog("[文本] 已取消录入，空文本卡片已移除，继续录制");
            }
        }
        catch (Exception ex)
        {
            AppendLocalLog("文本录入弹窗失败：" + ex.Message);
        }
        finally
        {
            _humanDialogOpen = false;
            _hooks.ResumeRecordingAfterHuman();
        }
    }

    /// <summary>把内容粘贴到指定坐标：先把光标移到该点并点击激活录入点，再按 Ctrl+V。</summary>
    private async Task PasteIntoPointAsync(int x, int y, string text)
    {
        _input.MoveTo(x, y);
        await Task.Delay(120);
        _input.Click("left", 1);
        await Task.Delay(150);
        var old = _input.GetClipboardText();
        _input.SetClipboardText(text);
        await Task.Delay(120);
        _input.KeyCombo(new[] { "ctrl", "v" });
        await Task.Delay(200);
        if (old != null)
        {
            _input.SetClipboardText(old);
        }
        AppendLog($"[人工节点] 已粘贴录入内容到 ({x}, {y})");
    }

    /// <summary>读取人工节点参数（提示、预填内容、选项）。</summary>
    private static string GetStepParam(StepDoc step, string key, string fallback)
    {
        if (step.Params != null && step.Params.TryGetValue(key, out var value) && value.ValueKind == JsonValueKind.String)
        {
            return value.GetString() ?? fallback;
        }
        return fallback;
    }

    /// <summary>人工选择的选项：支持换行、竖线、分号分隔。</summary>
    private static IReadOnlyList<string> SplitChoiceOptions(string raw)
        => raw.Split(new[] { '\n', '\r', '|', ';', '；' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private async void OnRunProjectClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            await RunProjectByIndexAsync(ProjectsList.SelectedIndex);
        }
        catch (Exception ex)
        {
            AppendLocalLog($"执行项目失败：{ex.Message}");
        }
    }

    private async Task RunProjectByIndexAsync(int index)
    {
        if (index < 0 || index >= _projects.Count)
        {
            AppendLog("请先选择一个项目。");
            return;
        }
        if (_runCts != null)
        {
            AppendLog("已有任务在运行。");
            return;
        }

        try
        {
            // 单机模式或仅本地的项目：本地优先、其次本次会话缓存的服务器项目。
            ProjectDoc project;
            if (_server == null || IsLocalRow(index))
            {
                project = GetLocalOrCached(index);
            }
            else
            {
                // 在线读取并刷新缓存；网络抖动时回退到本次会话缓存。
                project = await FetchOnlineProjectAsync(_projects[index].Id);
            }
            await RunProjectAsync(project, 1);
        }
        catch (OperationCanceledException)
        {
            SetStatusText(_server == null ? "单机模式 · 已停止" : "已连接 · 已停止");
            AppendLog("执行已停止。");
        }
        catch (Exception ex)
        {
            SetStatusText(_server == null ? "单机模式 · 执行失败" : "已连接 · 执行失败");
            AppendLog("执行失败：" + ex.Message);
        }
    }

    /// <summary>项目列表右键菜单：重命名、保存到服务器、执行选中项目。</summary>
    private void OnProjectsPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(ProjectsList).Properties.IsRightButtonPressed)
        {
            return;
        }
        var item = (e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true);
        if (item == null)
        {
            return;
        }
        var index = ProjectsList.IndexFromContainer(item);
        if (index < 0 || index >= _projects.Count)
        {
            return;
        }
        ProjectsList.SelectedIndex = index;
        var project = _projects[index];

        var menu = new ContextMenu { Placement = PlacementMode.Pointer };
        var rename = new MenuItem { Header = "重命名" };
        rename.Click += (_, _) => RenameProject(project, index);
        var duplicate = new MenuItem { Header = "复制项目" };
        duplicate.Click += (_, _) => DuplicateProject(project, index);
        var run = new MenuItem { Header = "执行选中项目" };
        run.Click += async (_, _) => await RunProjectByIndexAsync(index);
        menu.Items.Add(rename);
        menu.Items.Add(duplicate);
        // 只有在线时才显示“保存到服务器”；单机模式项目本身就在本地。
        if (_server != null)
        {
            var save = new MenuItem { Header = "保存到服务器" };
            save.Click += async (_, _) => await SaveProjectToServerAsync(project);
            menu.Items.Add(save);
        }
        menu.Items.Add(run);
        menu.Open(ProjectsList);
        e.Handled = true;
    }

    /// <summary>复制项目：把当前项目的全部卡片复制成一个新项目，原项目保持不变。</summary>
    private async void DuplicateProject(ProjectDoc project, int index)
    {
        try
        {
            var dialog = new NamePromptWindow(
                project.Name + " 副本",
                "复制项目",
                "输入新项目名称",
                "将复制全部卡片到新项目，原项目不受影响。");
            var name = (await dialog.ShowDialog<string?>(this))?.Trim();
            if (string.IsNullOrWhiteSpace(name))
            {
                return;
            }
            try
            {
                if (_server == null || IsLocalRow(index))
                {
                    var source = LocalProjectStore.Get(project.Id) ?? project;
                    var copy = new ProjectDoc
                    {
                        Id = Guid.NewGuid().ToString("N"),
                        Name = name,
                        Steps = source.Steps.Select(FlowWindow.CloneStep).ToList(),
                        CreatedAt = DateTimeOffset.Now,
                        UpdatedAt = DateTimeOffset.Now
                    };
                    LocalProjectStore.Save(copy);
                    AppendLog($"本地项目「{project.Name}」已复制为「{name}」。");
                    await ReloadProjectsAsync();
                    return;
                }
                // 列表里的项目可能只有概要信息，先取完整卡片再复制。
                var full = await _server!.GetProjectAsync(project.Id, CancellationToken.None);
                var steps = full.Steps.Select(FlowWindow.CloneStep).ToList();
                var created = await _server.UploadProjectAsync(name, steps, CancellationToken.None);
                CacheProject(new ProjectDoc
                {
                    Id = created.Id,
                    Name = name,
                    Steps = steps,
                    CreatedAt = created.CreatedAt,
                    UpdatedAt = created.UpdatedAt,
                    Uploaded = true,
                    ServerId = created.Id
                });
                AppendLog($"项目「{project.Name}」已复制为「{name}」。");
                await RefreshProjectsAsync();
            }
            catch (Exception ex)
            {
                AppendLog("复制项目失败：" + ex.Message);
            }
        }
        catch (Exception ex)
        {
            AppendLocalLog($"复制项目失败：{ex.Message}");
        }
    }

    private async void RenameProject(ProjectDoc project, int index)
    {
        try
        {
            var dialog = new NamePromptWindow(
                project.Name,
                "重命名项目",
                "输入新的项目名称",
                "留空将保留当前名称。");
            var name = (await dialog.ShowDialog<string?>(this))?.Trim();
            if (string.IsNullOrWhiteSpace(name) || name == project.Name)
            {
                return;
            }
            // 单机模式或 LOCAL 项目：直接改本地文件的名称并保存。
            if (_server == null || IsLocalRow(index))
            {
                // 会话缓存里的服务器项目重命名不会同步到服务器，重新连接后会还原，直接提示。
                if (_server == null && IsCachedRow(index))
                {
                    AppendLog("该项目是本次会话缓存的服务器项目，重命名请先连接服务器。");
                    return;
                }
                try
                {
                    var full = LocalProjectStore.Get(project.Id) ?? project;
                    full.Name = name;
                    full.UpdatedAt = DateTimeOffset.Now;
                    LocalProjectStore.Save(full);
                    AppendLog($"本地项目已重命名为「{name}」。");
                    await ReloadProjectsAsync();
                }
                catch (Exception ex)
                {
                    AppendLog("重命名失败：" + ex.Message);
                }
                return;
            }
            try
            {
                var full = await _server.GetProjectAsync(project.Id, CancellationToken.None);
                await _server.UpdateProjectAsync(project.Id, name, full.Steps, CancellationToken.None);
                full.Name = name;
                CacheProject(full);
                AppendLog($"项目已重命名为「{name}」。");
                await RefreshProjectsAsync();
            }
            catch (Exception ex)
            {
                AppendLog("重命名失败：" + ex.Message);
            }
        }
        catch (Exception ex)
        {
            AppendLocalLog($"重命名项目失败：{ex.Message}");
        }
    }

    private async Task SaveProjectToServerAsync(ProjectDoc project)
    {
        if (_server == null)
        {
            AppendLog("请先连接服务器。");
            return;
        }
        try
        {
            // LOCAL 项目还没在服务器上：按当前内容上传，重名时询问用户处理方式。
            var local = LocalProjectStore.Get(project.Id);
            if (local != null && !local.Uploaded)
            {
                var serverProjects = (await _server.GetProjectsAsync(CancellationToken.None)).ToList();
                await PromptUploadLocalAsync(_server, local, serverProjects);
                await RefreshProjectsAsync();
                return;
            }
            var full = await _server.GetProjectAsync(project.Id, CancellationToken.None);
            await _server.UpdateProjectAsync(project.Id, project.Name, full.Steps, CancellationToken.None);
            // 同步刷新会话缓存，避免断网后执行到旧名称/旧卡片。
            full.Name = project.Name;
            CacheProject(full);
            AppendLog($"「{project.Name}」已保存到服务器。");
            await RefreshProjectsAsync();
        }
        catch (Exception ex)
        {
            AppendLog("保存到服务器失败：" + ex.Message);
        }
    }

    private async void OnFlowClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            var index = ProjectsList.SelectedIndex;
            if (index < 0 || index >= _projects.Count)
            {
                AppendLog("请先选择一个项目。");
                return;
            }
            try
            {
                // 单机模式或 LOCAL 项目：本地读取；缓存行改写内存缓存，本地项目写本地库。
                var localRow = _server == null || IsLocalRow(index);
                var cachedRow = _server == null && IsCachedRow(index);
                ProjectDoc project;
                Func<ProjectDoc, Task<ProjectDoc>>? saveLocal = null;
                Func<string, Task<ProjectDoc>>? reloadLocal = null;
                if (localRow)
                {
                    project = GetLocalOrCached(index);
                    if (cachedRow)
                    {
                        saveLocal = p =>
                        {
                            _serverCache[p.Id] = p;
                            return Task.FromResult(p);
                        };
                        reloadLocal = id => Task.FromResult(_serverCache.GetValueOrDefault(id) ?? project);
                    }
                    else
                    {
                        saveLocal = p =>
                        {
                            LocalProjectStore.Save(p);
                            return Task.FromResult(p);
                        };
                        reloadLocal = id => Task.FromResult(LocalProjectStore.Get(id) ?? project);
                    }
                }
                else
                {
                    // 在线读取并刷新缓存；网络抖动时回退到本次会话缓存。
                    project = await FetchOnlineProjectAsync(_projects[index].Id);
                }
                // 积木流程页的执行（执行当前卡片 / 步进）归为调试执行日志，便于与手动、自动执行区分排查。
                var window = new FlowWindow(project, localRow ? null : _server, p => RunProjectAsync(p, 1, source: "debug"), AppendLog, _hooks, saveLocal, reloadLocal, _settings.Shortcuts);
                // 打开积木流程时，主窗口收起为右下角 mini 胶囊；积木窗口关闭后自动恢复。
                _miniByFlow = EnterMiniMode();
                window.Closed += (_, _) =>
                {
                    if (_miniByFlow)
                    {
                        _miniByFlow = false;
                        ExitMiniMode();
                    }
                    // 在线编辑过：重新拉一次刷新会话缓存，断网后执行的是最新内容。
                    if (!localRow)
                    {
                        _ = RefreshCacheEntryAsync(project.Id);
                    }
                };
                try
                {
                    window.Show(this);
                }
                catch
                {
                    // 显示失败时立即恢复主窗口，避免卡在 mini 模式。
                    if (_miniByFlow)
                    {
                        _miniByFlow = false;
                        ExitMiniMode();
                    }
                    throw;
                }
            }
            catch (Exception ex)
            {
                AppendLog("打开积木流程失败：" + ex.Message);
            }
        }
        catch (Exception ex)
        {
            AppendLocalLog($"打开积木流程失败：{ex.Message}");
        }
    }

    private async void OnSponsorClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            await new SponsorWindow().ShowDialog(this);
        }
        catch (Exception ex)
        {
            AppendLocalLog($"打开赞助窗口失败：{ex.Message}");
        }
    }

    private void AppendLog(string message)
    {
        // 心跳只带最近一行日志，过长的参数串截断，避免反复上报撑大内存与请求体。
        _lastLogLine = message.Length > 500 ? message[..500] : message;
        _executionReporter?.Log(message);
        AppendLocalLog(message);
    }

    private void AppendLocalLog(string message)
    {
        if (message.Length > 800)
        {
            message = message[..800] + "…";
        }
        _logBuffer.Add($"[{DateTime.Now:HH:mm:ss}] {message}");

        // 后台线程不再逐行 Post 委托；整个 200ms 批次最多只调度一次 UI 刷新。
        if (Dispatcher.UIThread.CheckAccess())
        {
            StartLogFlushTimer();
        }
        else if (Interlocked.CompareExchange(ref _logFlushScheduled, 1, 0) == 0)
        {
            Dispatcher.UIThread.Post(() =>
            {
                _logFlushScheduled = 0;
                StartLogFlushTimer();
            });
        }
    }

    private void StartLogFlushTimer()
    {
        if (_logFlushTimer == null)
        {
            _logFlushTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
            _logFlushTimer.Tick += (_, _) => FlushLog();
        }
        if (!_logFlushTimer.IsEnabled)
        {
            _logFlushTimer.Start();
        }
    }

    /// <summary>把待显示日志并入滚动窗口（只保留最近 300 行），一次性写入日志框。</summary>
    private void FlushLog()
    {
        var dropped = _logBuffer.DrainTo(_logLines, out var drained);
        if (drained == 0)
        {
            _logFlushTimer?.Stop();
            return;
        }
        if (dropped > 0)
        {
            _logLines.Enqueue($"[{DateTime.Now:HH:mm:ss}] [日志节流] 界面刷新较慢，已省略 {dropped} 条中间日志");
        }
        while (_logLines.Count > MaxLogLines)
        {
            _logLines.Dequeue();
        }
        var text = string.Join(Environment.NewLine, _logLines);
        LogBox.Text = text;
        LogBox.CaretIndex = text.Length;
    }

    private void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (!_exiting)
        {
            e.Cancel = true;
            Hide();
            return;
        }

        _runCts?.Cancel();
        _logFlushTimer?.Stop();
        _positionSaveTimer?.Stop();
        SaveWindowPosition();
        var reporter = _executionReporter;
        if (reporter != null)
        {
            // 退出不做网络等待：尽力提交取消状态，随后立即释放本地资源并结束进程。
            _ = reporter.FinishAsync("canceled", "客户端退出");
        }
        _heartbeatTimer?.Dispose();
        _assignmentTimer?.Dispose();
        _hooks.Dispose();
        _tray?.Dispose();
        _tray = null;
        _server?.Dispose();
    }
}
