using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;

namespace LanDesk;

internal sealed partial class DesktopShell : Form
{
    private readonly Icon windowIconBig = DeskStyle.LoadSystemBigIcon();
    private readonly Icon windowIconSmall = DeskStyle.LoadSystemSmallIcon();
    private readonly Icon productIcon = DeskStyle.LoadIcon(32);
    private readonly Icon trayConnected;
    private readonly Icon trayBusy;
    private readonly Icon trayLocked;
    private readonly NotifyIcon tray;
    private readonly TransferToast toast;
    private readonly ToolTip toolTip = new() { InitialDelay = 250, ReshowDelay = 120, AutoPopDelay = 4000 };
    private readonly System.Windows.Forms.Timer timer = new() { Interval = 500 };
    private readonly TransferHistory history;
    private readonly ClipboardHistory clipboardHistory;
    private readonly string? settingsPath;
    private readonly CoreClient live = new();
    private readonly HashSet<Guid> expandedClipIds = [];
    private readonly object prefsSaveGate = new();
    private DesktopPreferences? pendingPrefsSave;
    private int prefsSaveRunning;
    private int firewallCheckGen;
    private int refreshQueued;
    private int dndProbeBusy;
    private volatile bool cachedFullscreenDnd;
    private long lastDndCheckTick;

    private DesktopPreferences preferences;
    private volatile ConnectionState state = new(ConnectionPhase.Idle, "未连接");
    private int lastScalarStateSig = -1;
    private int lastTrustedDevicesSig = -1;
    private CancellationTokenSource? session;
    private Task? work;
    private Task? expiry;
    private bool quitting;
    private bool lockLocal;
    private bool closeHintShown;
    private bool suppressingSettingEvents;
    private long savedBannerUntil;

    private FileReceipt? observedReceipt;
    private FileReceipt? shownReceipt;
    private ClipboardToastNotice? observedClipNotice;
    private ClipboardToastNotice? shownClipNotice;
    private ClipboardFileCopy? confirmationOnPage;
    private long receiptUntil;
    private long clipNoticeUntil;
    private Guid? dismissedSend;
    private Guid? dismissedReceive;
    private Guid? recentlyCopiedClipId;
    private long recentlyCopiedUntil;
    private int lastHistorySignature = -1;
    private int historyFilterIndex; // 0: 全部, 1: 接收, 2: 发送, 3: 失败
    private int lastClipSignature = -1;
    private int clipFilterIndex; // 0: 全部, 1: 已固定, 2: 文本, 3: 截图
    private string clipSearchQuery = "";

    private readonly DeskButton lockLocalButton = new("键鼠同步", ButtonVariant.SyncOff);
    private readonly DeskButton pauseClipboardButton = new("剪贴板同步", ButtonVariant.SyncOff);
    private readonly ToolStripMenuItem trayStatusItem = new("未连接") { Enabled = false };
    private readonly ToolStripMenuItem trayConnectItem = new("连接");
    private readonly ToolStripMenuItem trayLockItem = new("键鼠同步") { CheckOnClick = false };
    private readonly ToolStripMenuItem trayPauseItem = new("剪贴板同步") { CheckOnClick = false };

    internal DesktopShell(DesktopPreferences preferences, bool autoStartLaunch = false, bool restartInput = false,
        string? profileDirectory = null)
    {
        settingsPath = profileDirectory is null ? null : Path.Combine(profileDirectory, "settings.json");
        history = new TransferHistory(profileDirectory is null ? null : Path.Combine(profileDirectory, "history.json"));
        clipboardHistory = new ClipboardHistory(profileDirectory);
        this.preferences = preferences;
        DeskStyle.Animations = preferences.Animations;
        DeskStyle.ApplyTheme(preferences.Theme);
        live.UpdateDesktop(preferences);
        live.Changed += ScheduleUiRefresh;
        live.HistoryChanged += clip =>
        {
            if (clip) clipboardHistory.Reload();
            else history.Reload();
            ScheduleUiRefresh();
        };

        trayConnected = DeskStyle.CreateStatusTrayIcon(productIcon, Color.FromArgb(61, 214, 181));
        trayBusy = DeskStyle.CreateStatusTrayIcon(productIcon, Color.FromArgb(245, 180, 97));
        trayLocked = DeskStyle.CreateStatusTrayIcon(productIcon, Color.FromArgb(242, 116, 116));

        Text = "LanDesk";
        Icon = windowIconBig;
        AutoScaleMode = AutoScaleMode.None;
        DoubleBuffered = true;
        Font = DeskStyle.Body;
        BackColor = DeskStyle.Background;
        ForeColor = DeskStyle.Text;
        var primaryArea = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1920, 1080);
        MinimumSize = new Size(
            Math.Min(DeskStyle.S(980), Math.Max(760, primaryArea.Width - 60)),
            Math.Min(DeskStyle.S(660), Math.Max(560, primaryArea.Height - 60)));
        RestoreWindowBounds();

        BuildLayout();
        toast = new TransferToast(DismissToast);

