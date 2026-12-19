using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;
using MuSync.Models;
using MuSync.Players;
using MuSync.Utils;
namespace MuSync;
/// <summary>主窗口：音乐与程序面板的实时状态展示，含「设置」按钮 / 连接状态 / 更新提示。</summary>
internal partial class MainForm : Form
{
    /// <summary>
    /// WS_EX_COMPOSITED：Windows 先把整个窗口（含所有子控件）画进离屏缓冲，再一次性呈现。
    /// 切到设置页 / 返回主页 / 在设置里换页时，控件是分批 Show/Hide、批量改位置和文字的；
    /// 不加这个样式时，能看到窗口一小块一小块地刷新（高 DPI、窗口大时更明显）。
    /// </summary>
    private const int WS_EX_COMPOSITED = 0x02000000;
    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= WS_EX_COMPOSITED;
            return cp;
        }
    }
    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Theme.ApplyWindowFrame(this);
    }
    protected override void OnHandleDestroyed(EventArgs e)
    {
        _relayoutScheduled = false;
        base.OnHandleDestroyed(e);
    }
    private readonly Timer _updateTimer;
    // 下面这七个数组按「最多 3 块播放器面板」的容量声明，但主界面实际只创建第 0 块
    // （见 InitializeComponent 的 CreatePlayerPanel(0)）：当前设计是"只展示当前活跃源"，
    // 新增播放器（如千千静听）不需要新面板，只需要在 _playerKeys / _playerColors / Loc.PlayerName 里有角色。
    // 保留数组形态不动 —— 收缩容量属于 UI 结构调整，本项目已明确不做界面重构。
    private readonly Panel[] _playerPanels = new Panel[3];
    private readonly PictureBox[] _coverPictureBoxes = new PictureBox[3];
    private readonly Label[] _songTitleLabels = new Label[3];
    private readonly Label[] _artistLabels = new Label[3];
    private readonly Label[] _albumLabels = new Label[3];
    private readonly PlaybackStatusLabel[] _statusLabels = new PlaybackStatusLabel[3];
    private readonly ProgressBar[] _progressBars = new ProgressBar[3];
    private readonly Label[] _progressLabels = new Label[3];
    private readonly Label[] _playerNameLabels = new Label[3];
    private Label _lastUpdateLabel = null!;
    private Label _steamStateLabel = null!;
    private Panel _appSyncPanel = null!;
    private Label _appHeadingLabel = null!;
    private Label _appNameLabel = null!;
    private Label _appCategoryLabel = null!;
    private Label _appStatusLabel = null!;
    private Label _appStatusDot = null!;
    private PictureBox _appIconBox = null!;
    private string _appIconPath = "";
    private FadingButton _settingsButton = null!;
    private bool _updateBadgeVisible;
    private Label _outputPreview = null!;
    private Label _outputHeading = null!;
    private BudgetMeasure _outputBudget = null!;
    private string _displayedOutput = "";
    private DateTime _copyFeedbackExpiresUtc;
    private SettingsView? _embeddedSettings;
    private SettingsView? _settingsViewCache;
    private bool _settingsSaved;
    private bool _resumeSettingsDraft;
    private (Control Control, bool Visible)[]? _overviewControls;
    private string _overviewTitle = "";
    private GradientDivider? _appSyncDivider;
    /// <summary>
    /// 数据层播放器键（与 <c>RpcManager.DefaultPlayerOrder</c> 同口径），顺序即面板编号。
    /// internal 供测试核对「每个键都有品牌色、都能被 Loc.PlayerName 翻译」——
    /// 千千静听接入时就漏了这两处（名字有、颜色与面板文案没有）。
    /// </summary>
    internal static readonly string[] _playerKeys = ["NetEase", "Tencent", "LxMusic", "KuGou", "TTPlayer", "Spotify", "Browser"];
    /// <summary>
    /// 播放器品牌色（标题、歌名与面板图标共用）：网易云红 / QQ音乐绿 / 洛雪青绿 / 酷狗蓝 / 千千静听品牌蓝 / 浏览器媒体蓝。
    /// 与 <see cref="_playerKeys"/> **一一对应**；千千静听原先只在 GetPlayerAccentColor 里硬编码，
    /// 现收进这张表，并由测试保证两者不脱节（曾出现"改了名字忘了颜色"）。
    /// </summary>
    internal static readonly Color[] _playerColors =
    [
        Color.FromArgb(211, 58, 49),
        Color.FromArgb(49, 194, 124),
        Color.FromArgb(0, 179, 134),
        Color.FromArgb(47, 110, 224),
        Color.FromArgb(38, 132, 214),
        // Spotify 品牌绿（与 QQ 音乐的绿、洛雪的青绿拉开）
        Color.FromArgb(30, 215, 96),
        // 浏览器媒体：Edge 品牌蓝偏青，与酷狗蓝区分得开
        Color.FromArgb(0, 120, 212)
    ];
    /// <summary>
    /// 主界面标题用的播放器显示名（按 <see cref="_playerKeys"/> 顺序）。
    /// ⚠️ 在构造函数里赋值（而非字段初始化器）：字段初始化器在窗体构造之前就把语言固化下来，
    /// 而语言敏感测试会先按中文建一次窗体、再切英文建一次 —— 那会拿到上一轮的语言。
    /// </summary>
    private readonly string[] _playerNames;
    private readonly string[] _currentSongIds = new string[3];
    private readonly string[] _currentCoverUrls = ["", "", ""];

    /// <summary>
    /// 封面下载失败后的重试时刻（按播放器槽位）。
    /// <para>
    /// 以前失败时既不重置"已请求过的 URL"，也不安排重试：同一首歌一旦碰上网络抖动，
    /// 封面就会整首空白（或残留上一首的图），只能等换歌才可能恢复。
    /// </para>
    /// </summary>
    private readonly DateTime[] _coverRetryAt = new DateTime[3];

    /// <summary>封面失败后的重试间隔（避免对端一直挂掉时反复打请求）。</summary>
    private static readonly TimeSpan CoverRetryDelay = TimeSpan.FromSeconds(10);
    private readonly string[] _currentCacheKeys = ["", "", ""];
    private readonly PlayerInfo?[] _lastPlayerInfos = new PlayerInfo?[3];
    private readonly bool[] _lastActiveStates = new bool[3];
    /// <summary>
    /// 当前正在显示的"占位封面"（播放器不提供封面时用它自己的图标）及其来源路径。
    /// 单独持有引用是为了在两首歌 / 两个播放器之间切换时把上一张图 Dispose 掉，避免 GDI 句柄泄漏。
    /// </summary>
    private readonly Image?[] _placeholderImages = new Image?[3];
    private readonly string[] _placeholderIconPaths = ["", "", ""];
    /// <summary>歌曲标题的"双击可打开歌曲页"提示（ToolTip 组件需长期持有，否则会被回收）。</summary>
    private readonly ToolTip _songUrlHint = new();
    private string _lastMusicSourceName = "";
    public MainForm()
    {
        SuspendLayout();
        DoubleBuffered = true;
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        _playerNames = _playerKeys.Select(Loc.PlayerName).ToArray();
        InitializeComponent();
        SetupForm();
        _updateTimer = new Timer { Interval = 1000 }; 
        _updateTimer.Tick += UpdateTimer_Tick;
        // 最小化时也停表（恢复时自动补刷一次）；尺寸变化时重排控件（延后一拍，见 ScheduleRelayout）
        Resize += (_, _) => { SyncUpdateTimerState(); ScheduleRelayout(); };
        KeyPreview = true;
        KeyDown += MainForm_KeyDown;
        ResumeLayout(true);
        PerformAutoScale();
        // 启动时应用外观设置
        ApplyAppearance();
        Shown += (_, _) => Application.Idle += PrepareSettingsWhenIdle;
    }
    private void InitializeComponent()
    {
        CreatePlayerPanel(0);
        // 内容区分隔线。
        _appSyncDivider = new GradientDivider
        {
            Location = new Point(10, 155),
            Size = new Size(580, 5)
        };
        Controls.Add(_appSyncDivider);
        _appSyncDivider.BringToFront();
        CreateAppSyncPanel();
        _lastUpdateLabel = new Label
        {
            AutoSize = true,
            Font = Theme.Caption,
            ForeColor = Theme.Muted,
            Location = new Point(10, 345),
            Size = new Size(150, 13),
            Text = Loc.L("最后更新: --:--:--", "Last update: --:--:--")
        };
        _settingsButton = new FadingButton
        {
            Text = Loc.L("设置", "Settings"),
            Size = new Size(75, 30),
            Location = new Point(516, 340),
            ForeColor = Theme.Ink,
            Font = Theme.Body
        };
        _settingsButton.Click += SettingsButton_Click;
        _steamStateLabel = new Label
        {
            AutoSize = false, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleRight,
            Font = Theme.Caption,
            ForeColor = Theme.Muted,
            Location = new Point(170, 346)
        };
        Controls.AddRange([_lastUpdateLabel, _settingsButton, _steamStateLabel]);
        _outputPreview = new Label
        {
            Text = Loc.L("尚无已推送状态", "No status has been pushed yet"),
            Font = Theme.Output, ForeColor = Theme.Muted, AutoEllipsis = true,
            Location = new Point(16, 326), Size = new Size(588, 32),
            AccessibleName = Loc.L("已推送的 Steam 状态，点击复制", "Pushed Steam status, click to copy")
        };
        _outputPreview.Click += (_, _) => CopyOutput(Clipboard.SetText, DateTime.UtcNow);
        _outputBudget = new BudgetMeasure { Location = new Point(16, 358), Width = 588 };
        _outputHeading = new Label
        {
            Text = Loc.L("Steam 状态", "Steam status"),
            Font = Theme.Section, ForeColor = Theme.Ink, AutoSize = true
        };
        Controls.AddRange([_outputHeading, _outputPreview, _outputBudget]);
    }
    /// <summary>第 4 面板：程序同步状态。</summary>
    private void CreateAppSyncPanel()
    {
        var panel = new FadingBottomPanel
        {
            Size = new Size(620, 155),
            Location = new Point(0, 160),
            BorderStyle = BorderStyle.None
        };
        var titleLabel = new Label
        {
            AutoSize = true,
            Font = Theme.Caption,
            ForeColor = Theme.Muted,
            Location = new Point(16, 8),
            Text = Loc.L("程序同步", "App sync")
        };
        _appHeadingLabel = titleLabel;
        _appNameLabel = new Label
        {
            AutoSize = false,
            AutoEllipsis = true,
            Size = new Size(460, 28),
            MaximumSize = new Size(460, 0),
            Font = Theme.Section,
            ForeColor = Theme.Ink,
            Location = new Point(88, 32),
            Text = Loc.L("未检测到程序", "No app detected")
        };
        _appCategoryLabel = new Label
        {
            AutoSize = true,
            Font = new Font("Microsoft YaHei", 9),
            ForeColor = Theme.Muted,
            Location = new Point(88, 64),
            Text = ""
        };
        _appStatusLabel = new Label
        {
            AutoSize = true,
            MaximumSize = new Size(460, 0),
            Font = new Font("Microsoft YaHei", 9),
            ForeColor = Theme.Muted,
            Location = new Point(88, 88),
            Text = Loc.L("前台出现新程序会自动加入设置列表", "New foreground apps are added to the list automatically")
        };
        // 状态点：6px 自绘圆点，颜色 = 状态语义色（黄＝暂停 / 蓝＝待确认 / 绿＝已显示 / 灰＝待机）
        // 位置贴着状态文字的左边；文字不随状态换行，所以固定坐标即可
        _appStatusDot = new Label
        {
            AutoSize = false,
            Size = new Size(7, 7),
            Location = new Point(74, 93),
            BackColor = Color.Transparent
        };
        _appStatusDot.Paint += (_, e) =>
        {
            e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            using var brush = new SolidBrush(_appStatusDot.ForeColor);
            e.Graphics.FillEllipse(brush, 0, 0, 6, 6);
        };
        _appIconBox = new PictureBox
        {
            Location = new Point(16, 40),
            Size = new Size(56, 56),
            SizeMode = PictureBoxSizeMode.Zoom,
            BackColor = Color.Transparent
        };
        _songUrlHint.SetToolTip(_appNameLabel, Loc.L("在 设置 → 程序 中管理分类与显示名", "Manage categories and display names in Settings → Apps"));
        panel.Controls.AddRange([titleLabel, _appNameLabel, _appCategoryLabel, _appStatusDot, _appStatusLabel, _appIconBox]);
        _appSyncPanel = panel;
        Controls.Add(panel);
    }

    /// <summary>程序图标按需更新（仅在路径变化时提取）。</summary>
    private void UpdateAppIcon()
    {
        if (_appIconBox == null) return;
        var path = Program.GetRpcManager()?.GetActiveAppIconPath() ?? "";
        if (path == _appIconPath) return;
        _appIconPath = path;
        _appIconBox.Image?.Dispose();
        _appIconBox.Image = LoadAppIcon(path);
    }

    private static Image? LoadAppIcon(string? path)
    {
        if (string.IsNullOrEmpty(path) || !System.IO.File.Exists(path)) return null;
        try
        {
            using var icon = Icon.ExtractAssociatedIcon(path);
            return icon?.ToBitmap();
        }
        catch (Exception ex)
        {
            Logger.Diagnose($"提取程序图标失败: {ex.Message}");
            return null;
        }
    }

    private void UpdateAppSyncDisplay()
    {
        if (_appSyncPanel == null) return;
        var rpc = Program.GetRpcManager();
        var config = Configurations.Instance.Settings;
        if (rpc == null || !config.AppSyncEnabled)
        {
            // 未启用程序同步时隐藏整个面板（及分隔线），把主界面让给音乐面板
            _appSyncPanel.Visible = false;
            if (_appSyncDivider != null) _appSyncDivider.Visible = false;
            _appNameLabel.Text = Loc.L("程序同步未启用", "App sync is disabled");
            _appCategoryLabel.Text = "";
            _appStatusLabel.Text = "";
            _appStatusDot.Visible = false;
            return;
        }
        // 启用后恢复显示
        _appSyncPanel.Visible = true;
        if (_appSyncDivider != null) _appSyncDivider.Visible = true;
        _appStatusDot.Visible = true;

        var display = rpc.GetActiveAppDisplay();
        var activeRule = rpc.GetActiveAppRule();
        var pendingRule = rpc.GetPendingAppRule();
        var status = AppSyncStatus.Evaluate(
            syncEnabled: true,
            gameRunning: Program.GetSteamManager()?.IsRealGameActive == true,
            pauseWhenPlayingGame: config.PauseWhenPlayingGame,
            manualPause: Program.GetSteamManager()?.ManualPause == true,
            activeAppDisplay: display,
            hasActiveAppRule: (activeRule ?? pendingRule) != null,
            activeAppRuleConfirmed: (activeRule ?? pendingRule)?.IsUserConfirmed == true,
            // 自动识别会创建"已启用但未手动确认"的规则，那种情况是在正常推送，不能算待确认
            activeAppRuleEnabled: (activeRule ?? pendingRule)?.Enabled == true);

        var state = status.State;
        if (state == AppSyncPanelState.NotDetected)
        {
            _appNameLabel.Text = Loc.L("未检测到程序", "No app detected");
            _appCategoryLabel.Text = "";
        }
        else if (state == AppSyncPanelState.PendingConfirmation)
        {
            // 命中规则但还没确认分类：显示程序名，并明确告知「不会推送到 Steam」
            var ruleForName = pendingRule ?? activeRule;
            if (ruleForName == null)
            {
                _appNameLabel.Text = Loc.L("未检测到程序", "No app detected");
                _appCategoryLabel.Text = "";
            }
            else
            {
                var categoryText = AppSyncStatus.CategoryTextOf(ruleForName.Category);
                _appNameLabel.Text = AppRuleManager.DisplayNameOf(ruleForName);
                _appCategoryLabel.Text = Loc.L($"分类：{categoryText}（未确认）", $"Category: {categoryText} (unconfirmed)");
            }
        }
        else
        {
            // 已显示 / 两类暂停：暂停时生效程序本来就可能为空，此时程序名留空——
            // 状态行已经说明「为什么没显示」，再写一句「未检测到程序」只是噪音
            _appNameLabel.Text = display ?? "";
            _appCategoryLabel.Text = display == null
                ? ""
                : Loc.L($"分类：{rpc.GetActiveAppCategoryText()}", $"Category: {rpc.GetActiveAppCategoryText()}");
        }
        _appStatusLabel.Text = status.Text;
        _appStatusLabel.ForeColor = status.Color;
        _appStatusDot.ForeColor = status.Color;
        _appStatusDot.Invalidate();   // 圆点用 ForeColor 自绘，颜色变了要重画
    }
    private void CreatePlayerPanel(int index)
    {
        var yOffset = index * 160;
        var playerColor = _playerColors[index];
        var panel = new FadingBottomPanel
        {
            Size = new Size(620, 155),
            Location = new Point(0, yOffset),
            BorderStyle = BorderStyle.None
        };
        var coverPictureBox = new PictureBox
        {
            Size = new Size(56, 56),
            Location = new Point(16, 40),
            SizeMode = PictureBoxSizeMode.StretchImage,
            BorderStyle = BorderStyle.None,
            BackColor = Theme.Inset
        };
        var playerNameLabel = new Label
        {
            AutoSize = true,
            Font = Theme.Caption,
            ForeColor = Theme.Muted,
            Location = new Point(88, 16),
            Size = new Size(100, 15),
            Text = Loc.L("音乐", "Music")
        };
        var textFlowPanel = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            AutoSize = true,
            Location = new Point(88, 48),
            Margin = new Padding(0),
            Padding = new Padding(0)
        };
        var songTitleLabel = new Label
        {
            AutoSize = true,
            MaximumSize = new Size(240, 0),
            Font = Theme.Heading,
            ForeColor = Theme.Ink,
            Text = Loc.L("暂无播放", "Nothing playing"),
            Padding = new Padding(0, 0, 0, 5),
            Margin = new Padding(0)
        };
        var artistLabel = new Label
        {
            AutoSize = true,
            MaximumSize = new Size(240, 0),
            Font = new Font("Microsoft YaHei", 9),
            ForeColor = Theme.Muted,
            Text = "",
            Padding = new Padding(0, 0, 0, 5),
            Margin = new Padding(0)
        };
        var albumLabel = new Label
        {
            AutoSize = true,
            MaximumSize = new Size(240, 0),
            Font = new Font("Microsoft YaHei", 9),
            ForeColor = Theme.Muted,
            Text = "",
            Margin = new Padding(0)
        };
        songTitleLabel.DoubleClick += (_, _) => OpenSongUrl(index);
        // 双击打开歌曲页：只有网易云 / QQ 音乐提供链接（酷狗、千千静听没有），
        // 用工具提示把这件事说在前面 —— 否则用户双击没反应，会以为程序坏了
        _songUrlHint.SetToolTip(songTitleLabel, Loc.L(
            "双击打开歌曲页面（网易云 / QQ 音乐提供该链接）",
            "Double-click to open the song page (NetEase / QQ Music provide such a link)"));
        textFlowPanel.Controls.AddRange(songTitleLabel, artistLabel, albumLabel);
        var statusLabel = new PlaybackStatusLabel
        {
            AutoSize = true,
            Font = new Font("Microsoft YaHei", 9, FontStyle.Bold),
            ForeColor = Theme.Muted,
            Location = new Point(350, 15),
            Size = new Size(80, 14),
            Text = Loc.L("未在播放", "Not playing")
        };
        var progressBar = new CueProgressBar
        {
            Location = new Point(350, 40),
            Size = new Size(200, 18),
            Style = ProgressBarStyle.Continuous,
            Value = 0
        };
        var progressLabel = new Label
        {
            AutoSize = true,
            Font = Theme.Data,
            ForeColor = Theme.Muted,
            Location = new Point(350, 65),
            Size = new Size(100, 12),
            Text = "0:00 / 0:00"
        };
        panel.Controls.AddRange(coverPictureBox, playerNameLabel, textFlowPanel, statusLabel, progressBar,
            progressLabel);
        _playerPanels[index] = panel;
        _coverPictureBoxes[index] = coverPictureBox;
        _playerNameLabels[index] = playerNameLabel;
        _songTitleLabels[index] = songTitleLabel;
        _artistLabels[index] = artistLabel;
        _albumLabels[index] = albumLabel;
        _statusLabels[index] = statusLabel;
        _progressBars[index] = progressBar;
        _progressLabels[index] = progressLabel;
        Controls.Add(panel);
    }
    private void SetupForm()
    {
        Text = Loc.L("MuSync - 状态同步", "MuSync - Status Sync");
        Size = new Size(620, 430);
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        MinimizeBox = true;
        ShowInTaskbar = true;
        BackColor = Theme.Paper;
        Icon = AppResource.Icon;
        FormClosing += MainForm_FormClosing;
        VisibleChanged += (_, _) =>
        {
            // 窗口隐藏（托盘驻留）时暂停 UI 刷新，节省无谓开销
            SyncUpdateTimerState();
        };
    }
    private void MainForm_FormClosing(object? sender, FormClosingEventArgs e)
    {
        if (e.CloseReason != CloseReason.UserClosing) return;
        var config = Configurations.Instance;
        if (config.Settings.CloseToTray)
        {
            e.Cancel = true;
            Hide();
            Program.ShowMinimizeToTrayNotification();
        }
        else
        {
            Application.Exit();
        }
    }
    private void SettingsButton_Click(object? sender, EventArgs e)
    {
        ShowSettings();
    }

    internal void ShowSettings()
    {
        var watch = Stopwatch.StartNew();
        if (!UiHealth.TryRun("show-settings", ShowSettingsCore))
        {
            UiHealth.TryRun("restore-overview", ReturnToOverviewCore);
            return;
        }
        UiHealth.Transition("settings", watch, DeviceDpi, ClientSize.Width, ClientSize.Height);
    }

    private void ShowSettingsCore()
    {
        if (_embeddedSettings != null) { _embeddedSettings.BringToFront(); return; }
        var reused = _settingsViewCache != null;
        var settings = PrepareSettingsView();
        if (reused && !_resumeSettingsDraft) settings.ReloadSettings();
        _resumeSettingsDraft = false;
        _overviewTitle = Text;
        // 隐藏父窗口时 Visible 会连带返回 false；恢复后由 UpdateDisplay 重算条件面板。
        _overviewControls = Controls.Cast<Control>().Where(c => c != settings).Select(c => (c, c.Visible || !Visible)).ToArray();
        using var viewUpdate = new WindowUpdateScope(this, repaintChildren: false);
        _embeddedSettings = settings;
        _updateTimer.Stop();
        Text = Loc.L("MuSync - 设置", "MuSync - Settings");
        AcceptButton = settings.AcceptButton;
        CancelButton = settings.CancelButton;
        settings.BringToFront();
        settings.Show();
        foreach (var entry in _overviewControls) entry.Control.Hide();
    }

    private SettingsView PrepareSettingsView()
    {
        if (_settingsViewCache != null) return _settingsViewCache;
        var settings = new SettingsView { Dock = DockStyle.Fill, Visible = false };
        settings.ReturnRequested += ReturnToOverview;
        settings.SettingsSaved += () =>
        {
            _settingsSaved = true;
            UiHealth.TryRun("apply-theme", () => Theme.SwitchPalette(Configurations.Instance.Settings.UiTheme, this));
            UiHealth.TryRun("apply-font", ApplyAppearanceFont);
        };
        Controls.Add(settings);
        _settingsViewCache = settings;
        return settings;
    }

    private void PrepareSettingsWhenIdle(object? sender, EventArgs e)
    {
        Application.Idle -= PrepareSettingsWhenIdle;
        if (IsDisposed || !Visible) return;
        UiHealth.TryRun("prepare-settings", () =>
        {
        var view = PrepareSettingsView();
        // 在空闲时准备原生子控件，点击设置时不再付出首次建句柄的成本。
        void Prepare(Control control)
        {
            _ = control.Handle;
            foreach (Control child in control.Controls) Prepare(child);
        }
        Prepare(view);
        });
    }

    private void ReturnToOverview()
    {
        var watch = Stopwatch.StartNew();
        if (UiHealth.TryRun("return-overview", ReturnToOverviewCore))
            UiHealth.Transition("overview", watch, DeviceDpi, ClientSize.Width, ClientSize.Height);
    }

    /// <summary>托盘导航到首页；暂存当前设置草稿，不等同于取消或保存。</summary>
    internal void ShowOverview()
    {
        var hadSettings = _embeddedSettings != null;
        ReturnToOverview();
        if (hadSettings && _embeddedSettings == null) _resumeSettingsDraft = true;
    }

    private void ReturnToOverviewCore()
    {
        var settings = _embeddedSettings;
        if (settings == null) return;
        using var viewUpdate = new WindowUpdateScope(this, repaintChildren: false);
        _embeddedSettings = null;
        AcceptButton = null;
        CancelButton = null;
        // 保留不透明设置页作遮盖，先准备完整主页，再一次性露出。
        settings.BringToFront();
        if (_overviewControls != null)
            foreach (var entry in _overviewControls) entry.Control.Visible = entry.Visible;
        _overviewControls = null;
        Text = _overviewTitle;
        if (_settingsSaved)
        {
            ApplyAppearance();
            _settingsSaved = false;
        }
        SyncUpdateTimerState();
        settings.Hide();
    }
    private void UpdateUpdateBadge()
    {
        var shouldShow = Program.PendingUpdate != null;
        if (shouldShow == _updateBadgeVisible) return;
        _updateBadgeVisible = shouldShow;
        // 红点由 FadingButton 自绘（原挂 Paint 事件的方式在自绘按钮上不会触发）
        _settingsButton.ShowUpdateBadge = shouldShow;
        _settingsButton.Invalidate();
    }

    private void UpdateTimer_Tick(object? sender, EventArgs e)
    {
        UpdateDisplay();
    }
    private void UpdateDisplay(bool forceRefresh = false)
    {
        if (IsDisposed || Disposing) return;
        try
        {
            UpdateOutputPreview(Program.GetSteamManager()?.LastPushedStatus ?? "", DateTime.UtcNow);
            UpdateSteamStateLabel();
            var rpcManager = Program.GetRpcManager();
            if (rpcManager == null) return;
            var (currentInfo, currentName) = rpcManager.GetCurrentPlayerInfo();
            UpdateMusicPanel(currentInfo, currentName, forceRefresh);
            ImageCacheManager.SetActiveKeys(_currentCacheKeys.Where(k => !string.IsNullOrEmpty(k)));
            _lastUpdateLabel.Text = Loc.L($"最后更新: {DateTime.Now:HH:mm:ss}", $"Last update: {DateTime.Now:HH:mm:ss}");
            UpdateSteamStateLabel();
            UpdateAppSyncDisplay();
            UpdateAppIcon();
            UpdateUpdateBadge();
        }
        catch (Exception ex)
        {
            UiHealth.Report("overview-refresh", ex);
            _lastUpdateLabel.Text = Loc.L($"更新失败: {ex.Message}", $"Update failed: {ex.Message}");
        }
    }

    internal void UpdateOutputPreview(string output, DateTime utcNow)
    {
        var changed = output != _displayedOutput;
        if (output != _displayedOutput || utcNow >= _copyFeedbackExpiresUtc)
            _outputBudget.Feedback = "";
        if (output != _displayedOutput)
        {
            _displayedOutput = output;
            _outputPreview.Text = output.Length > 0 ? output : Loc.L("尚无已推送状态", "No status has been pushed yet");
            _outputPreview.ForeColor = output.Length > 0 ? Theme.Ink : Theme.Muted;
            _outputPreview.Cursor = output.Length > 0 ? Cursors.Hand : Cursors.Default;
            _outputPreview.AccessibleDescription = output;
            _songUrlHint.SetToolTip(_outputPreview, output.Length > 0 ? Loc.L($"点击复制：{output}", $"Click to copy: {output}") : null);
        }
        _outputBudget.Value = System.Text.Encoding.UTF8.GetByteCount(output);
        if (changed) RelayoutForSize();
    }

    internal bool CopyOutput(Action<string> writeClipboard, DateTime utcNow)
    {
        var output = _displayedOutput;
        if (output.Length == 0) return false;
        var success = false;
        try { writeClipboard(output); success = true; }
        catch (Exception ex) { Logger.Warn($"[UI] 复制状态失败: {ex.Message}"); }
        // 原生剪贴板调用可能泵送消息；内容已变化时，不把旧内容的复制反馈贴到新内容上。
        if (_displayedOutput == output)
        {
            _outputBudget.Feedback = success ? Loc.L("已复制", "Copied") : Loc.L("复制失败，请重试", "Copy failed. Retry");
            _outputBudget.ForeColor = success ? Theme.Accent : Theme.OnAir;
            _copyFeedbackExpiresUtc = utcNow.AddMilliseconds(1200);
        }
        return success;
    }

    /// <summary>界面每秒刷新是否该跑：窗口隐藏（托盘驻留）或最小化时停，恢复时由调用方补刷一次。</summary>
    internal static bool ShouldRunUiRefresh(bool visible, bool minimized) => visible && !minimized;

    /// <summary>按 ShouldRunUiRefresh 的口径同步定时器状态；重新开跑时立刻补刷一次，避免看到旧数据。</summary>
    private void SyncUpdateTimerState()
    {
        var shouldRun = _embeddedSettings == null && ShouldRunUiRefresh(Visible, WindowState == FormWindowState.Minimized);
        if (_updateTimer.Enabled == shouldRun) return;
        _updateTimer.Enabled = shouldRun;
        if (shouldRun) UpdateDisplay(forceRefresh: true);
    }
    private void UpdateSteamStateLabel()
    {
        if (_steamStateLabel == null) return;
        var session = Program.GetSessionManager();
        var config = Configurations.Instance.Settings;
        string text;
        Color color;
        if (!config.EnableSteamSync)
        {
            text = Loc.L("Steam 同步未启用", "Steam sync is disabled");
            color = Theme.Muted;
        }
        else if (session == null)
        {
            text = Loc.L("Steam 服务未初始化", "Steam service not initialized");
            color = Theme.OnAir;
        }
        else if (!session.IsLoggedOn)
        {
            text = session.IsConnected ? Loc.L("Steam 未登录", "Not signed in to Steam") : Loc.L("正在连接 Steam...", "Connecting to Steam...");
            color = session.IsConnected ? Theme.Warn : Theme.Muted;
        }
        else if (config.PauseWhenPlayingGame && Program.GetSteamManager()?.IsRealGameActive == true)
        {
            text = Loc.L("正在玩 Steam 游戏，状态同步已暂停", "Playing a Steam game — status sync paused");
            color = Theme.Warn;
        }
        else
        {
            var onAir = _displayedOutput.Length > 0 && Program.GetSteamManager()?.ManualPause != true;
            (text, color) = SyncPresentation(onAir);
        }
        if (_steamStateLabel.Text != text)
        {
            _steamStateLabel.Text = text;
            _steamStateLabel.ForeColor = color;
        }
    }
    internal static (string Text, Color Color) SyncPresentation(bool syncing) => syncing
        ? (Loc.L("● 同步中", "● Syncing"), Theme.Accent)
        : (Loc.L("● 待机", "● Idle"), Theme.Muted);
    /// <summary>首页音乐面板：跟随当前活跃源（受播放器优先级与"正在播放优先"规则影响）。</summary>
    /// <summary>
    /// 字节封面的"变化指纹"（用于提前返回时的比较）。
    /// <para>
    /// ⚠️ 必须把字节封面纳入比较：SMTC 类来源的 <c>Cover</c> 恒为空串、封面走 <c>CoverImage</c> 字节，
    /// 漏比就会出现"标题/歌手/专辑都没变、只有封面变了"时整段被跳过、封面不刷新 ——
    /// RpcManager.DetectStateChange 曾为同一类问题专门补过 Cover 比较，这里必须对齐。
    /// 用长度作指纹：换封面时长度几乎必然不同，且不必逐字节比较（省开销）。
    /// </para>
    /// </summary>
    private static int CoverImageLengthOf(PlayerInfo info) => info.CoverImage?.Length ?? -1;

    private void UpdateMusicPanel(PlayerInfo? playerInfo, string playerName, bool forceRefresh)
    {
        if (!string.IsNullOrEmpty(playerName) && _lastMusicSourceName != playerName)
        {
            _lastMusicSourceName = playerName;
            _playerNameLabels[0].Text = Loc.PlayerName(playerName);
            _playerNameLabels[0].ForeColor = GetPlayerAccentColor(playerName);
        }
        UpdatePlayerDisplay(0, playerInfo, playerName, playerInfo != null, forceRefresh, RpcManager.ErrorCode.None);
    }

    private void UpdatePlayerDisplay(int index, PlayerInfo? playerInfo, string playerName, bool isActive,
        bool forceRefresh, RpcManager.ErrorCode lastError)
    {
        var lastInfo = _lastPlayerInfos[index];
        var lastActive = _lastActiveStates[index];
        if (!forceRefresh && lastActive == isActive && lastError == RpcManager.ErrorCode.None)
        {
                if (!isActive) return;
                // ⚠️ 内容没变也要放行一种情况：封面还在等重试。
                // 否则暂停状态下（标题/封面/进度都不变）永远走不到下面的下载分支，
                // 一次网络抖动就能让封面整首空白。
                var coverRetryPending = !forceRefresh &&
                    !string.IsNullOrEmpty(playerInfo?.Cover) &&
                    playerInfo?.Cover != _currentCoverUrls[index] &&
                    DateTime.UtcNow >= _coverRetryAt[index];
            if (lastInfo.HasValue && playerInfo.HasValue &&
                lastInfo.Value.Title == playerInfo.Value.Title &&
                lastInfo.Value.Artists == playerInfo.Value.Artists &&
                lastInfo.Value.Album == playerInfo.Value.Album &&
                lastInfo.Value.Cover == playerInfo.Value.Cover &&
                CoverImageLengthOf(lastInfo.Value) == CoverImageLengthOf(playerInfo.Value) &&
                lastInfo.Value.Pause == playerInfo.Value.Pause &&
                Math.Abs(lastInfo.Value.Schedule - playerInfo.Value.Schedule) < 0.5 && 
                Math.Abs(lastInfo.Value.Duration - playerInfo.Value.Duration) < 0.5) 
            {
                    if (!coverRetryPending) return;
            }
        }
        _lastPlayerInfos[index] = playerInfo;
        _lastActiveStates[index] = isActive;
        if (isActive && playerInfo != null)
        {
            const string zeroWidthSpace = "\u200B";
            var title = string.IsNullOrEmpty(playerInfo.Value.Title)
                ? StringUtils.GetTruncatedStringByMaxByteLength(Loc.L("未知歌曲", "Unknown track"), 128)
                : StringUtils.GetTruncatedStringByMaxByteLength(playerInfo.Value.Title + zeroWidthSpace, 128);
            var artists = string.IsNullOrEmpty(playerInfo.Value.Artists)
                ? ""
                : StringUtils.GetTruncatedStringByMaxByteLength(playerInfo.Value.Artists + zeroWidthSpace, 128);
            var album = string.IsNullOrEmpty(playerInfo.Value.Album)
                ? ""
                : StringUtils.GetTruncatedStringByMaxByteLength(playerInfo.Value.Album + zeroWidthSpace, 128);
            var currentSongId = playerInfo.Value.Identity;
            var previousSongId = _currentSongIds[index];
            if (!string.IsNullOrEmpty(currentSongId) && currentSongId != previousSongId)
            {
                _currentSongIds[index] = currentSongId;
            }
            if (_songTitleLabels[index].Text != title) _songTitleLabels[index].Text = title;
            var artistText = string.IsNullOrEmpty(artists) ? "" : $"{Loc.L("歌手", "Artist")} · {artists}";
            if (_artistLabels[index].Text != artistText) _artistLabels[index].Text = artistText;
            var albumText = string.IsNullOrEmpty(album) ? "" : $"{Loc.L("专辑", "Album")} · {album}";
            if (_albumLabels[index].Text != albumText) _albumLabels[index].Text = albumText;
            _statusLabels[index].Glyph = playerInfo.Value.Pause ? PlaybackGlyph.Pause : PlaybackGlyph.Play;
            var statusText = playerInfo.Value.Pause ? Loc.L("已暂停", "Paused") : Loc.L("正在播放", "Playing");
            var statusColor = playerInfo.Value.Pause ? Theme.Warn : Theme.Ink;
            if (_statusLabels[index].Text != statusText)
            {
                _statusLabels[index].Text = statusText;
                _statusLabels[index].ForeColor = statusColor;
            }
            // ⚠️ 必须同时要求两个值都有限：本工程开了 CheckForOverflowUnderflow，
            // 而 NaN 参与除法后 (int) 转型会抛 OverflowException（异常会冒到全局兜底）。
            // 位置来自播放器内存读取，读到错位数据时出现 NaN/Infinity 是现实可能的。
            if (playerInfo.Value.Duration > 0 &&
                double.IsFinite(playerInfo.Value.Schedule) && double.IsFinite(playerInfo.Value.Duration))
            {
                var progressPercentage = (int)Math.Clamp(
                    playerInfo.Value.Schedule / playerInfo.Value.Duration * 100, 0, 100);
                var newValue = progressPercentage;
                if (_progressBars[index].Value != newValue) _progressBars[index].Value = newValue;
                // ⚠️ 不能写成 TimeSpan 的 mm\:ss：那只输出分与秒、丢掉小时位，
                // 超过一小时的曲目/视频总时长会显示成 08:20 而不是 1:08:20（实测踩过）
                var progressText = $"{SteamStatusManager.FormatClockTime(playerInfo.Value.Schedule)} / " +
                                   $"{SteamStatusManager.FormatClockTime(playerInfo.Value.Duration)}";
                if (_progressLabels[index].Text != progressText) _progressLabels[index].Text = progressText;
            }
            else
            {
                if (_progressBars[index].Value != 0) _progressBars[index].Value = 0;
                if (_progressLabels[index].Text != "0:00 / 0:00") _progressLabels[index].Text = "0:00 / 0:00";
            }
            if (!string.IsNullOrEmpty(playerInfo.Value.Cover))
            {
                var uniqueCacheKey = string.IsNullOrEmpty(currentSongId)
                    ? playerInfo.Value.Cover
                    : $"{playerInfo.Value.Cover}_{currentSongId}";
                // 缓存保护 key 延迟到新封面真正显示时再登记（见 LoadCoverAsyncWithUniqueKey），此间旧 key 保持保护状态
                // 同封面只在"没请求过"时才发起；失败过的按退避重试（见下方失败分支）
                if (_currentCoverUrls[index] != playerInfo.Value.Cover &&
                    DateTime.UtcNow >= _coverRetryAt[index])
                {
                    _currentCoverUrls[index] = playerInfo.Value.Cover;
                    Logger.Diagnose(
                        $"Updating cover for '{playerInfo.Value.Title}' (ID: {currentSongId}).");
                    Logger.Diagnose($"  - Cover URL: {playerInfo.Value.Cover}");
                    Logger.Diagnose($"  - Cache Key: {uniqueCacheKey}");
                    LoadCoverAsyncWithUniqueKey(index, playerInfo.Value.Cover, uniqueCacheKey);
                }
            }
            else if (playerInfo.Value.CoverImage is { Length: > 0 } coverBytes)
            {
                // SMTC 类来源（浏览器媒体 / 千千静听）给的是封面**图片字节**，不是 URL：
                // 直接解码显示，不走下载与磁盘缓存 —— 切换最快，也不需要临时文件。
                // 变化判定用"标题 + 字节长度"（同一视频封面不会变；换标题或换图即视为要换）。
                var key = $"smtc|{playerName}|{playerInfo.Value.Title}|{coverBytes.Length}";
                if (_currentCacheKeys[index] != key)
                {
                    var image = DecodeImageOrNull(coverBytes);
                    if (image != null)
                    {
                        _currentCacheKeys[index] = key;
                        // ⚠️ 解码出的位图必须交给 _placeholderImages 托管：该数组在每条切换路径上都会被
                        // Dispose，否则旧位图只能等终结器回收，GDI+ 句柄会在 GC 之间持续堆积
                        // （URL 封面由 ImageCacheManager 托管，字节封面没有别人管）。
                        _placeholderImages[index]?.Dispose();
                        _placeholderImages[index] = image;
                        _placeholderIconPaths[index] = "";
                        _coverPictureBoxes[index].BackColor = Color.White;
                        _coverPictureBoxes[index].Image = image;
                        _currentCoverUrls[index] = "";
                        Logger.Diagnose($"[封面] SMTC 图片已显示（{coverBytes.Length} 字节，{playerInfo.Value.Title}）");
                    }
                    else
                    {
                        // 解码失败：不空着，退回图标占位
                        ShowPlaceholderIcon(index, playerName);
                    }
                }
            }
            else
            {
                _currentCacheKeys[index] = "";
                ShowPlaceholderIcon(index, playerName);
            }
            // 标题与歌名颜色：默认跟随播放器品牌色，可在设置→显示→外观中自定义
            var appearance = Configurations.Instance.Settings;
            var accentColor = !appearance.AppearanceTitleFollowPlayer && appearance.AppearanceTitleColorArgb is int customTitleArgb
                ? Color.FromArgb(customTitleArgb)
                : GetPlayerAccentColor(playerName);
            if (_playerNameLabels[index].ForeColor != accentColor)
                _playerNameLabels[index].ForeColor = accentColor;
            var titleColor = !appearance.AppearanceSongFollowPlayer && appearance.AppearanceSongColorArgb is int customSongArgb
                ? Color.FromArgb(customSongArgb)
                : ToReadableTitleColor(accentColor);
            if (_songTitleLabels[index].ForeColor != titleColor)
                _songTitleLabels[index].ForeColor = titleColor;
        }
        else
        {
            var defaultTitle = StringUtils.GetTruncatedStringByMaxByteLength(Loc.L("未在播放音乐", "Nothing playing"), 128);
            if (_songTitleLabels[index].Text != defaultTitle) _songTitleLabels[index].Text = defaultTitle;
            if (_artistLabels[index].Text != "") _artistLabels[index].Text = "";
            if (_albumLabels[index].Text != "") _albumLabels[index].Text = "";
            _statusLabels[index].Glyph = PlaybackGlyph.None;
            string statusText;
            switch (lastError)
            {
                case RpcManager.ErrorCode.PermissionDenied:
                    statusText = Loc.L("⚠️ 需要管理员运行", "⚠️ Admin rights required");
                    break;
                case RpcManager.ErrorCode.DllNotFound:
                    statusText = Loc.L("⚠️ 播放器组件未加载", "⚠️ Player component not loaded");
                    break;
                case RpcManager.ErrorCode.VersionNotSupported:
                    statusText = Loc.L("⚠️ 版本不支持/特征码失效", "⚠️ Unsupported version / pattern not found");
                    break;
                default:
                    statusText = Loc.L("未在播放", "Not playing");
                    break;
            }
            if (_statusLabels[index].Text != statusText)
            {
                _statusLabels[index].Text = statusText;
                _statusLabels[index].ForeColor = lastError != RpcManager.ErrorCode.None ? Theme.OnAir : Theme.Muted;
            }
            if (_progressBars[index].Value != 0) _progressBars[index].Value = 0;
            if (_progressLabels[index].Text != "0:00 / 0:00") _progressLabels[index].Text = "0:00 / 0:00";
            if (_coverPictureBoxes[index].Image != null)
            {
                _coverPictureBoxes[index].Image = null;
                _coverPictureBoxes[index].BackColor = Color.LightGray;
            }
            // ⚠️ 记忆路径与托管图像也要清：否则下次这个播放器再播放时，
            // ShowPlaceholderIcon 会因为"路径没变"直接返回，封面永久停在灰块。
            _placeholderIconPaths[index] = "";
            _placeholderImages[index]?.Dispose();
            _placeholderImages[index] = null;
            if (_playerNameLabels[index].ForeColor != Color.Gray) _playerNameLabels[index].ForeColor = Theme.Muted;
            _currentSongIds[index] = string.Empty;
            _currentCoverUrls[index] = string.Empty;
            _currentCacheKeys[index] = string.Empty;
        }
    }
    /// <summary>数据层 key → 中文显示名（与 RpcManager.GetPlayerEntry 的口径一致）。</summary>
    internal static string PlayerNameFor(string key) => key switch
    {
        "NetEase" => "网易云音乐",
        "Tencent" => "QQ音乐",
        "LxMusic" => "洛雪音乐",
        "KuGou" => "酷狗音乐",
        "TTPlayer" => "千千静听",
        "Spotify" => "Spotify",
        "Browser" => "浏览器媒体",
        _ => ""
    };

    /// <summary>
    /// 每个播放器在"没有封面可显示"时，都退回**它自己的程序图标**（而不是一个灰块）。
    /// <para>
    /// 哪些情况会没有封面：酷狗 / 千千静听本身不提供封面 URL；网易云 / QQ 音乐 / 洛雪的封面可能下载失败
    /// （没网、图挂了、封面还没就绪）；浏览器媒体在页面没有海报时也一样。
    /// 与其让用户看一个灰方块，不如显示"这是哪个播放器"。
    /// </para>
    /// <para>
    /// 返回可执行文件路径；拿不到（进程已退出 / 读不到路径）返回 null，此时界面才退回空白灰块。
    /// </para>
    /// </summary>
    private static string? GetPlaceholderIconSource(string playerName)
    {
        string? path = playerName switch
        {
            // 网易云的进程名就是 cloudmusic.exe；QQ 是 QQMusic.exe；洛雪是 lx-music-desktop.exe
            "网易云音乐" => GetProcessPathByName("cloudmusic"),
            "QQ音乐" => GetProcessPathByName("QQMusic"),
            "洛雪音乐" => GetProcessPathByName("lx-music-desktop"),
            "酷狗音乐" => KuGou.FindAppIconPath(),
            "千千静听" => GetProcessPathByName("TTPlayerRebuild"),
            "Spotify" => GetProcessPathByName("Spotify"),
            // 浏览器媒体拿不到缩略图时同样用浏览器自己的图标占位（文档与更新日志都是这么承诺的）
            "浏览器媒体" => GetAnyBrowserPath(),
            _ => null
        };
        return path != null && System.IO.File.Exists(path) ? path : null;
    }

    /// <summary>
    /// 常见浏览器的可执行文件路径（用于封面缺失时的占位图标）。
    /// <para>
    /// ⚠️ 优先用"**正在播放的那个**浏览器"的路径（由 BrowserMedia 在成功读取时记下），
    /// 而不是按白名单取"第一个在运行的" —— 浏览器常年挂在后台，按顺序取会张冠李戴
    /// （Firefox 在放歌却显示 Edge 图标）。取不到才退回白名单顺序。
    /// </para>
    /// </summary>
    private static string? GetAnyBrowserPath()
    {
        var playing = Players.BrowserMedia.LastActiveBrowserPath;
        if (!string.IsNullOrEmpty(playing) && System.IO.File.Exists(playing)) return playing;
        foreach (var name in new[] { "msedge", "chrome", "brave", "vivaldi", "opera", "firefox" })
        {
            var path = AppResource.TryGetProcessPath(name);
            if (path != null) return path;
        }
        return null;
    }

    private static string? GetProcessPathByName(string processName) => AppResource.TryGetProcessPath(processName);

    /// <summary>
    /// 把封面图片字节解码成独立位图；失败返回 null（调用方退回图标占位，不留空）。
    /// <para>
    /// ⚠️ 必须复制成新位图：<see cref="Image.FromStream"/> 解码出的 Image **依赖流存活**，
    /// 直接返回它会在流释放后抛异常（表现为封面时有时无）。
    /// </para>
    /// </summary>
    private static Image? DecodeImageOrNull(byte[] bytes)
    {
        try
        {
            using var stream = new MemoryStream(bytes);
            using var decoded = Image.FromStream(stream);
            return new Bitmap(decoded);
        }
        catch (Exception ex)
        {
            Logger.Diagnose($"[封面] 图片字节解码失败（{bytes.Length} 字节）: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// 用播放器自身的程序图标占位（酷狗 / 千千静听 / 浏览器媒体这些没有封面 URL 的来源）。
    /// 图标每次现取（LoadExecutableIcon 每次返回新对象），所以按"来源路径是否变化"决定要不要换，
    /// 而不是比引用 —— 否则每秒都会重设一次图片。取不到图标时退回空白灰块。
    /// </summary>
    private void ShowPlaceholderIcon(int index, string playerName)
    {
        var placeholderPath = GetPlaceholderIconSource(playerName);
        if (placeholderPath != null)
        {
            // ⚠️ 不能只看"记住的路径"：记忆里还是这个路径、但 PictureBox 上现在挂的可能已经是别的图
            // （例如中间切到有 URL 封面的播放器、或切到无活跃源被清成灰块）。
            // 只比路径就会出现：封面清空后再也恢复不了、或一直显示上一个播放器的封面。
            if (_placeholderIconPaths[index] == placeholderPath &&
                ReferenceEquals(_coverPictureBoxes[index].Image, _placeholderImages[index]))
            {
                return;
            }
            var icon = AppResource.LoadExecutableIcon(placeholderPath);
            if (icon == null) return;
            _placeholderIconPaths[index] = placeholderPath;
            _placeholderImages[index]?.Dispose();
            _placeholderImages[index] = icon;
            _coverPictureBoxes[index].BackColor = Color.White;
            _coverPictureBoxes[index].Image = icon;
            _currentCoverUrls[index] = "";
            return;
        }
        if (_coverPictureBoxes[index].Image == null) return;
        _coverPictureBoxes[index].Image = null;
        _coverPictureBoxes[index].BackColor = Color.LightGray;
        _currentCoverUrls[index] = "";
        _placeholderIconPaths[index] = "";
        _placeholderImages[index]?.Dispose();
        _placeholderImages[index] = null;
    }

    /// <summary>
    /// 播放器强调色（主界面标题与歌名共用，取 <see cref="_playerColors"/> 品牌色）。internal 便于单测。
    /// <para>
    /// ⚠️ 必须**同时认数据层 key 与中文名**：调用方（<c>RpcManager.ResolveActiveState</c>）传来的
    /// <c>playerName</c> 是中文名（"酷狗音乐"），而 <see cref="_playerKeys"/> 里是 key（"KuGou"）。
    /// 只认 key 的话，酷狗与千千静听会静默掉进兜底色（调用方传的是中文名）。
    /// </para>
    /// </summary>
    internal static Color GetPlayerAccentColor(string playerName)
    {
        var index = Array.IndexOf(_playerKeys, playerName);
        if (index < 0)
        {
            // 中文名形态：按 key 顺序逐个比对中文名
            for (var i = 0; i < _playerKeys.Length; i++)
            {
                if (PlayerNameFor(_playerKeys[i]) == playerName)
                {
                    index = i;
                    break;
                }
            }
        }
        return index >= 0 ? _playerColors[index] : Color.FromArgb(122, 120, 220);
    }

    // ================= 背景图比例跟随 =================

    /// <summary>当前背景图（含裁剪区）的宽高比；无图时用基准 620×430。</summary>
    /// <summary>按归一化裁剪区裁出背景图（无裁剪 / 参数非法时返回整图副本）。</summary>
    private static Bitmap ExtractCropped(Image source, double[]? crop)
    {
        var rect = BackgroundGeometry.ToPixelCrop(crop, source.Width, source.Height);
        var bitmap = new Bitmap(rect.Width, rect.Height);
        using var graphics = Graphics.FromImage(bitmap);
        graphics.DrawImage(source, new Rectangle(0, 0, rect.Width, rect.Height), rect, GraphicsUnit.Pixel);
        return bitmap;
    }

    /// <summary>概览与设置共用窗口尺寸，变化时保持中心并限制在工作区。</summary>
    private void ApplyWindowSizing()
    {
        var target = Theme.FitWindowClientSize(this);
        if (ClientSize == target) return;
        var center = new Point(Left + (Width / 2), Top + (Height / 2));
        ClientSize = target;
        if (!Visible) return;
        Left = center.X - (Width / 2);
        Top = center.Y - (Height / 2);
        var area = Screen.FromControl(this).WorkingArea;
        if (Left < area.Left) Left = area.Left;
        if (Top < area.Top) Top = area.Top;
        if (Right > area.Right) Left = area.Right - Width;
        if (Bottom > area.Bottom) Top = area.Bottom - Height;
    }

    private bool _relayoutScheduled;

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        ApplyWindowSizing();
        ScheduleRelayout();
    }

    /// <summary>
    /// 延后一拍再重排：Resize 事件触发时 ClientSize 可能还是旧值或退化值（0），
    /// 当场用它会把 0 宽传给面板 —— 面板 0 宽时渐变画刷会抛异常（v0.4.2 实测崩溃点）。
    /// </summary>
    private void ScheduleRelayout()
    {
        if (IsDisposed || Disposing) return;
        if (!IsHandleCreated)
        {
            RelayoutForSize();
            return;
        }
        if (_relayoutScheduled) return;
        _relayoutScheduled = true;

        void Apply()
        {
            _relayoutScheduled = false;
            if (IsDisposed) return;
            RelayoutForSize();
        }

        try { BeginInvoke(Apply); }
        catch (InvalidOperationException) { _relayoutScheduled = false; }
    }

    /// <summary>按当前客户区尺寸重排控件（面板左右铺满，底部栏贴底）。</summary>
    private void RelayoutForSize()
    {
        // 最小化 / 布局中途 ClientSize 可能是退化值（0 甚至负）：夹到设计下限，别把 0 宽传给子面板
        var scale = DeviceDpi / 96f;
        Point P(int x, int y) => new((int)Math.Round(x * scale), (int)Math.Round(y * scale));
        Size S(int width, int height) => new((int)Math.Round(width * scale), (int)Math.Round(height * scale));
        Rectangle R(int x, int y, int width, int height) => new(P(x, y), S(width, height));
        var w = Math.Max(BackgroundGeometry.MinClientWidth, (int)Math.Round(ClientSize.Width / scale));
        var h = Math.Max(BackgroundGeometry.MinClientHeight, (int)Math.Round(ClientSize.Height / scale));
        int Line(Control control, int minimum) => Math.Max(minimum, (int)Math.Ceiling(control.Font.Height / scale) + 4);

        var musicPanel = _playerPanels[0];
        if (musicPanel != null)
        {
            musicPanel.Location = P(0, 0);
            musicPanel.Size = S(w, 136);
        }

        // 音乐面板右列（状态 / 进度 / 时间）贴着右边
        var rightColumnX = w - 200;
        _statusLabels[0].Location = P(rightColumnX, 20);
        var progressTop = Math.Max(52, 20 + Line(_statusLabels[0], 16) + 12);
        _progressBars[0].Bounds = R(rightColumnX, progressTop, 168, 6);
        _progressLabels[0].Location = P(rightColumnX, progressTop + 24);
        var textMax = new Size(Math.Max(160, w - 320), 0);
        var titleHeight = Line(_songTitleLabels[0], 40);
        _songTitleLabels[0].AutoSize = false;
        _songTitleLabels[0].AutoEllipsis = true;
        _songTitleLabels[0].Padding = Padding.Empty;
        _songTitleLabels[0].MaximumSize = S(textMax.Width, titleHeight);
        _songTitleLabels[0].Size = S(textMax.Width, titleHeight);
        var textTop = Math.Max(48, 16 + Line(_playerNameLabels[0], 16) + 12);
        _songTitleLabels[0].Parent!.Location = P(88, textTop);
        var musicHeight = textTop + titleHeight + 16;
        foreach (var label in new[] { _artistLabels[0], _albumLabels[0] })
        {
            label.Padding = Padding.Empty;
            label.AutoSize = false;
            label.AutoEllipsis = true;
            var lineHeight = Line(label, 22);
            label.MaximumSize = S(textMax.Width, lineHeight);
            label.Size = S(textMax.Width, lineHeight);
            musicHeight += lineHeight;
            label.ForeColor = Theme.Muted;
        }
        musicHeight = Math.Max(136, Math.Max(musicHeight, progressTop + 24 + Line(_progressLabels[0], 16) + 16));
        if (musicPanel != null) musicPanel.Height = S(0, musicHeight).Height;

        if (_appSyncDivider != null)
        {
            _appSyncDivider.Location = P(16, musicHeight);
            _appSyncDivider.Size = S(Math.Max(100, w - 32), 1);
        }
        _appSyncPanel.Location = P(0, musicHeight + 16);
        var appTextMax = new Size(Math.Max(160, w - 160), 0);
        var appNameTop = Math.Max(32, 8 + Line(_appHeadingLabel, 16) + 8);
        var appNameHeight = Line(_appNameLabel, 28);
        _appNameLabel.MaximumSize = S(appTextMax.Width, appNameHeight);
        _appNameLabel.Location = P(88, appNameTop);
        _appNameLabel.Height = S(0, appNameHeight).Height;
        _appNameLabel.Width = S(appTextMax.Width, 0).Width;
        var categoryTop = appNameTop + appNameHeight + 4;
        var categoryHeight = Line(_appCategoryLabel, 22);
        _appCategoryLabel.AutoSize = false;
        _appCategoryLabel.AutoEllipsis = true;
        _appCategoryLabel.Bounds = R(88, categoryTop, appTextMax.Width, categoryHeight);
        var appStatusTop = categoryTop + categoryHeight + 4;
        var appStatusHeight = Line(_appStatusLabel, 22);
        _appStatusLabel.AutoSize = false;
        _appStatusLabel.AutoEllipsis = true;
        _appStatusLabel.MaximumSize = S(appTextMax.Width, appStatusHeight);
        _appStatusLabel.Bounds = R(88, appStatusTop, appTextMax.Width, appStatusHeight);
        _appStatusDot.Location = P(74, appStatusTop + (appStatusHeight - 7) / 2);
        _appSyncPanel.Size = S(w, Math.Max(112, appStatusTop + appStatusHeight + 12));

        // 底部栏贴底
        _outputHeading.AutoSize = false;
        _outputHeading.AutoEllipsis = true;
        var measured = TextRenderer.MeasureText(_outputPreview.Text, _outputPreview.Font,
            new Size((int)Math.Round((w - 32) * scale), 1000), TextFormatFlags.WordBreak | TextFormatFlags.NoPadding);
        var naturalWidth = TextRenderer.MeasureText(_outputPreview.Text, _outputPreview.Font,
            new Size(10000, 1000), TextFormatFlags.SingleLine | TextFormatFlags.NoPadding).Width;
        // GDI 的 WordBreak 测量可能把连续字符当成整词；至少预留按实际宽度折行的高度。
        var wrappedLines = Math.Max(1, (int)Math.Ceiling(naturalWidth / ((w - 32) * (double)scale)));
        var outputHeight = Math.Clamp((int)Math.Ceiling(Math.Max(measured.Height, wrappedLines * _outputPreview.Font.Height) / scale) + 4,
            24, Math.Max(56, Line(_outputPreview, 24) * 3));
        var actionHeight = Line(_settingsButton, 30) + 4;
        var actionWidth = Math.Max(88, (int)Math.Ceiling(TextRenderer.MeasureText(_settingsButton.Text, _settingsButton.Font).Width / scale) + 24);
        var actionTop = h - 10 - actionHeight;
        var budgetHeight = Line(_outputBudget, 24);
        var budgetTop = actionTop - 8 - budgetHeight;
        var outputTop = budgetTop - 8 - outputHeight;
        var headingHeight = Math.Max(Line(_outputHeading, 24), Line(_steamStateLabel, 24));
        var headingWidth = Math.Clamp((int)Math.Ceiling(TextRenderer.MeasureText(_outputHeading.Text, _outputHeading.Font).Width / scale) + 8, 152, w / 3);
        _outputHeading.Bounds = R(16, outputTop - headingHeight - 6, headingWidth, headingHeight);
        _steamStateLabel.Bounds = R(32 + headingWidth, outputTop - headingHeight - 6, w - headingWidth - 48, headingHeight);
        _outputPreview.Bounds = R(16, outputTop, w - 32, outputHeight);
        _outputBudget.Bounds = R(16, budgetTop, w - 32, budgetHeight);
        _lastUpdateLabel.AutoSize = false;
        _lastUpdateLabel.AutoEllipsis = true;
        _lastUpdateLabel.TextAlign = ContentAlignment.MiddleLeft;
        _lastUpdateLabel.Bounds = R(16, actionTop, w - actionWidth - 48, actionHeight);
        _settingsButton.Bounds = R(w - actionWidth - 16, actionTop, actionWidth, actionHeight);
    }

    /// <summary>应用外观设置（背景色 / 背景图 / 字体）；启动与设置关闭后调用。</summary>
    internal void ApplyAppearance()
    {
        var settings = Configurations.Instance.Settings;
        try
        {
            // 背景色
            BackColor = settings.AppearanceBackgroundColorArgb is int backgroundArgb
                ? Color.FromArgb(backgroundArgb)
                : Theme.Paper;

            // 背景图（替换前释放旧图，避免句柄泄漏）
            var oldBackground = BackgroundImage;
            BackgroundImage = null;
            oldBackground?.Dispose();
            if (!string.IsNullOrWhiteSpace(settings.AppearanceBackgroundImage) &&
                File.Exists(settings.AppearanceBackgroundImage))
            {
                try
                {
                    using var stream = File.OpenRead(settings.AppearanceBackgroundImage);
                    using var loaded = Image.FromStream(stream);
                    // 复制一份：Image.FromStream 要求源流保持打开，而 stream 会被释放
                    BackgroundImage = ExtractCropped(loaded, settings.BackgroundCropRect);
                    BackgroundImageLayout = settings.AppearanceBackgroundLayout switch
                    {
                        "Zoom" => ImageLayout.Zoom,
                        "Tile" => ImageLayout.Tile,
                        "Center" => ImageLayout.Center,
                        _ => ImageLayout.Stretch
                    };
                }
                catch (Exception e)
                {
                    Logger.Warn($"[Appearance] 背景图加载失败: {e.Message}");
                }
            }

            // 子控件透明化：让半透明面板透出背景（文本/图片不挡底）
            ApplyChildTransparency();

            ApplyAppearanceFont();

            // 背景仍按所选布局显示，窗口尺寸与设置保持一致。
            ApplyWindowSizing();
            RelayoutForSize();
        }
        catch (Exception e)
        {
            Logger.Warn($"[Appearance] 应用外观失败: {e.Message}");
        }
    }

    /// <summary>把面板与状态栏内的文本/图片控件设为透明，透出半透明面板与背景。</summary>
    private void ApplyChildTransparency()
    {
        foreach (var panel in new Control?[] { _playerPanels[0], _appSyncPanel })
        {
            if (panel == null) continue;
            foreach (Control child in panel.Controls)
            {
                MakeTransparentRecursive(child);
            }
        }
        _lastUpdateLabel.BackColor = Color.Transparent;
        _steamStateLabel.BackColor = Color.Transparent;
        _outputHeading.BackColor = Color.Transparent;
        _outputPreview.BackColor = Color.Transparent;
        _outputBudget.BackColor = Color.Transparent;
    }

    private static void MakeTransparentRecursive(Control control)
    {
        if (control is Label or PictureBox or FlowLayoutPanel or Panel)
        {
            control.BackColor = Color.Transparent;
        }
        if (control.HasChildren)
        {
            foreach (Control child in control.Controls)
            {
                MakeTransparentRecursive(child);
            }
        }
    }

    private static Color ToReadableTitleColor(Color color)
    {
        var luminance = (0.299 * color.R + 0.587 * color.G + 0.114 * color.B) / 255.0;
        if (luminance <= 0.6) return color;
        var factor = 0.6 / Math.Max(luminance, 0.001);
        return Color.FromArgb(
            (int)(color.R * factor),
            (int)(color.G * factor),
            (int)(color.B * factor));
    }

    private async void LoadCoverAsyncWithUniqueKey(int index, string coverUrl, string forceCacheKey)
    {
        try
        {
            var image = await ImageCacheManager.LoadImageAsync(forceCacheKey, coverUrl);
            if (IsDisposed || Disposing) return;
            if (image is null)
            {
                // 下载失败（网络抖动 / 对端 404 / 超时）：把"已请求过这个 URL"的印象清掉，
                // 并安排 10 秒后再试 —— 否则同一首歌的封面会整首保持空白。
                if (IsHandleCreated)
                {
                    await UpdateCoverUiAsync(() =>
                    {
                        if (coverUrl == _currentCoverUrls[index]) _currentCoverUrls[index] = "";
                        _coverRetryAt[index] = DateTime.UtcNow + CoverRetryDelay;
                        Logger.Diagnose($"封面下载失败，10 秒后重试: {coverUrl}");
                    });
                }
                return;
            }
            _coverRetryAt[index] = DateTime.MinValue;
            if (IsHandleCreated && image != null)
            {
                await UpdateCoverUiAsync(() =>
                {
                    if (coverUrl == _currentCoverUrls[index])
                    {
                        var pictureBox = _coverPictureBoxes[index];
                        try
                        {
                            _ = image.RawFormat;
                            pictureBox.Image = image;
                            _currentCacheKeys[index] = forceCacheKey;
                            pictureBox.BackColor = Color.White;
                            // URL 封面接管显示后，必须清掉"占位图记忆"并释放托管的占位图：
                            // 否则下次切回同一个用占位图的播放器时，ShowPlaceholderIcon 会因为
                            // "路径没变"直接返回，PictureBox 上就一直留着这张 URL 封面（串图）。
                            _placeholderIconPaths[index] = "";
                            _placeholderImages[index]?.Dispose();
                            _placeholderImages[index] = null;
                        }
                        catch (Exception ex)
                        {
                            pictureBox.Image = null;
                            pictureBox.BackColor = Color.LightGray;
                            Logger.Error($"Invalid image detected: {ex.Message}");
                        }
                    }
                    else
                    {
                        Logger.Diagnose($"Stale cover update ignored for URL: {coverUrl}");
                    }
                });
            }
        }
        catch (Exception ex)
        {
            if (IsDisposed || Disposing) return;
            Logger.Error($"Failed to load cover image with timestamp: {ex.Message}");
            if (IsHandleCreated)
            {
                await UpdateCoverUiAsync(() =>
                {
                    var pictureBox = _coverPictureBoxes[index];
                    pictureBox.Image = null;
                    pictureBox.BackColor = Color.LightGray;
                });
            }
        }
    }
    private async Task UpdateCoverUiAsync(Action update)
    {
        if (IsDisposed || Disposing || !IsHandleCreated) return;
        try
        {
            await InvokeAsync(() => { if (!IsDisposed && !Disposing) update(); });
        }
        catch (InvalidOperationException) when (IsDisposed || Disposing || !IsHandleCreated) { }
    }
    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        // 显示后再按真实客户区重排一次（构造期的尺寸可能还没落定）
        RelayoutForSize();
        SyncUpdateTimerState();
    }
    /// <summary>双击歌曲标题时用默认浏览器打开歌曲链接（仅网易云/QQ 音乐提供）。</summary>
    private void OpenSongUrl(int index)
    {
        if (index < 0 || index >= _lastPlayerInfos.Length) return;
        var info = _lastPlayerInfos[index];
        if (info is not { } playerInfo || string.IsNullOrEmpty(playerInfo.Url)) return;
        try
        {
            // 只允许 http(s)：这个地址是从播放器内存里读出来的字符串，
            // 直接交给 Shell 会把本地路径/自定义协议当成"执行"而不是"打开网页"
            if (!SafeUrl.TryOpenInBrowser(playerInfo.Url, out var openError))
            {
                    if (openError is null) Logger.Warn($"打开歌曲链接被拒绝（不是 http/https 地址）: {playerInfo.Url}");
                    else Logger.Error($"打开歌曲链接失败: {openError.Message}");
                return;
            }
        }
        catch (Exception ex)
        {
            Logger.Error($"打开歌曲链接失败: {ex.Message}");
        }
    }
    private static void MainForm_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e is not { Control: true, KeyCode: Keys.R }) return;
        var beforeMemory = MemoryPressureMonitor.GetCurrentMemoryUsage();
        ImageCacheManager.ForceCleanupCache();
        var afterMemory = MemoryPressureMonitor.GetCurrentMemoryUsage();
        var freedMemory = beforeMemory - afterMemory;
        MessageBox.Show(
            Loc.L(
                $"缓存清理完成！\n清理前: {beforeMemory / 1024 / 1024:F1} MB\n清理后: {afterMemory / 1024 / 1024:F1} MB\n释放: {freedMemory / 1024 / 1024:F1} MB\n\n提示: 按 Ctrl+R 可随时清理缓存",
                $"Cache cleared!\nBefore: {beforeMemory / 1024 / 1024:F1} MB\nAfter: {afterMemory / 1024 / 1024:F1} MB\nFreed: {freedMemory / 1024 / 1024:F1} MB\n\nTip: press Ctrl+R anytime to clear the cache"),
            Loc.L("缓存清理", "Clear cache"), MessageBoxButtons.OK, MessageBoxIcon.Information);
    }
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Application.Idle -= PrepareSettingsWhenIdle;
            _updateTimer.Dispose();
            _songUrlHint.Dispose();
            if (_appIconBox != null)
            {
                var icon = _appIconBox.Image;
                _appIconBox.Image = null;
                icon?.Dispose();
            }
            var background = BackgroundImage;
            BackgroundImage = null;
            background?.Dispose();
            for (var i = 0; i < _placeholderImages.Length; i++)
            {
                if (_coverPictureBoxes[i] is PictureBox cover) cover.Image = null;
                _placeholderImages[i]?.Dispose();
                _placeholderImages[i] = null;
            }
            foreach (var font in _appearanceFonts) font.Dispose();
            _appearanceFonts.Clear();
            _defaultFonts.Clear();
        }
        base.Dispose(disposing);
    }
}