        var menu = new ContextMenuStrip { ShowImageMargin = false, ShowCheckMargin = true };
        menu.Opening += (_, _) => TrayTheme.Apply(menu);
        menu.Items.Add(trayStatusItem);
        menu.Items.Add(new ToolStripSeparator());
        var openItem = new ToolStripMenuItem("打开 LanDesk", null, (_, _) => ShowPage(pageIndex)) { Font = DeskStyle.BodyStrong };
        menu.Items.Add(openItem);
        trayConnectItem.Click += async (_, _) =>
        {
            if (session is not null) await DisconnectAsync();
            else await ConnectAsync(requireElevated: false);
        };
        menu.Items.Add(trayConnectItem);
        menu.Items.Add("刷新本机连接", null, async (_, _) => await RefreshLocalConnectionsAsync());
        menu.Items.Add(new ToolStripSeparator());
        trayLockItem.Click += async (_, _) => await ToggleLockLocalAsync();
        trayPauseItem.Click += (_, _) => TogglePauseClipboard();
        menu.Items.Add(trayLockItem);
        menu.Items.Add(trayPauseItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("打开保存目录", null, (_, _) => OpenInboxFolder());
        menu.Items.Add("打开传输中心", null, (_, _) => ShowPage(1));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("退出 LanDesk", null, async (_, _) => await QuitAsync());

        tray = new NotifyIcon { Icon = productIcon, Text = "LanDesk · 未连接", ContextMenuStrip = menu, Visible = true };
        tray.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) ShowPage(pageIndex); };

        DeskStyle.ThemeChanged += OnThemeChanged;
        live.LockConfirmed += OnLockConfirmed;
        live.TopologyChanged += OnLiveTopologyChanged;
        live.PeerEndpointLearned += OnPeerEndpointLearned;
        live.PeerNameLearned += OnPeerNameLearned;
        live.ClipboardLimitAlert += OnClipboardLimitAlert;

        clipboardHistory.Changed += () =>
        {
            if (!IsDisposed && IsHandleCreated)
            {
                try { BeginInvoke(() => { lastClipSignature = -1; if (Visible && pageIndex == 1 && transferSubTabIndex == 1) RefreshClipboardHistoryList(); }); }
                catch (InvalidOperationException) { }
            }
        };
        timer.Tick += (_, _) => RefreshStatus();
        timer.Start();
        RefreshStatus();
        DeskStyle.Caption(this);

        if (autoStartLaunch && preferences.StartMinimized)
        {
            WindowState = FormWindowState.Minimized;
            ShowInTaskbar = false;
            Shown += (_, _) => { Hide(); ShowInTaskbar = true; };
        }
        if (restartInput) Shown += async (_, _) => await ConnectAsync(false, "uac");
        else if (preferences.AutoConnect && KnownDeviceKeys().Length > 0)
        {
            Shown += async (_, _) =>
            {
                if (session is null && KnownDeviceKeys().Length > 0)
                    await ConnectAsync(requireElevated: false);
            };
        }
    }

    /// <summary>Coalesces high-frequency background notifications so low-spec UI loops never freeze.</summary>
    private void ScheduleUiRefresh()
    {
        if (IsDisposed || !IsHandleCreated) return;
        if (Interlocked.Exchange(ref refreshQueued, 1) != 0) return;
        try
        {
            BeginInvoke(() =>
            {
                Interlocked.Exchange(ref refreshQueued, 0);
                if (!IsDisposed) RefreshStatus();
            });
        }
        catch (InvalidOperationException)
        {
            Interlocked.Exchange(ref refreshQueued, 0);
        }
    }

    private void OnLiveTopologyChanged(DeviceTopology next)
    {
        if (IsDisposed || !IsHandleCreated) return;
        try
        {
            BeginInvoke(() =>
            {
                if (IsDisposed) return;
                SavePreferencesQuietly(preferences.WithTopology(next));
                UpdateScreenVisual();
            });
        }
        catch (InvalidOperationException) { }
    }

    private void OnPeerEndpointLearned(string pin, string endpoint)
    {
        if (IsDisposed || !IsHandleCreated) return;
        try
        {
            BeginInvoke(() =>
            {
                if (IsDisposed) return;
                if (preferences.PeerEndpoints?.GetValueOrDefault(pin) != endpoint &&
                    preferences.DirectEndpoints?.GetValueOrDefault(pin) != endpoint)
                    SavePreferencesQuietly(preferences.WithPeerEndpoint(pin, endpoint));
                // Sync the displayed local adapter when a peer actively connects over Direct Ethernet / Wired LAN!
                var sep = endpoint.LastIndexOf(':');
                if (sep > 0 && IPAddress.TryParse(endpoint[..sep], out var remoteIp) &&
                    ConnectionRuntime.FindBestBindingForTarget(remoteIp) is { } activeBinding &&
                    (activeBinding.IsDirectEthernet || activeBinding.IsWiredEthernet))
                {
                    var current = hostAddressSelect.GetSelected<LocalBinding>();
                    if (current is null || !current.Address.Equals(activeBinding.Address))
                        RefreshAddresses(preferred: activeBinding);
                }
            });
        }
        catch (InvalidOperationException) { }
    }

    private void OnPeerNameLearned(string pin, string remoteName)
    {
        if (IsDisposed || !IsHandleCreated) return;
        try
        {
            BeginInvoke(() =>
            {
                if (IsDisposed) return;
                RememberPeerName(pin, remoteName);
            });
        }
        catch (InvalidOperationException) { }
    }

    private void OnClipboardLimitAlert(string peerPin, byte kind, long actual, long limit)
    {
        var peerName = preferences.GetPeerDisplayName(peerPin);
        if (kind == 1)
        {
            live.PublishClipboardNotice(
                "对端复制的文本超出同步上限",
                $"来自 {peerName} 的文本约 {FileReceipt.FormatSize(actual)}，超过 {FileReceipt.FormatSize(limit)} 上限，请改用「传输中心」发送。",
                isWarning: true);
        }
        else if (kind == 2)
        {
            live.PublishClipboardNotice(
                "对端复制的文件数量超出上限",
                $"来自 {peerName} 的复制批次包含 {actual} 个文件，超过剪贴板 {limit} 个上限，请通过「传输中心」直接拖放发送。",
                isWarning: true);
        }
    }

    private void RestoreWindowBounds()
    {
        var workArea = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1920, 1080);
        var targetW = Math.Min(DeskStyle.S(1180), (int)(workArea.Width * 0.86));
        var targetH = Math.Min(DeskStyle.S(780), (int)(workArea.Height * 0.86));
        var minReuseW = Math.Min(DeskStyle.S(1060), targetW);
        var minReuseH = Math.Min(DeskStyle.S(700), targetH);

        if (preferences is { WindowWidth: { } w, WindowHeight: { } h } && w >= minReuseW && h >= minReuseH)
        {
            ClientSize = new Size(Math.Min(w, workArea.Width - 40), Math.Min(h, workArea.Height - 40));
            if (preferences is { WindowX: { } x, WindowY: { } y })
            {
                var pt = new Point(x, y);
                if (Screen.AllScreens.Any(s => s.WorkingArea.Contains(new Point(pt.X + 80, pt.Y + 40))))
                {
                    StartPosition = FormStartPosition.Manual;
                    Location = pt;
                    return;
                }
            }
        }
        else
        {
            ClientSize = new Size(targetW, targetH);
        }
        StartPosition = FormStartPosition.CenterScreen;
    }

    private void OnThemeChanged()
    {
        if (IsDisposed) return;
        ApplyThemeTree(this);
        privilegeBadge.ForeColor = DeskStyle.Text;
        toast.ApplyTheme();
        DeskStyle.Caption(this);
        Invalidate(true);
    }

    private async Task ToggleLockLocalAsync()
    {
        var desired = !lockLocal;
        lockLocalButton.Enabled = false;

        await live.ApplyLiveConfigAsync(preferences, desired);
        if (!IsDisposed) lockLocalButton.Enabled = true;
    }

    private void OnLockConfirmed(bool confirmed, bool ok)
    {
        void Apply()
        {
            if (IsDisposed) return;
            lockLocal = confirmed;
            lockLocalButton.Enabled = true;
            RefreshSyncButtons();
            tray.Icon = lockLocal ? trayLocked
                : state.Phase == ConnectionPhase.Connected ? trayConnected
                : state.Phase is ConnectionPhase.Reconnecting or ConnectionPhase.Waiting or ConnectionPhase.Pairing ? trayBusy
                : productIcon;
            if (!ok)
                connectionBanner.ShowBanner(BannerKind.Warning, "未能向本机输入代理确认锁定状态，请重试。");
            UpdateScreenVisual();
        }
        if (IsHandleCreated && InvokeRequired) BeginInvoke(Apply);
        else Apply();
    }

    private void RefreshSyncButtons()
    {
        void Update(DeskButton button, bool on, bool enabled)
        {
            var style = on ? ButtonVariant.SyncOn : ButtonVariant.SyncOff;
            button.AccessibleDescription = on ? "同步中" : enabled ? "未连接或对端未启用" : "已关闭";
            if (button.Variant == style) return;
            button.Variant = style;
            button.Invalidate();
        }
        var online = state.Phase == ConnectionPhase.Connected;
        Update(lockLocalButton, online && !lockLocal && live.LocalNeighborMask != 0, !lockLocal);
        Update(pauseClipboardButton, online && live.ClipboardReady, !live.Paused);
        trayLockItem.Checked = !lockLocal;
        trayPauseItem.Checked = !live.Paused;
    }

    private async void TogglePauseClipboard()
    {
        await live.SetPausedAsync(!live.Paused);
        RefreshSyncButtons();
        SyncTransferQuickControls();
        RefreshStatus();
    }

    internal void RestoreWindow() => ShowPage(pageIndex);

    private void CancelSending()
    {
        if (live.Sending is { } sending && TransferPresentation.Active(sending))
        {
            _ = live.SendAsync(new(CoreOp.CancelSend, Id: sending.Batch));
        }
    }

    private void TogglePauseSending()
    {
        if (live.Sending is not { } sending || !TransferPresentation.Active(sending)) return;
        _ = live.SendAsync(new(CoreOp.PauseSend, Flag: !live.SendPaused, Id: sending.Batch));
        RefreshStatus();
    }

    private void DecideFileCopy(bool send)
    {
        if (confirmationOnPage is not { } pending) return;
        pending.Decide(send, out var wasExpired);
        _ = live.SendAsync(new(CoreOp.Confirm, Flag: send && !wasExpired, Id: pending.RequestId));
        if (wasExpired)
            live.Notice = "大文件发送确认已超过 12 秒，请重新复制后再发送。";
        RefreshStatus();
    }

    private async Task CopyReceiptAsync()
    {
        if (observedReceipt?.ViewData is not { } receipt) return;
        var copied = await live.SendAsync(new(CoreOp.CopyReceipt, Id: receipt.Id, Stamp: ClipboardFiles.Current.Sequence));
        live.Notice = copied ? "已复制收件，可直接粘贴。" : "收件已变化或剪贴板被占用，请重试。";
        RefreshStatus();
    }

    private async Task CopyPathsToClipboardAsync(string[] paths)
    {
        var stamp = ClipboardFiles.Current;
        try
        {
            var copied = await Task.Run(() =>
                paths.Length > 0 && paths.All(p => File.Exists(p) || Directory.Exists(p)) &&
                ClipboardFiles.TryPublish(paths, stamp));
            live.Notice = copied
                ? "已加入剪贴板，可在资源管理器按 Ctrl+V 粘贴。"
                : "未改写剪贴板（文件可能已移动或剪贴板刚发生变化），请直接打开目录。";
        }
        catch (IOException error) { live.Notice = error.Message; }
        RefreshStatus();
    }

    private void DismissToast()
    {
        if (live.Confirmation is { Decision: 0 } pending)
        {
            DecideFileCopy(false);
            RefreshStatus();
            return;
        }
        dismissedSend = live.Sending?.Batch;
        dismissedReceive = live.Receiving?.Batch;
        receiptUntil = 0;
        clipNoticeUntil = 0;
        toast.Hide();
    }

    private void OpenInboxFolder()
    {
        var path = live.Inbox;
        try
        {
            Directory.CreateDirectory(path);
            OpenFolder(path);
        }
        catch (Exception error) { live.Notice = "无法打开保存目录：" + error.Message; RefreshStatus(); }
    }

    private void BrowseAndSelectInbox()
    {
        using var dlg = new FolderBrowserDialog
        {
            Description = "选择文件保存目录（本地 NTFS 卷）",
            UseDescriptionForTitle = true,
            ShowNewFolderButton = true
        };
        var current = preferences.Inbox ?? DesktopPreferences.DefaultInbox;
        if (Directory.Exists(current)) dlg.SelectedPath = current;
        if (dlg.ShowDialog(this) == DialogResult.OK)
        {
            var selected = dlg.SelectedPath;
            try
            {
                PortableData.CheckInbox(selected);
                PortableData.VerifyWritable(selected);
            }
            catch (Exception error) when (PortableData.StorageError(error))
            {
                if (MessageBox.Show(this, $"所选目录不可用：{error.Message}\n\n是否改用默认收件目录？\n{PortableData.Inbox}\n取消将保留当前设置。",
                    "LanDesk", MessageBoxButtons.OKCancel, MessageBoxIcon.Information) != DialogResult.OK) return;
                selected = PortableData.Inbox;
            }
            SaveSettingsImmediate(preferences with { Inbox = selected }, validateInbox: true);
            ReloadSettingControls();
        }
    }

    private async void QueueManualFiles(string[] paths)
    {
        if (!live.Connected)
        {
            live.Notice = "请先与对端设备建立互联后再发送文件。";
            RefreshStatus();
            return;
        }
        if (await live.QueueFilesAsync(paths))
        {
            live.Notice = null;
            ShowPage(1);
            ShowTransferSubTab(0);
        }
        else
        {
            live.Notice ??= "发送队列已满或所选内容为空，请稍后重试。";
            RefreshStatus();
        }
    }

    private async Task OpenPairingWizardAsync()
    {
        var binding = hostAddressSelect.GetSelected<LocalBinding>();
        if (binding is null)
        {
            RefreshAddresses();
            binding = hostAddressSelect.GetSelected<LocalBinding>();
        }

        // Automatically start mesh listener in background if not yet running, so pairing works in 1 click!
        if (session is null)
        {
            _ = ConnectAsync(requireElevated: false);
            var deadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 12;
            while (live.LocalPinHex is null && session is not null && Stopwatch.GetTimestamp() < deadline)
                await Task.Delay(80);
            if (live.LocalPinHex is null)
            {
                SetConnectionError("未能启动设备互联网络，请确认权限或端口未被占用后再添加设备。");
                return;
            }
        }

        using var wizard = new PairingDialog(live, binding?.Address, preferences.Port, preferences.EnableLanDiscovery);
        wizard.ShowDialog(this);
        RefreshTrustedDevices(force: true);
        UpdateScreenVisual();
    }

    private async Task ConnectAsync(bool requireElevated, string? overridePermissionMode = null)
    {
        if (session is not null) return;

        var binding = hostAddressSelect.GetSelected<LocalBinding>();
        try
        {
            var proposed = preferences with
            {
                Address = binding?.Address.ToString() ?? preferences.Address,
                InterfaceAlias = binding?.Interface ?? preferences.InterfaceAlias
            };
            preferences = proposed.Save(settingsPath);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            SetConnectionError("无法启动设备互联：" + error.Message);
            return;
        }

        var effectivePermMode = overridePermissionMode ?? (preferences.AlwaysElevate ? "uac" : "standard");
        var request = new MeshRequest(
            preferences.Port,
            preferences.EffectiveDisplayName,
            effectivePermMode,
            requireElevated,
            preferences.ToInputConfig(lockLocal, neighborMask: 0),
            preferences.ToTopology());

        live.UpdateDesktop(preferences);
        observedReceipt = live.LastReceipt;
        observedClipNotice = live.LastClipboardNotice;
        shownReceipt = null;
        shownClipNotice = null;
        receiptUntil = clipNoticeUntil = 0;

        var run = new CancellationTokenSource();
        session = run;
        SetConnectionControls();
        state = new(ConnectionPhase.Authorizing, "正在启动本机输入代理…");
        work = Task.Run(async () =>
        {
            await clipboardHistory.FlushAsync().ConfigureAwait(false);
            await live.RunAsync(request, next =>
            {
                state = next;
                ScheduleUiRefresh();
            }, run.Token).ConfigureAwait(false);
        });
        RefreshStatus();
        try
        {
            await work;
            state = new(ConnectionPhase.Idle, "未连接");
        }
        catch (OperationCanceledException) when (run.IsCancellationRequested)
        {
            state = new(ConnectionPhase.Idle, "已停止互联");
        }
        catch (Win32Exception error) when (error.NativeErrorCode == 1223)
        {
            state = new(ConnectionPhase.Failed, "管理员授权已取消。");
        }
        catch (Exception error)
        {
            state = new(ConnectionPhase.Failed, error.GetBaseException().Message);
        }
        finally
        {
            copyReceiptButton.Enabled = false;
            run.Dispose();
            session = null;
            work = null;
            if (!IsDisposed)
            {
                RefreshTrustedDevices();
                SetConnectionControls();
                UpdateScreenVisual();
                RefreshStatus();
            }
        }
    }

    private void RememberPeerName(string pin, string remoteName)
    {
        if (preferences.PeerAliases is not null && preferences.PeerAliases.ContainsKey(pin)) return;
        SavePreferencesQuietly(preferences.WithPeerAlias(pin, remoteName));
        RefreshTrustedDevices();
        UpdateScreenVisual();
    }

    private async Task RestartElevatedAsync()
    {
        if (live.QueuedBatchCount > 0 || TransferPresentation.Active(live.Receiving))
        {
            connectionBanner.ShowBanner(BannerKind.Warning, "请先完成传输，避免重启中断队列。");
            return;
        }
        if (Environment.ProcessPath is not { } exe) return;
        try
        {
            using var next = Process.Start(new ProcessStartInfo(exe)
            {
                UseShellExecute = false,
                Arguments = $"--restart-input {Environment.ProcessId}"
            });
            if (next is not null) await QuitAsync();
        }
        catch (Win32Exception) { connectionBanner.ShowBanner(BannerKind.Warning, "无法重启，请稍后重试。"); }
    }

    private async Task RefreshLocalConnectionsAsync()
    {
        if (session is null)
        {
            await ConnectAsync(requireElevated: false);
            return;
        }
        refreshConnButton.Enabled = false;
        refreshConnButton.Text = "正在刷新…";
        try
        {
            await live.RefreshLocalConnectionsAsync();
            await Task.Delay(500);
        }
        finally
        {
            if (!IsDisposed)
            {
                refreshConnButton.Text = "刷新连接";
                refreshConnButton.Enabled = true;
            }
        }
    }

    private async Task DisconnectAsync()
    {
        if (session is not { } active) return;
        disconnectButton.Enabled = false;
        var stopped = work;
        await active.CancelAsync();
        if (stopped is not null)
        {
            try { await stopped; }
            catch (Exception) { }
        }
    }

    private void SetConnectionError(string text)
    {
        state = new(ConnectionPhase.Failed, text);
        RefreshStatus();
    }

    private void SavePreferencesQuietly(DesktopPreferences next, bool validateInbox = false)
    {
        preferences = next;
        live.UpdateDesktop(preferences);
        if (validateInbox)
        {
            try { preferences = next.Save(settingsPath, validateInbox: true); live.UpdateDesktop(preferences); }
            catch { }
            return;
        }
        // Offload disk fsync to background so low-spec UI message pumps NEVER freeze!
        lock (prefsSaveGate) pendingPrefsSave = next;
        if (Interlocked.Exchange(ref prefsSaveRunning, 1) == 0)
        {
            _ = Task.Run(DrainBackgroundPrefsSaves);
        }
    }

    private void DrainBackgroundPrefsSaves()
    {
        try
        {
            while (true)
            {
                DesktopPreferences? batch;
                lock (prefsSaveGate)
                {
                    batch = pendingPrefsSave;
                    pendingPrefsSave = null;
                    if (batch is null)
                    {
                        Interlocked.Exchange(ref prefsSaveRunning, 0);
                        return;
                    }
                }
                try { batch.Save(settingsPath, validateInbox: false); }
                catch { }
            }
        }
        catch
        {
            Interlocked.Exchange(ref prefsSaveRunning, 0);
        }
    }

    private void SaveSettingsImmediate(DesktopPreferences next, bool validateInbox = false, bool applyInputLive = false)
    {
        if (suppressingSettingEvents) return;
        try
        {
            preferences = next.Save(settingsPath, validateInbox: validateInbox);
            live.UpdateDesktop(preferences);
            if (settingsPath is null) DesktopPreferences.ApplyAutoStart(preferences.StartWithWindows);
            DeskStyle.Animations = preferences.Animations;
            DeskStyle.ApplyTheme(preferences.Theme);
            if (applyInputLive) _ = live.ApplyLiveConfigAsync(preferences);
            savedBannerUntil = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 2;
            settingsSavedLabel.ForeColor = DeskStyle.Accent;
            settingsSavedLabel.Text = "✓ 已自动保存";
            SyncTransferQuickControls();
            UpdateScreenVisual();
            RefreshStatus();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            savedBannerUntil = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 5;
            settingsSavedLabel.ForeColor = DeskStyle.Danger;
            settingsSavedLabel.Text = error.Message;
            live.Notice = error.Message;
        }
    }

    private async Task FixFirewallForCurrentInterfaceAsync()
    {
        var binding = hostAddressSelect.GetSelected<LocalBinding>();
        var alias = binding?.Interface ?? preferences.InterfaceAlias;
        var (ok, msg) = await FirewallHelper.AllowInterfaceAsync(alias, preferences.Port, preferences.EnableLanDiscovery);
        connectionBanner.ShowBanner(ok ? BannerKind.Success : BannerKind.Warning, msg);
        RefreshFirewallIndicator();
    }

    private void RefreshFirewallIndicator()
    {
        if (settingsPath is not null) return;
        var binding = hostAddressSelect.GetSelected<LocalBinding>();
        var alias = binding?.Interface ?? preferences.InterfaceAlias;
        var port = preferences.Port;
        var discovery = preferences.EnableLanDiscovery;
        var gen = Interlocked.Increment(ref firewallCheckGen);
        firewallStatusLabel.Text = "正在检测防火墙状态…";
        firewallStatusLabel.ForeColor = DeskStyle.Muted;
        _ = Task.Run(() => FirewallHelper.Inspect(alias, port, discovery)).ContinueWith(t =>
        {
            if (t.IsFaulted || IsDisposed || !IsHandleCreated || Volatile.Read(ref firewallCheckGen) != gen) return;
            try
            {
                var status = t.Result;
                BeginInvoke(() =>
                {
                    if (IsDisposed || Volatile.Read(ref firewallCheckGen) != gen) return;
                    firewallStatusLabel.Text = status.Summary;
                    firewallStatusLabel.ForeColor = status.TcpAllowed && (!discovery || status.DiscoveryAllowed)
                        ? DeskStyle.Accent : DeskStyle.Warning;
                });
            }
            catch (InvalidOperationException) { }
        }, TaskScheduler.Default);
    }

    private async Task CopyClipboardHistoryItemAsync(ClipboardHistoryItem item)
    {
        var stamp = ClipboardFiles.Current;
        try
        {
            bool copied;
            if (item.Kind == ClipboardHistoryKind.Text && !string.IsNullOrEmpty(item.FullText))
            {
                copied = await Task.Run(() => ClipboardFiles.TryPublishText(item.FullText, stamp));
            }
            else if (item.Kind == ClipboardHistoryKind.Image)
            {
                var png = await Task.Run(() => clipboardHistory.ReadImageBytes(item));
                copied = png is not null && await Task.Run(() => ClipboardFiles.TryPublishImage(png, stamp));
            }
            else copied = false;

            if (copied)
            {
                recentlyCopiedClipId = item.Id;
                recentlyCopiedUntil = Stopwatch.GetTimestamp() + (long)(Stopwatch.Frequency * 1.8);
                live.Notice = "已复制到剪贴板，可直接 Ctrl+V 粘贴。";
                lastClipSignature = -1;
                if (Visible && pageIndex == 1 && transferSubTabIndex == 1) RefreshClipboardHistoryList();
            }
            else
            {
                live.Notice = "复制失败：缓存内容可能已被清理或剪贴板正忙。";
            }
        }
        catch (IOException error) { live.Notice = error.Message; }
        RefreshStatus();
    }

    private bool CheckFullscreenDndNonBlocking()
    {
        if (!preferences.FullscreenDnd) return false;
        var now = Stopwatch.GetTimestamp();
        if (now - lastDndCheckTick > Stopwatch.Frequency * 2 && Interlocked.Exchange(ref dndProbeBusy, 1) == 0)
        {
            lastDndCheckTick = now;
            _ = Task.Run(() =>
            {
                try { cachedFullscreenDnd = TransferToast.IsFullscreenBusy(); }
                finally { Interlocked.Exchange(ref dndProbeBusy, 0); }
            });
        }
        return cachedFullscreenDnd;
    }

    private void RefreshStatus()
    {
        var now = Stopwatch.GetTimestamp();
        if (recentlyCopiedClipId is not null && now >= recentlyCopiedUntil)
        {
            recentlyCopiedClipId = null;
            lastClipSignature = -1;
            if (Visible && pageIndex == 1 && transferSubTabIndex == 1) RefreshClipboardHistoryList();
        }

        var next = state;
        var scalarSig = HashCode.Combine(next.Phase, next.Text, next.ConnectedCount, next.TrustedCount, next.PrivilegeMode, next.PrivilegeNotice, lockLocal);
        if (scalarSig != lastScalarStateSig)
        {
            lastScalarStateSig = scalarSig;
            var phaseText = next.Phase switch
            {
                ConnectionPhase.Connected => next.ConnectedCount > 1 ? $"● 已互联 ({next.ConnectedCount})" : "● 已互联",
                ConnectionPhase.Failed => "● 需要处理",
                ConnectionPhase.Idle => "○ 未启动",
                ConnectionPhase.Reconnecting => "● 重连中",
                ConnectionPhase.Pairing => "● 配对中",
                ConnectionPhase.Waiting => "● 等待互联",
                _ => "● 准备中"
            };

            var elevated = next.PrivilegeMode == InputPrivilegeMode.ElevatedUac;
            privilegeBadge.Text = elevated ? "以管理员身份运行" : "以用户身份运行";
            privilegeBadge.ForeColor = DeskStyle.Text;
            alwaysElevate.Enabled = elevated;
            restartElevated.Enabled = !elevated && next.Phase != ConnectionPhase.Authorizing;
            if (next.Phase == ConnectionPhase.Failed)
            {
                var showFw = next.Text.Contains("超时") || next.Text.Contains("防火墙");
                connectionBanner.ShowBanner(BannerKind.Danger, next.Text,
                    showFw ? "放行防火墙" : "重试互联",
                    showFw ? () => _ = FixFirewallForCurrentInterfaceAsync()
                           : () => _ = ConnectAsync(false));
            }
            else
            {
                connectionBanner.Clear();
            }

            // Tray icon & tooltip
            var cleanPhase = phaseText.TrimStart('●', '○', ' ');
            var trustedCount = Math.Max(next.TrustedCount, KnownDeviceKeys().Length);
            tray.Text = Truncate($"LanDesk · {cleanPhase}", 63);
            trayStatusItem.Text = next.ConnectedCount > 0
                ? $"{cleanPhase} · {next.ConnectedCount}/{trustedCount} 台在线"
                : cleanPhase;
            trayConnectItem.Text = session is not null ? "停止互联" : "连接";
            tray.Icon = lockLocal ? trayLocked
                : next.Phase == ConnectionPhase.Connected ? trayConnected
                : next.Phase is ConnectionPhase.Reconnecting or ConnectionPhase.Waiting or ConnectionPhase.Pairing ? trayBusy
                : productIcon;
        }

        RefreshSyncButtons();
        // Only update device page controls when visible (both ScreenGridVisual & RefreshTrustedDevices are value-dirty-checked!)
        if (Visible && pageIndex == 0)
        {
            UpdateScreenVisual();
            RefreshTrustedDevices();
        }

        // Settings auto-save banner expiry
        if (savedBannerUntil > 0 && now >= savedBannerUntil)
        {
            savedBannerUntil = 0;
            settingsSavedLabel.Text = "";
        }

        var sending = live.Sending;
        var receiving = live.Receiving;
        var activeSend = TransferPresentation.Active(sending);
        var activeReceive = TransferPresentation.Active(receiving);
        var activeCount = (activeSend ? 1 : 0) + (activeReceive ? 1 : 0);
        if (navigation.Length > 1 && navigation[1].BadgeCount != activeCount)
        {
            navigation[1].BadgeCount = activeCount;
            navigation[1].Invalidate();
        }

        confirmationOnPage = live.Connected && live.Confirmation is { Decision: 0, Expired: false } pending ? pending : null;
        if (confirmationOnPage is not null) confirmationOnPage.MarkShown();

        if (Visible && pageIndex == 1)
        {
            UpdateTransferPage(sending, receiving, activeSend, activeReceive);
        }

        // Use one non-activating surface for progress, receipts and clipboard notices.
        if (live.LastReceipt is { } receipt && !ReferenceEquals(receipt, observedReceipt))
        {
            observedReceipt = receipt;
            copyReceiptButton.Enabled = receipt.CanCopy;
            if (preferences.ShouldNotify(NoticeKind.File))
            {
                shownReceipt = receipt;
                receiptUntil = now + Stopwatch.Frequency * preferences.NotificationSeconds;
            }
        }

        if (live.LastClipboardNotice is { } clipNote && !ReferenceEquals(clipNote, observedClipNotice))
        {
            observedClipNotice = clipNote;
            if (preferences.ShouldNotify(clipNote.Kind))
            {
                shownClipNotice = clipNote;
                clipNoticeUntil = now + Stopwatch.Frequency * (clipNote.IsWarning ? Math.Max(5, preferences.NotificationSeconds) : preferences.NotificationSeconds);
            }
        }

        // Sender NEVER shows toast during clipboard sync! Only manual Transfer Center sends or large-file confirmation show on sender.
        var hasReceiptToast = preferences.ShouldNotify(NoticeKind.File) && shownReceipt is not null && now < receiptUntil;
        var hasClipToast = shownClipNotice is not null && preferences.ShouldNotify(shownClipNotice.Kind) && now < clipNoticeUntil;
        var wantSendProgress = preferences.ProgressNotifications && activeSend && sending!.IsManual && sending.Batch != dismissedSend;
        var wantRecvProgress = preferences.ProgressNotifications && activeReceive && receiving!.Batch != dismissedReceive;

        if (toast.IsHovered)
        {
            if (receiptUntil > 0 && now < receiptUntil) receiptUntil = Math.Max(receiptUntil, now + Stopwatch.Frequency * 2);
            if (clipNoticeUntil > 0 && now < clipNoticeUntil) clipNoticeUntil = Math.Max(clipNoticeUntil, now + Stopwatch.Frequency * 2);
        }

        var wantsAnyToast = confirmationOnPage is not null || hasReceiptToast || hasClipToast || wantSendProgress || wantRecvProgress;
        var dnd = wantsAnyToast && CheckFullscreenDndNonBlocking();

        var notifySend = !dnd && wantSendProgress ? sending : null;
        var notifyReceive = !dnd && wantRecvProgress ? receiving : null;

        toast.Compact = preferences.CompactNotifications;
        if (confirmationOnPage is { } confirmation && !dnd)
        {
            toast.ShowConfirmation(confirmation, notifySend, notifyReceive,
                () => DecideFileCopy(true), () => DecideFileCopy(false));
        }
        else if (!dnd && hasClipToast && shownClipNotice is { } cNote)
        {
            toast.ShowClipboardNotice(cNote.Title, cNote.Detail, cNote.IsWarning, () =>
            {
                ShowPage(1);
                ShowTransferSubTab(1);
            });
        }
        else if (!dnd && hasReceiptToast && shownReceipt is { } completed)
        {
            toast.ShowReceipt(completed, preferences.ShowFileNames, notifySend, notifyReceive,
                OpenInboxFolder, () => _ = CopyReceiptAsync(), () => ShowPage(1));
        }
        else if (notifySend is not null || notifyReceive is not null)
        {
            toast.ShowProgress(notifySend, notifyReceive, preferences.ShowFileNames,
                () => ShowPage(1), CancelSending);
        }
        else if (toast.Visible)
        {
            toast.Hide();
        }

        var interval = activeSend || activeReceive || toast.Visible || confirmationOnPage is not null ? 250 : 750;
        if (timer.Interval != interval) timer.Interval = interval;

        if (expiry?.IsCompleted == true) expiry = null;
        if (expiry is null && ClipboardFiles.ExpiryDue(preferences.ClipboardMinutes))
        {
            var minutes = preferences.ClipboardMinutes;
            expiry = Task.Run(() => ClipboardFiles.Expire(minutes));
        }
    }

    private void SaveWindowBounds()
    {
        if (WindowState != FormWindowState.Normal) return;
        SavePreferencesQuietly(preferences with
        {
            WindowX = Location.X,
            WindowY = Location.Y,
            WindowWidth = ClientSize.Width,
            WindowHeight = ClientSize.Height
        });
    }

    private async Task QuitAsync()
    {
        if (quitting) return;
        quitting = true;
        SaveWindowBounds();
        await DisconnectAsync();
        await clipboardHistory.FlushAsync();
        Close();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        SaveWindowBounds();
        if (!quitting && e.CloseReason == CloseReason.UserClosing && preferences.CloseToTray)
        {
            e.Cancel = true;
            Hide();
            if (!closeHintShown)
            {
                closeHintShown = true;
                tray.ShowBalloonTip(3000, "LanDesk 已最小化到托盘", "键鼠与剪贴板仍在后台工作，右键托盘图标可退出。", ToolTipIcon.None);
            }
        }
        else
        {
            session?.Cancel();
        }
        base.OnFormClosing(e);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        DeskStyle.ThemeChanged -= OnThemeChanged;
        timer.Dispose();
        historyRender.Dispose();
        toolTip.Dispose();
        tray.Visible = false;
        tray.ContextMenuStrip?.Dispose();
        tray.Dispose();
        toast.Dispose();
        trayConnected.Dispose();
        trayBusy.Dispose();
        trayLocked.Dispose();
        productIcon.Dispose();
        windowIconBig.Dispose();
        windowIconSmall.Dispose();
        base.OnFormClosed(e);
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        DeskStyle.ApplyWindowIcons(this, windowIconBig, windowIconSmall);
        DeskStyle.Caption(this);
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        DeskStyle.ApplyWindowIcons(this, windowIconBig, windowIconSmall);
        DeskStyle.Caption(this);
    }

    protected override void WndProc(ref Message message)
    {
        if (message.Msg == 0x001A && preferences?.Theme == "system" && IsHandleCreated)
            BeginInvoke(() => DeskStyle.ApplyTheme("system"));
        base.WndProc(ref message);
    }

    private static string Truncate(string text, int max) => text.Length <= max ? text : text[..(max - 1)] + "…";
}
