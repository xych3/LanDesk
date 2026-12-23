using System.Diagnostics;
using System.Drawing.Drawing2D;

namespace LanDesk;

internal sealed partial class DesktopShell
{
    private readonly BufferedPanel pages = new() { Dock = DockStyle.Fill };
    private readonly Label privilegeBadge = DeskStyle.Label("以用户身份运行", DeskStyle.Body, DeskStyle.Text);
    private readonly Label settingsSavedLabel = DeskStyle.Label("", DeskStyle.Small, DeskStyle.Accent);
    private readonly Label firewallStatusLabel = DeskStyle.Label("", DeskStyle.Small, DeskStyle.Muted);
    private readonly Label transferNoticeLabel = DeskStyle.Label("", DeskStyle.Small, DeskStyle.Muted);

    private readonly DeskBanner connectionBanner = new();
    private readonly DeskButton connectButton = new DeskButton("连接", ButtonVariant.Primary).AutoWidth(114, 38, 30);
    private readonly DeskButton disconnectButton = new DeskButton("断开", ButtonVariant.Danger).AutoWidth(84, 38, 28);
    private readonly DeskButton pairButton = new DeskButton("+ 添加设备", ButtonVariant.Secondary).AutoWidth(134, 38, 30);
    private readonly DeskButton refreshConnButton = new DeskButton("刷新连接", ButtonVariant.Secondary).AutoWidth(106, 34, 24);
    private readonly DeskSelect hostAddressSelect = new(340) { Placeholder = "未找到可用局域网或直连网卡" };
    private readonly DeskButton copyIpButton = new DeskButton("复制", ButtonVariant.Ghost).AutoWidth(68, 38, 22);
    private readonly DeskButton refreshNicButton = new DeskButton("刷新", ButtonVariant.Ghost).AutoWidth(68, 38, 22);
    private readonly DeskButton fixFirewallQuickButton = new DeskButton("放行网卡", ButtonVariant.Secondary).AutoWidth(104, 38, 26);
    private readonly ScreenGridVisual screenGrid = new();
    private readonly BufferedFlowPanel trustedDevicesFlow = new();

    // Transfer Center (File Transfer + Clipboard)
    private DeskSegmented transferTabs = null!;
    private BufferedPanel transferTabHost = null!;
    private Control[] transferTabPanels = [];
    private int transferSubTabIndex;
    private DeskTextBox tcInboxBox = null!;
    private DeskToggle tcClipSyncToggle = null!;
    private DeskSegmented tcSyncTimingSeg = null!;
    private DeskStepper tcThresholdStepper = null!;
    private DeskStepper tcMaxFilesStepper = null!;
    private Panel confirmCard = null!;
    private Label confirmTitle = null!;
    private Label confirmSub = null!;
    private Panel mismatchCard = null!;
    private Label mismatchTitle = null!;
    private Label mismatchSub = null!;
    private TransferRow senderRow = null!;
    private TransferRow receiverRow = null!;
    private readonly DeskButton pauseSendButton = new DeskButton("暂停", ButtonVariant.Secondary).AutoWidth(80, 34, 24);
    private readonly DeskButton cancelSendButton = new DeskButton("取消发送", ButtonVariant.Danger).AutoWidth(108, 34, 24);
    private readonly DeskButton copyReceiptButton = new DeskButton("复制收件", ButtonVariant.Secondary).AutoWidth(102, 34, 24);
    private readonly BufferedFlowPanel historyFlow = new();

    // Clipboard tab controls
    private DeskSegmented clipFilterSeg = null!;
    private DeskTextBox clipSearchBox = null!;
    private DeskCard pinnedClipCard = null!;
    private readonly BufferedFlowPanel pinnedClipFlow = new();
    private DeskCard recentClipCard = null!;
    private readonly BufferedFlowPanel recentClipFlow = new();

    // Settings sub-pages
    private DeskSegmented settingsTabs = null!;
    private BufferedPanel settingsTabHost = null!;
    private Control[] settingsTabPanels = [];
    private DeskTextBox displayNameBox = null!;
    private DeskTextBox inboxBox = null!;
    private DeskSegmented settingsSyncTimingSeg = null!;
    private DeskStepper autoThresholdStepper = null!;
    private DeskStepper settingsMaxFilesStepper = null!;
    private DeskStepper expiryStepper = null!;
    private DeskStepper cornerDeadzoneStepper = null!;
    private DeskStepper sensitivityStepper = null!;
    private DeskStepper portStepper = null!;
    private DeskStepper idleLimitStepper = null!;
    private DeskStepper inputLimitStepper = null!;
    private DeskStepper maxImageStepper = null!;
    private DeskToggle alwaysElevate = null!;
    private readonly DeskButton restartElevated = new DeskButton("以管理员身份重启应用", ButtonVariant.Secondary).AutoWidth(186, 36, 24);
    private const int HistoryPageSize = 20;
    private int historyLimit = HistoryPageSize;
    private readonly System.Windows.Forms.Timer historyRender = new() { Interval = 16 };
    private int matchingRecent;
    private readonly SemaphoreSlim thumbnailSlots = new(2, 2);
    private DeskSelect edgeDelaySelect = null!;
    private DeskSelect hotkeySelect = null!;

    private Control[] pageControls = [];
    private DeskButton[] navigation = [];
    private int pageIndex;

    private void BuildLayout()
    {
        var grid = new BufferedTablePanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Margin = Padding.Empty };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, DeskStyle.S(256)));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        grid.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        Controls.Add(grid);

        var rail = new BufferedTablePanel
        {
            Dock = DockStyle.Fill,
            BackColor = DeskStyle.Rail,
            Margin = Padding.Empty,
            Padding = DeskStyle.Pad(16, 24, 16, 20),
            RowCount = 8,
            ColumnCount = 1,
            Tag = "rail"
        };
        rail.RowStyles.Add(new RowStyle(SizeType.Absolute, DeskStyle.S(64)));  // Brand
        rail.RowStyles.Add(new RowStyle(SizeType.Absolute, DeskStyle.S(48)));  // Nav 0
        rail.RowStyles.Add(new RowStyle(SizeType.Absolute, DeskStyle.S(48)));  // Nav 1
        rail.RowStyles.Add(new RowStyle(SizeType.Absolute, DeskStyle.S(48)));  // Nav 2
        rail.RowStyles.Add(new RowStyle(SizeType.Percent, 100));               // Spacer
        rail.RowStyles.Add(new RowStyle(SizeType.Absolute, DeskStyle.S(32)));  // Privilege badge
        rail.RowStyles.Add(new RowStyle(SizeType.Absolute, DeskStyle.S(46)));  // Lock local
        rail.RowStyles.Add(new RowStyle(SizeType.Absolute, DeskStyle.S(46)));  // Pause clipboard
        disconnectButton.Enabled = pauseSendButton.Enabled = cancelSendButton.Enabled = copyReceiptButton.Enabled = false;
        grid.Controls.Add(rail, 0, 0);

        var brand = new BufferedFlowPanel { Dock = DockStyle.Fill, WrapContents = false, Margin = Padding.Empty, BackColor = DeskStyle.Rail, Tag = "rail" };
        var iconPx = DeskStyle.S(34);
        var mark = new Label
        {
            Image = new Bitmap(productIcon.ToBitmap(), new Size(iconPx, iconPx)),
            Width = iconPx + DeskStyle.S(4),
            Height = iconPx + DeskStyle.S(4),
            Margin = DeskStyle.Pad(4, 4, 8, 0),
            BackColor = Color.Transparent
        };
        mark.Disposed += (_, _) => mark.Image?.Dispose();
        var brandTitle = DeskStyle.Label("LanDesk", DeskStyle.Brand);
        brandTitle.Margin = DeskStyle.Pad(0, 6, 0, 0);
        brand.Controls.Add(mark);
        brand.Controls.Add(brandTitle);
        rail.Controls.Add(brand, 0, 0);

        navigation =
        [
            new DeskButton("设备与屏幕", ButtonVariant.Nav) { Glyph = "\uE968" },
            new DeskButton("传输中心", ButtonVariant.Nav) { Glyph = "\uE8F1" },
            new DeskButton("设置", ButtonVariant.Nav) { Glyph = "\uE713" }
        ];
        for (var i = 0; i < navigation.Length; i++)
        {
            var idx = i;
            navigation[i].Dock = DockStyle.Fill;
            navigation[i].Margin = DeskStyle.Pad(0, 3, 0, 3);
            navigation[i].Click += (_, _) => ShowPage(idx);
            rail.Controls.Add(navigation[i], 0, i + 1);
        }

        privilegeBadge.AutoSize = false;
        privilegeBadge.Dock = DockStyle.Fill;
        privilegeBadge.TextAlign = ContentAlignment.MiddleCenter;
        privilegeBadge.Margin = Padding.Empty;
        rail.Controls.Add(privilegeBadge, 0, 5);

        lockLocalButton.Dock = DockStyle.Fill;
        lockLocalButton.Margin = DeskStyle.Pad(0, 3, 0, 3);
        lockLocalButton.Click += async (_, _) => await ToggleLockLocalAsync();
        rail.Controls.Add(lockLocalButton, 0, 6);

        pauseClipboardButton.Dock = DockStyle.Fill;
        pauseClipboardButton.Margin = DeskStyle.Pad(0, 3, 0, 3);
        pauseClipboardButton.Click += (_, _) => TogglePauseClipboard();
        rail.Controls.Add(pauseClipboardButton, 0, 7);

        pages.BackColor = DeskStyle.Background;
        pages.Tag = "canvas";
        grid.Controls.Add(pages, 1, 0);

        pageControls = [BuildDevicePage(), BuildTransferPage(), BuildSettingsPage()];
        pages.Controls.AddRange(pageControls);
        ViewPage(0);
    }

    private Control BuildDevicePage()
    {
        var (page, body) = Page("设备与屏幕", "");

        // 1. Peer Mesh Connection Card
        var hero = CreateCard(body, "");
        var topBar = new BufferedTablePanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            ColumnCount = 2,
            BackColor = DeskStyle.Surface,
            Tag = "surface",
            Padding = DeskStyle.Pad(0, 2, 0, 4)
        };
        topBar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        topBar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        var connectionTitle = DeskStyle.Label("设备互联", DeskStyle.Strong);
        connectionTitle.Margin = DeskStyle.Pad(0, 5, 12, 0);
        topBar.Controls.Add(connectionTitle, 0, 0);

        var rightTop = new BufferedFlowPanel { AutoSize = true, WrapContents = false, BackColor = DeskStyle.Surface, Tag = "surface", Margin = Padding.Empty };
        pairButton.Margin = DeskStyle.Pad(0, 0, 10, 0);
        pairButton.Click += async (_, _) => await OpenPairingWizardAsync();
        connectButton.Margin = DeskStyle.Pad(0, 0, 10, 0);
        connectButton.Click += async (_, _) => await ConnectAsync(requireElevated: false);
        disconnectButton.Click += async (_, _) => await DisconnectAsync();
        rightTop.Controls.AddRange([pairButton, connectButton, disconnectButton]);
        topBar.Controls.Add(rightTop, 1, 0);
        AddCardRow(hero, topBar);

        // Network adapter strip (Wi-Fi, Hotspot, Static LAN, Direct Ethernet 169.254.x.x)
        var netStrip = new BufferedFlowPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            WrapContents = true,
            BackColor = DeskStyle.Surface,
            Tag = "surface",
            Padding = DeskStyle.Pad(0, 6, 0, 4)
        };
        var netLabel = DeskStyle.Label("本机地址", DeskStyle.Body, DeskStyle.Muted);
        netLabel.Margin = DeskStyle.Pad(2, 9, 14, 6);
        hostAddressSelect.Margin = DeskStyle.Pad(0, 0, 8, 6);
        hostAddressSelect.SelectedIndexChanged += (_, _) =>
        {
            if (hostAddressSelect.GetSelected<LocalBinding>() is { } b)
            {
                SavePreferencesQuietly(preferences with { Address = b.Address.ToString(), InterfaceAlias = b.Interface });
                RefreshFirewallIndicator();
            }
        };
        copyIpButton.Margin = DeskStyle.Pad(0, 0, 6, 6);
        copyIpButton.Click += (_, _) =>
        {
            var ip = hostAddressSelect.GetSelected<LocalBinding>()?.Address.ToString();
            if (!string.IsNullOrEmpty(ip)) { try { Clipboard.SetText(ip); copyIpButton.Text = "已复制"; } catch { } }
        };
        refreshNicButton.Margin = DeskStyle.Pad(0, 0, 8, 6);
        refreshNicButton.Click += (_, _) => { copyIpButton.Text = "复制"; RefreshAddresses(preferred: null, autoPreferWired: true); };
        fixFirewallQuickButton.Margin = DeskStyle.Pad(0, 0, 0, 6);
        fixFirewallQuickButton.Click += async (_, _) => await FixFirewallForCurrentInterfaceAsync();
        netStrip.Controls.AddRange([netLabel, hostAddressSelect, copyIpButton, refreshNicButton, fixFirewallQuickButton]);
        AddCardRow(hero, netStrip);

        alwaysElevate = new DeskToggle("始终以管理员身份运行", preferences.AlwaysElevate);
        alwaysElevate.CheckedChanged += (_, _) =>
            SaveSettingsImmediate(preferences with { AlwaysElevate = alwaysElevate.Checked });
        restartElevated.Click += async (_, _) => await RestartElevatedAsync();
        AddSettingRow(hero, "始终以管理员身份运行", "连接时申请键鼠授权，取消后以用户身份运行。",
            InlineRow(alwaysElevate, restartElevated));
        toolTip.SetToolTip(restartElevated, "重启后由 Windows 授权输入代理。界面和文件收发保持用户权限。");

        connectionBanner.Dock = DockStyle.Top;
        connectionBanner.Margin = DeskStyle.Pad(0, 6, 0, 2);
        AddCardRow(hero, connectionBanner);

        // 2. Interactive 3x4 Screen Topology Grid (PowerToys-style per-device status colors + local refresh button!)
        var layoutCard = CreateCard(body, "");
        var layoutHeader = new BufferedTablePanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            ColumnCount = 2,
            BackColor = DeskStyle.Surface,
            Tag = "surface",
            Padding = DeskStyle.Pad(0, 0, 0, 6)
        };
        layoutHeader.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layoutHeader.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        var layoutTitle = DeskStyle.Label("屏幕排布与连接状态", DeskStyle.Strong);
        layoutTitle.Margin = DeskStyle.Pad(0, 5, 12, 0);
        layoutHeader.Controls.Add(layoutTitle, 0, 0);
        refreshConnButton.Click += async (_, _) => await RefreshLocalConnectionsAsync();
        toolTip.SetToolTip(refreshConnButton, "仅刷新本机与其它设备的连接及跨屏状态，不影响其它设备之间的互联");
        layoutHeader.Controls.Add(refreshConnButton, 1, 0);
        AddCardRow(layoutCard, layoutHeader);

        screenGrid.Dock = DockStyle.Top;
        screenGrid.TopologyEdited += next =>
        {
            SavePreferencesQuietly(preferences.WithTopology(next));
            live.UpdateTopologyFromUi(next, preferences);
            UpdateScreenVisual();
        };
        AddCardRow(layoutCard, screenGrid);

        var hintStrip = new BufferedTablePanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            ColumnCount = 2,
            BackColor = DeskStyle.Surface,
            Tag = "surface",
            Padding = DeskStyle.Pad(0, 4, 0, 0)
        };
        hintStrip.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        hintStrip.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        var hotkeyHint = DeskStyle.Label($"紧急取回：{DesktopPreferences.HotkeyLabel(preferences.RecoveryHotkey)}（始终兼容 Ctrl+Alt+F12）", DeskStyle.Small, DeskStyle.Muted);
        hotkeyHint.Margin = DeskStyle.Pad(2, 8, 12, 0);
        var tuneLink = new DeskButton("调整穿屏手感 →", ButtonVariant.Ghost).AutoWidth(142, 34, 24);
        tuneLink.Click += (_, _) => { ShowPage(2); settingsTabs.SelectedIndex = 2; };
        hintStrip.Controls.Add(hotkeyHint, 0, 0);
        hintStrip.Controls.Add(tuneLink, 1, 0);
        AddCardRow(layoutCard, hintStrip);

        // 3. Paired Peer Devices Card (Up to 12 devices total)
        var peersCard = CreateCard(body, "已配对设备（支持最多 12 台）");
        trustedDevicesFlow.Dock = DockStyle.Top;
        trustedDevicesFlow.AutoSize = true;
        trustedDevicesFlow.FlowDirection = FlowDirection.TopDown;
        trustedDevicesFlow.WrapContents = false;
        trustedDevicesFlow.BackColor = DeskStyle.Surface;
        trustedDevicesFlow.Tag = "surface";
        AddCardRow(peersCard, trustedDevicesFlow);

        body.SizeChanged += (_, _) => RefreshTrustedDeviceWidths();

        RefreshAddresses(autoPreferWired: true);
        RefreshTrustedDevices();
        SetConnectionControls();
        UpdateScreenVisual();
        return page;
    }

    private static DeskSegmented PageTabs(string[] labels) =>
        new(labels, 0, 38, uniformWidth: 130) { AccessibleName = "页面选项卡", Location = new Point(0, DeskStyle.S(4)) };

    private Control BuildTransferPage()
    {
        var page = new BufferedPanel
        {
            Dock = DockStyle.Fill,
            Padding = DeskStyle.Pad(36, 28, 28, 20),
            BackColor = DeskStyle.Background,
            Tag = "canvas"
        };

        // Clean heading WITHOUT subtitle clutter
        var header = new BufferedTablePanel
        {
            Dock = DockStyle.Top,
            Height = DeskStyle.S(54),
            ColumnCount = 2,
            BackColor = DeskStyle.Background,
            Tag = "canvas",
            Padding = DeskStyle.Pad(0, 0, 0, 4)
        };
        header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

        var title = DeskStyle.Label("传输中心", DeskStyle.Heading);
        title.Margin = DeskStyle.Pad(2, 0, 12, 0);
        header.Controls.Add(title, 0, 0);

        transferNoticeLabel.AutoSize = false;
        transferNoticeLabel.AutoEllipsis = true;
        transferNoticeLabel.Dock = DockStyle.Fill;
        transferNoticeLabel.TextAlign = ContentAlignment.MiddleRight;
        transferNoticeLabel.Padding = DeskStyle.Pad(12, 4, 6, 0);
        header.Controls.Add(transferNoticeLabel, 1, 0);

        var tabBar = new BufferedPanel
        {
            Dock = DockStyle.Top,
            Height = DeskStyle.S(54),
            BackColor = DeskStyle.Background,
            Tag = "canvas",
            Padding = DeskStyle.Pad(0, 4, 0, 12)
        };
        transferTabs = PageTabs(["文件传输", "剪贴板"]);
        transferTabs.SelectedIndexChanged += (_, _) => ShowTransferSubTab(transferTabs.SelectedIndex);
        tabBar.Controls.Add(transferTabs);

        transferTabHost = new BufferedPanel { Dock = DockStyle.Fill, BackColor = DeskStyle.Background, Tag = "canvas" };
        transferTabPanels = [BuildFileTransferSubTab(), BuildClipboardHistorySubTab()];
        transferTabHost.Controls.AddRange(transferTabPanels);

        page.Controls.Add(transferTabHost);
        page.Controls.Add(tabBar);
        page.Controls.Add(header);
        ShowTransferSubTab(0);
        return page;
    }

    internal void ShowTransferSubTab(int idx)
    {
        if (transferTabs.SelectedIndex != idx) { transferTabs.SelectedIndex = idx; return; }
        transferSubTabIndex = Math.Clamp(idx, 0, transferTabPanels.Length - 1);
        DeskStyle.SetRedraw(transferTabHost, false);
        transferTabHost.SuspendLayout();
        try
        {
            for (var i = 0; i < transferTabPanels.Length; i++)
                transferTabPanels[i].Visible = i == transferSubTabIndex;
        }
        finally
        {
            transferTabHost.ResumeLayout(true);
            DeskStyle.SetRedraw(transferTabHost, true);
        }
        if (transferSubTabIndex == 1) RefreshClipboardHistoryList();
        else RefreshHistoryList();
    }

    private Control BuildFileTransferSubTab()
    {
        var body = CreateScrollBody();

        // 1. Centered Drag-and-Drop Strip (Unlimited files & folders!)
        var dropStrip = new BufferedPanel
        {
            Height = DeskStyle.S(108),
            Margin = DeskStyle.Pad(0, 0, 0, 16),
            Padding = DeskStyle.Pad(20, 14, 20, 14),
            AllowDrop = true,
            BackColor = DeskStyle.Surface,
            Tag = "dropzone"
        };
        var dragHover = false;
        dropStrip.Paint += (_, e) =>
        {
            e.Graphics.Clear(DeskStyle.Background);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            var r = Rectangle.Inflate(dropStrip.ClientRectangle, -1, -1);
            using var path = DeskStyle.Rounded(r, DeskStyle.S(12));
            using var fill = new SolidBrush(dragHover ? DeskStyle.SuccessBg : DeskStyle.Surface);
            using var pen = new Pen(dragHover ? DeskStyle.Accent : DeskStyle.LineStrong, 1.4f) { DashStyle = DashStyle.Dash };
            e.Graphics.FillPath(fill, path);
            e.Graphics.DrawPath(pen, path);
        };
        dropStrip.DragEnter += (_, e) =>
        {
            if (e.Data?.GetDataPresent(DataFormats.FileDrop) == true)
            {
                e.Effect = DragDropEffects.Copy;
                dragHover = true;
                dropStrip.Invalidate();
            }
        };
        dropStrip.DragLeave += (_, _) => { dragHover = false; dropStrip.Invalidate(); };
        dropStrip.DragDrop += (_, e) =>
        {
            dragHover = false;
            dropStrip.Invalidate();
            if (e.Data?.GetData(DataFormats.FileDrop) is string[] paths && paths.Length > 0)
                QueueManualFiles(paths);
        };

        var dropLayout = new BufferedTablePanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 3,
            RowCount = 2,
            BackColor = DeskStyle.Surface,
            Tag = "surface"
        };
        dropLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        dropLayout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        dropLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        dropLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, DeskStyle.S(34)));
        dropLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        var dropLabel = DeskStyle.Label("将文件或文件夹拖放到此处直接发送", DeskStyle.Body, DeskStyle.Muted);
        dropLabel.AutoSize = false;
        dropLabel.Dock = DockStyle.Fill;
        dropLabel.TextAlign = ContentAlignment.MiddleCenter;
        dropLabel.BackColor = DeskStyle.Surface;
        dropLabel.Tag = "surface";
        dropLayout.Controls.Add(dropLabel, 0, 0);
        dropLayout.SetColumnSpan(dropLabel, 3);

        var dropBtns = new BufferedFlowPanel
        {
            AutoSize = true,
            WrapContents = false,
            BackColor = DeskStyle.Surface,
            Tag = "surface",
            Padding = DeskStyle.Pad(0, 6, 0, 0),
            Margin = Padding.Empty
        };

        void SyncDropBg(bool hover)
        {
            var bg = hover ? DeskStyle.SuccessBg : DeskStyle.Surface;
            dropLayout.BackColor = dropLabel.BackColor = dropBtns.BackColor = bg;
            dropStrip.Invalidate(true);
        }
        dropStrip.DragEnter += (_, e) => { if (e.Data?.GetDataPresent(DataFormats.FileDrop) == true) SyncDropBg(true); };
        dropStrip.DragLeave += (_, _) => SyncDropBg(false);
        dropStrip.DragDrop += (_, _) => SyncDropBg(false);
        var pickFilesBtn = new DeskButton("选择文件", ButtonVariant.Primary).AutoWidth(116, 36, 26);
        pickFilesBtn.Margin = DeskStyle.Pad(0, 0, 10, 0);
        pickFilesBtn.Click += (_, _) =>
        {
            using var dlg = new OpenFileDialog { Multiselect = true, Title = "选择要发送的文件" };
            if (dlg.ShowDialog(this) == DialogResult.OK && dlg.FileNames.Length > 0)
                QueueManualFiles(dlg.FileNames);
        };
        var pickFolderBtn = new DeskButton("选择文件夹", ButtonVariant.Secondary).AutoWidth(122, 36, 26);
        pickFolderBtn.Click += (_, _) =>
        {
            using var dlg = new FolderBrowserDialog { Description = "选择要发送的文件夹（保持完整目录结构）", UseDescriptionForTitle = true };
            if (dlg.ShowDialog(this) == DialogResult.OK && !string.IsNullOrWhiteSpace(dlg.SelectedPath))
                QueueManualFiles([dlg.SelectedPath]);
        };
        dropBtns.Controls.AddRange([pickFilesBtn, pickFolderBtn]);
        dropLayout.Controls.Add(dropBtns, 1, 1);
        dropStrip.Controls.Add(dropLayout);
        body.Controls.Add(dropStrip);

        // 2. Inline Transfer & Clipboard Settings Card right inside Transfer Center!
        var quickCard = CreateCard(body, "保存路径与剪贴板同步设置");

        var pathRow = new BufferedFlowPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            WrapContents = true,
            BackColor = DeskStyle.Surface,
            Tag = "surface",
            Padding = DeskStyle.Pad(0, 2, 0, 6)
        };
        var pathLbl = DeskStyle.Label("保存路径", DeskStyle.Body, DeskStyle.Muted);
        pathLbl.Margin = DeskStyle.Pad(0, 9, 14, 6);
        tcInboxBox = new DeskTextBox(360) { Text = preferences.Inbox ?? DesktopPreferences.DefaultInbox };
        tcInboxBox.Margin = DeskStyle.Pad(0, 0, 8, 6);
        tcInboxBox.ValueCommitted += (_, _) =>
        {
            SaveSettingsImmediate(preferences with { Inbox = tcInboxBox.Text.Trim() }, validateInbox: true);
            ReloadSettingControls();
        };
        var tcOpenBtn = new DeskButton("打开", ButtonVariant.Secondary).AutoWidth(76, 38, 22);
        tcOpenBtn.Margin = DeskStyle.Pad(0, 0, 8, 6);
        tcOpenBtn.Click += (_, _) => OpenInboxFolder();
        var tcBrowseBtn = new DeskButton("更改路径", ButtonVariant.Secondary).AutoWidth(104, 38, 24);
        tcBrowseBtn.Margin = DeskStyle.Pad(0, 0, 0, 6);
        tcBrowseBtn.Click += (_, _) => BrowseAndSelectInbox();
        pathRow.Controls.AddRange([pathLbl, tcInboxBox, tcOpenBtn, tcBrowseBtn]);
        AddCardRow(quickCard, pathRow);

        var syncRow = new BufferedFlowPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            WrapContents = true,
            BackColor = DeskStyle.Surface,
            Tag = "surface",
            Padding = DeskStyle.Pad(0, 2, 0, 6)
        };
        var syncLbl = DeskStyle.Label("剪贴板同步", DeskStyle.Body, DeskStyle.Muted);
        syncLbl.Margin = DeskStyle.Pad(0, 8, 12, 6);
        tcClipSyncToggle = new DeskToggle("开启剪贴板同步", !live.Paused);
        tcClipSyncToggle.Margin = DeskStyle.Pad(0, 4, 18, 6);
        tcClipSyncToggle.CheckedChanged += (_, _) =>
        {
            if (suppressingSettingEvents) return;
            var desiredPaused = !tcClipSyncToggle.Checked;
            if (live.Paused != desiredPaused) TogglePauseClipboard();
        };
        var timingLbl = DeskStyle.Label("同步时机", DeskStyle.Body, DeskStyle.Muted);
        timingLbl.Margin = DeskStyle.Pad(0, 8, 10, 6);
        tcSyncTimingSeg = new DeskSegmented(["穿屏时同步", "复制即同步"], preferences.ClipboardSyncOnCross ? 0 : 1, 36);
        tcSyncTimingSeg.Margin = DeskStyle.Pad(0, 0, 0, 6);
        tcSyncTimingSeg.SelectedIndexChanged += (_, _) =>
        {
            if (suppressingSettingEvents) return;
            SaveSettingsImmediate(preferences with { ClipboardSyncOnCross = tcSyncTimingSeg.SelectedIndex == 0 });
        };
        syncRow.Controls.AddRange([syncLbl, tcClipSyncToggle, timingLbl, tcSyncTimingSeg]);
        AddCardRow(quickCard, syncRow);

        var limitRow = new BufferedFlowPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            WrapContents = true,
            BackColor = DeskStyle.Surface,
            Tag = "surface",
            Padding = DeskStyle.Pad(0, 2, 0, 2)
        };
        var volLbl = DeskStyle.Label("剪贴板单批上限", DeskStyle.Body, DeskStyle.Muted);
        volLbl.Margin = DeskStyle.Pad(0, 9, 10, 6);
        tcThresholdStepper = new DeskStepper(preferences.AutomaticFileMiB, -1, DesktopPreferences.MaximumAutomaticFileMiB, "MiB", 50, 166);
        tcThresholdStepper.Margin = DeskStyle.Pad(0, 0, 18, 6);
        tcThresholdStepper.ValueChanged += (_, _) =>
        {
            if (suppressingSettingEvents) return;
            SaveSettingsImmediate(preferences with { AutomaticFileMiB = tcThresholdStepper.Value });
        };
        var cntLbl = DeskStyle.Label("最多文件数", DeskStyle.Body, DeskStyle.Muted);
        cntLbl.Margin = DeskStyle.Pad(0, 9, 10, 6);
        tcMaxFilesStepper = new DeskStepper(preferences.ClipboardMaxFiles, 1, 100, "个", 10, 146);
        tcMaxFilesStepper.Margin = DeskStyle.Pad(0, 0, 14, 6);
        tcMaxFilesStepper.ValueChanged += (_, _) =>
        {
            if (suppressingSettingEvents) return;
            SaveSettingsImmediate(preferences with { ClipboardMaxFiles = tcMaxFilesStepper.Value });
        };
        var textCapNote = DeskStyle.Label("文本上限 64 MiB · 空文件夹不计入文件数", DeskStyle.Small, DeskStyle.Muted);
        textCapNote.Margin = DeskStyle.Pad(0, 10, 0, 6);
        limitRow.Controls.AddRange([volLbl, tcThresholdStepper, cntLbl, tcMaxFilesStepper, textCapNote]);
        AddCardRow(quickCard, limitRow);

        // 3. Large-file Confirmation Card (hidden when idle)
        confirmCard = new DeskCard
        {
            Margin = DeskStyle.Pad(0, 0, 0, 16),
            Padding = DeskStyle.Pad(22, 16, 22, 16),
            Height = DeskStyle.S(92),
            Visible = false
        };
        var confirmGrid = new BufferedTablePanel { Dock = DockStyle.Fill, ColumnCount = 2, BackColor = DeskStyle.Surface, Tag = "surface" };
        confirmGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        confirmGrid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        var confirmText = new BufferedFlowPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, BackColor = DeskStyle.Surface, Tag = "surface" };
        confirmTitle = DeskStyle.Label("", DeskStyle.BodyStrong, DeskStyle.Warning);
        confirmTitle.Margin = DeskStyle.Pad(0, 0, 0, 4);
        confirmSub = DeskStyle.Label("", DeskStyle.Small, DeskStyle.Muted);
        confirmText.Controls.AddRange([confirmTitle, confirmSub]);
        var confirmBtns = new BufferedFlowPanel { AutoSize = true, WrapContents = false, BackColor = DeskStyle.Surface, Tag = "surface", Padding = DeskStyle.Pad(0, 8, 0, 0) };
        var sendNowBtn = new DeskButton("立即发送", ButtonVariant.Primary).AutoWidth(108, 38, 26);
        sendNowBtn.Margin = DeskStyle.Pad(0, 0, 10, 0);
        sendNowBtn.Click += (_, _) => DecideFileCopy(true);
        var ignoreBtn = new DeskButton("忽略", ButtonVariant.Secondary).AutoWidth(82, 38, 24);
        ignoreBtn.Click += (_, _) => DecideFileCopy(false);
        confirmBtns.Controls.AddRange([sendNowBtn, ignoreBtn]);
        confirmGrid.Controls.Add(confirmText, 0, 0);
        confirmGrid.Controls.Add(confirmBtns, 1, 0);
        confirmCard.Controls.Add(confirmGrid);
        body.Controls.Add(confirmCard);

        // 3b. Peer-mismatch guard card (strict P0 protection)
        mismatchCard = new DeskCard
        {
            Margin = DeskStyle.Pad(0, 0, 0, 16),
            Padding = DeskStyle.Pad(22, 16, 22, 16),
            Height = DeskStyle.S(96),
            Visible = false
        };
        var misGrid = new BufferedTablePanel { Dock = DockStyle.Fill, ColumnCount = 2, BackColor = DeskStyle.Surface, Tag = "surface" };
        misGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        misGrid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        var misText = new BufferedFlowPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, BackColor = DeskStyle.Surface, Tag = "surface" };
        mismatchTitle = DeskStyle.Label("", DeskStyle.BodyStrong, DeskStyle.Warning);
        mismatchTitle.Margin = DeskStyle.Pad(0, 0, 0, 4);
        mismatchSub = DeskStyle.Label("", DeskStyle.Small, DeskStyle.Muted);
        misText.Controls.AddRange([mismatchTitle, mismatchSub]);
        var misBtns = new BufferedFlowPanel { AutoSize = true, WrapContents = false, BackColor = DeskStyle.Surface, Tag = "surface", Padding = DeskStyle.Pad(0, 8, 0, 0) };
        var reassignBtn = new DeskButton("改发给当前设备", ButtonVariant.Primary).AutoWidth(142, 38, 26);
        reassignBtn.Margin = DeskStyle.Pad(0, 0, 10, 0);
        reassignBtn.Click += (_, _) => live.ReassignQueuedToActivePeer();
        var dropMisBtn = new DeskButton("取消原队列", ButtonVariant.Danger).AutoWidth(112, 38, 24);
        dropMisBtn.Click += (_, _) => live.DiscardMismatchedBatches();
        misBtns.Controls.AddRange([reassignBtn, dropMisBtn]);
        misGrid.Controls.Add(misText, 0, 0);
        misGrid.Controls.Add(misBtns, 1, 0);
        mismatchCard.Controls.Add(misGrid);
        body.Controls.Add(mismatchCard);

        // 4. Active Transfers Card
        var activeCard = CreateCard(body, "进行中");
        senderRow = new TransferRow("发送", pauseSendButton, cancelSendButton);
        pauseSendButton.Click += (_, _) => TogglePauseSending();
        cancelSendButton.Click += (_, _) => CancelSending();
        receiverRow = new TransferRow("接收");
        AddCardRow(activeCard, senderRow.Panel);
        AddCardRow(activeCard, receiverRow.Panel);

        // 5. Transfer History Card
        var histCard = CreateCard(body, "文件传输历史（最近 50 条）");
        var histBar = new BufferedTablePanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            ColumnCount = 2,
            BackColor = DeskStyle.Surface,
            Tag = "surface",
            Padding = DeskStyle.Pad(0, 2, 0, 8)
        };
        histBar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        histBar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        var filterSeg = new DeskSegmented(["全部", "接收", "发送", "失败"], 0, 36);
        filterSeg.SelectedIndexChanged += (_, _) => { historyFilterIndex = filterSeg.SelectedIndex; lastHistorySignature = -1; RefreshHistoryList(); };
        histBar.Controls.Add(filterSeg, 0, 0);

        var histActions = new BufferedFlowPanel { AutoSize = true, WrapContents = false, BackColor = DeskStyle.Surface, Tag = "surface" };
        var openInboxBtn = new DeskButton("打开目录", ButtonVariant.Secondary).AutoWidth(100, 36, 24);
        openInboxBtn.Margin = DeskStyle.Pad(0, 0, 8, 0);
        openInboxBtn.Click += (_, _) => OpenInboxFolder();
        copyReceiptButton.Text = "复制收件";
        copyReceiptButton.AutoWidth(100, 36, 24);
        copyReceiptButton.Margin = DeskStyle.Pad(0, 0, 8, 0);
        copyReceiptButton.Click += async (_, _) => await CopyReceiptAsync();
        var clearHistBtn = new DeskButton("清空", ButtonVariant.Ghost).AutoWidth(68, 36, 20);
        clearHistBtn.Click += (_, _) =>
        {
            if (session is not null) _ = live.SendAsync(new(CoreOp.ClearTransfers));
            else history.Clear();
            lastHistorySignature = -1;
            RefreshHistoryList();
        };
        histActions.Controls.AddRange([openInboxBtn, copyReceiptButton, clearHistBtn]);
        histBar.Controls.Add(histActions, 1, 0);
        AddCardRow(histCard, histBar);

        historyFlow.Dock = DockStyle.Top;
        historyFlow.AutoSize = true;
        historyFlow.FlowDirection = FlowDirection.TopDown;
        historyFlow.WrapContents = false;
        historyFlow.BackColor = DeskStyle.Surface;
        historyFlow.Tag = "surface";
        AddCardRow(histCard, historyFlow);

        body.SizeChanged += (_, _) =>
        {
            var w = Math.Max(DeskStyle.S(580), body.ClientSize.Width - DeskStyle.S(26));
            dropStrip.Width = w;
            confirmCard.Width = w;
            mismatchCard.Width = w;
            RefreshHistoryWidths();
        };
        RefreshHistoryList();
        return body;
    }

    private Control BuildClipboardHistorySubTab()
    {
        var body = CreateScrollBody();

        // Top toolbar strip (filter + live search + clear unpinned)
        var toolbarCard = new DeskCard
        {
            Width = Math.Max(DeskStyle.S(580), body.ClientSize.Width - DeskStyle.S(26)),
            Margin = DeskStyle.Pad(0, 0, 0, 16),
            Padding = DeskStyle.Pad(20, 14, 20, 14),
            Height = DeskStyle.S(68)
        };
        var barGrid = new BufferedTablePanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            ColumnCount = 2,
            BackColor = DeskStyle.Surface,
            Tag = "surface"
        };
        barGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        barGrid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        clipFilterSeg = new DeskSegmented(["全部", "已固定", "文本 / 代码", "截图"], 0, 36);
        clipFilterSeg.SelectedIndexChanged += (_, _) =>
        {
            historyLimit = HistoryPageSize;
            clipFilterIndex = clipFilterSeg.SelectedIndex;
            lastClipSignature = -1;
            RefreshClipboardHistoryList();
        };
        barGrid.Controls.Add(clipFilterSeg, 0, 0);

        var rightTools = new BufferedFlowPanel { AutoSize = true, WrapContents = false, BackColor = DeskStyle.Surface, Tag = "surface", Margin = Padding.Empty };
        clipSearchBox = new DeskTextBox(200) { PlaceholderText = "搜索剪贴板…" };
        clipSearchBox.Height = DeskStyle.S(36);
        clipSearchBox.Margin = DeskStyle.Pad(0, 0, 10, 0);
        clipSearchBox.ValueChanged += (_, _) =>
        {
            historyLimit = HistoryPageSize;
            clipSearchQuery = clipSearchBox.Text.Trim();
            lastClipSignature = -1;
            RefreshClipboardHistoryList();
        };
        var clearUnpinnedBtn = new DeskButton("清空未固定", ButtonVariant.Ghost).AutoWidth(104, 36, 24);
        clearUnpinnedBtn.Click += (_, _) =>
        {
            if (session is not null) _ = live.SendAsync(new(CoreOp.ClearClipboard));
            else clipboardHistory.ClearUnpinned();
            lastClipSignature = -1;
            RefreshClipboardHistoryList();
        };
        rightTools.Controls.AddRange([clipSearchBox, clearUnpinnedBtn]);
        barGrid.Controls.Add(rightTools, 1, 0);
        toolbarCard.Controls.Add(barGrid);
        barGrid.SizeChanged += (_, _) =>
        {
            var h = barGrid.Height + toolbarCard.Padding.Vertical;
            if (toolbarCard.Height != h) toolbarCard.Height = h;
        };
        body.Controls.Add(toolbarCard);

        var pinnedForm = CreateCard(body, "已固定", out pinnedClipCard);
        pinnedClipFlow.Dock = DockStyle.Top;
        pinnedClipFlow.AutoSize = true;
        pinnedClipFlow.FlowDirection = FlowDirection.TopDown;
        pinnedClipFlow.WrapContents = false;
        pinnedClipFlow.BackColor = DeskStyle.Surface;
        pinnedClipFlow.Tag = "surface";
        AddCardRow(pinnedForm, pinnedClipFlow);
        pinnedClipCard.Visible = false;

        // Module 2: Recent Synced Items (clean heading, no parenthetical clutter)
        var recentForm = CreateCard(body, "最近同步", out recentClipCard);
        recentClipFlow.Dock = DockStyle.Top;
        recentClipFlow.AutoSize = true;
        recentClipFlow.FlowDirection = FlowDirection.TopDown;
        recentClipFlow.WrapContents = false;
        recentClipFlow.BackColor = DeskStyle.Surface;
        recentClipFlow.Tag = "surface";
        AddCardRow(recentForm, recentClipFlow);

        historyRender.Tick += (_, _) =>
        {
            historyRender.Stop();
            if (body.Visible && !body.IsDisposed) RefreshClipboardHistoryList();
        };
        body.SizeChanged += (_, _) => RefreshClipboardWidths();
        void LoadMore()
        {
            if (body.IsDisposed || !body.Visible || historyRender.Enabled || historyLimit >= matchingRecent ||
                body.DisplayRectangle.Height + body.AutoScrollPosition.Y - body.ClientSize.Height > DeskStyle.S(260)) return;
            historyLimit += HistoryPageSize;
            RefreshClipboardHistoryList();
        }
        body.Scroll += (_, _) => LoadMore();
        body.MouseWheel += (_, _) => { if (body.IsHandleCreated) body.BeginInvoke(LoadMore); };
        return body;
    }

    private Control BuildSettingsPage()
    {
        var page = new BufferedPanel
        {
            Dock = DockStyle.Fill,
            Padding = DeskStyle.Pad(36, 28, 28, 20),
            BackColor = DeskStyle.Background,
            Tag = "canvas"
        };

        var header = new BufferedTablePanel
        {
            Dock = DockStyle.Top,
            Height = DeskStyle.S(54),
            ColumnCount = 2,
            BackColor = DeskStyle.Background,
            Tag = "canvas"
        };
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        var title = DeskStyle.Label("设置", DeskStyle.Heading);
        title.Margin = DeskStyle.Pad(2, 0, 12, 0);
        header.Controls.Add(title, 0, 0);
        settingsSavedLabel.Margin = DeskStyle.Pad(0, 12, 8, 0);
        header.Controls.Add(settingsSavedLabel, 1, 0);

        var tabBar = new BufferedPanel
        {
            Dock = DockStyle.Top,
            Height = DeskStyle.S(54),
            BackColor = DeskStyle.Background,
            Tag = "canvas",
            Padding = DeskStyle.Pad(0, 4, 0, 12)
        };
        settingsTabs = PageTabs(["常规与外观", "剪贴板与文件", "屏幕与通知", "网络与高级"]);
        settingsTabs.SelectedIndexChanged += (_, _) => ShowSettingsTab(settingsTabs.SelectedIndex);
        tabBar.Controls.Add(settingsTabs);

        settingsTabHost = new BufferedPanel { Dock = DockStyle.Fill, BackColor = DeskStyle.Background, Tag = "canvas" };
        settingsTabPanels =
        [
            BuildSettingsTabGeneral(),
            BuildSettingsTabClipboard(),
            BuildSettingsTabScreenAndNotices(),
            BuildSettingsTabNetworkAndAdvanced()
        ];
        settingsTabHost.Controls.AddRange(settingsTabPanels);

        page.Controls.Add(settingsTabHost);
        page.Controls.Add(tabBar);
        page.Controls.Add(header);
        ShowSettingsTab(0);
        return page;
    }

    private void ShowSettingsTab(int idx)
    {
        DeskStyle.SetRedraw(settingsTabHost, false);
        settingsTabHost.SuspendLayout();
        try
        {
            for (var i = 0; i < settingsTabPanels.Length; i++)
                settingsTabPanels[i].Visible = i == idx;
        }
        finally
        {
            settingsTabHost.ResumeLayout(true);
            DeskStyle.SetRedraw(settingsTabHost, true);
        }
        if (idx == 3) RefreshFirewallIndicator();
    }

    private Control BuildSettingsTabGeneral()
    {
        var body = CreateScrollBody();
        var card = CreateCard(body, "常规与外观");

        displayNameBox = new DeskTextBox(300) { Text = preferences.EffectiveDisplayName, MaxLength = 48, PlaceholderText = "用于对端识别的本机名称" };
        displayNameBox.ValueCommitted += (_, _) => SaveSettingsImmediate(preferences with { DisplayName = displayNameBox.Text.Trim() });
        AddSettingRow(card, "本机显示名称", "配对和屏幕排布网格中展示的可读名称。", displayNameBox);

        var themeSeg = new DeskSegmented(["跟随系统", "深色", "浅色"], preferences.Theme switch { "dark" => 1, "light" => 2, _ => 0 }, 36);
        themeSeg.SelectedIndexChanged += (_, _) =>
        {
            var nextTheme = themeSeg.SelectedIndex switch { 1 => "dark", 2 => "light", _ => "system" };
            SaveSettingsImmediate(preferences with { Theme = nextTheme });
        };
        AddSettingRow(card, "外观主题", "支持跟随 Windows 系统深浅色模式。", themeSeg);

        var startWin = new DeskToggle("开机自动启动", preferences.StartWithWindows);
        startWin.CheckedChanged += (_, _) => SaveSettingsImmediate(preferences with { StartWithWindows = startWin.Checked });
        AddSettingRow(card, "开机自动启动", "登录 Windows 后自动启动 LanDesk。", startWin);

        var startMin = new DeskToggle("启动后最小化到托盘", preferences.StartMinimized);
        startMin.CheckedChanged += (_, _) => SaveSettingsImmediate(preferences with { StartMinimized = startMin.Checked });
        AddSettingRow(card, "自启时静默进托盘", "开机自启后不弹出主窗体，后台静默运行。", startMin);

        var autoConn = new DeskToggle("启动后自动互联", preferences.AutoConnect);
        autoConn.CheckedChanged += (_, _) => SaveSettingsImmediate(preferences with { AutoConnect = autoConn.Checked });
        AddSettingRow(card, "启动后自动互联", "已有配对设备时自动监听并重连在线设备。", autoConn);

        var closeSeg = new DeskSegmented(["最小化到托盘", "直接退出"], preferences.CloseToTray ? 0 : 1, 36);
        closeSeg.SelectedIndexChanged += (_, _) => SaveSettingsImmediate(preferences with { CloseToTray = closeSeg.SelectedIndex == 0 });
        AddSettingRow(card, "关闭窗口按钮行为", "决定点击右上角关闭按钮时的操作。", closeSeg);

        var animations = new DeskToggle("界面动效", preferences.Animations);
        animations.CheckedChanged += (_, _) => SaveSettingsImmediate(preferences with { Animations = animations.Checked });
        AddSettingRow(card, "界面动效", "开关和选项卡切换时平滑过渡，遵循系统动画设置。", animations);
        return body;
    }

    private DeskToggle textReminderShortcut = null!;
    private DeskToggle textReminder = null!;
    private DeskToggle completionReminder = null!;
    private bool updatingReminders;

    private void ChangeTextReminder(DeskToggle sender)
    {
        if (updatingReminders || suppressingSettingEvents) return;
        SaveSettingsImmediate(preferences with { NotifyText = sender.Checked });
        SyncReminders();
    }

    private void SyncReminders()
    {
        if (textReminder is null || completionReminder is null || textReminderShortcut is null) return;
        updatingReminders = true;
        try
        {
            textReminderShortcut.Checked = textReminder.Checked = preferences.NotifyText;
            textReminderShortcut.Enabled = textReminder.Enabled = preferences.CompletionNotifications;
            completionReminder.Checked = preferences.CompletionNotifications;
        }
        finally { updatingReminders = false; }
    }

    private Control BuildSettingsTabClipboard()
    {
        var body = CreateScrollBody();
        var clipCard = CreateCard(body, "剪贴板同步策略");

        settingsSyncTimingSeg = new DeskSegmented(["穿屏时同步", "复制即同步"], preferences.ClipboardSyncOnCross ? 0 : 1, 36);
        settingsSyncTimingSeg.SelectedIndexChanged += (_, _) =>
        {
            if (suppressingSettingEvents) return;
            SaveSettingsImmediate(preferences with { ClipboardSyncOnCross = settingsSyncTimingSeg.SelectedIndex == 0 });
        };
        AddSettingRow(clipCard, "剪贴板触发时机", "默认仅当鼠标穿屏到对端时同步，也可切换为复制后立即同步。", settingsSyncTimingSeg);

        var syncText = new DeskToggle("同步纯文本", preferences.SyncText);
        syncText.CheckedChanged += (_, _) => SaveSettingsImmediate(preferences with { SyncText = syncText.Checked });
        AddSettingRow(clipCard, "同步纯文本（支持超长代码/日志）", "短文本毫秒直传，超 4 KiB 自动走加密数据通道（上限 64 MiB，超限时接收端弹窗提醒）。", syncText);

        textReminderShortcut = new DeskToggle("纯文本提醒", preferences.NotifyText);
        textReminderShortcut.CheckedChanged += (_, _) => ChangeTextReminder(textReminderShortcut);
        AddSettingRow(clipCard, "纯文本同步提醒", "仅显示字数。若开关不可用，请在「屏幕与通知」打开接收端同步提醒。", textReminderShortcut);

        var syncImages = new DeskToggle("同步截图与图片", preferences.SyncImages);
        syncImages.CheckedChanged += (_, _) => SaveSettingsImmediate(preferences with { SyncImages = syncImages.Checked });
        AddSettingRow(clipCard, "同步截图与位图图片", "支持 Win+Shift+S 截图与浏览器复制图片跨机粘贴。", syncImages);

        var syncFiles = new DeskToggle("同步资源管理器文件与文件夹", preferences.SyncFiles);
        syncFiles.CheckedChanged += (_, _) => SaveSettingsImmediate(preferences with { SyncFiles = syncFiles.Checked });
        AddSettingRow(clipCard, "同步文件与文件夹", "支持一次复制多文件及嵌套目录（保留空文件夹结构）。", syncFiles);

        autoThresholdStepper = new DeskStepper(preferences.AutomaticFileMiB, -1, DesktopPreferences.MaximumAutomaticFileMiB, "MiB", 50, 168);
        autoThresholdStepper.ValueChanged += (_, _) =>
        {
            if (suppressingSettingEvents) return;
            SaveSettingsImmediate(preferences with { AutomaticFileMiB = autoThresholdStepper.Value });
        };
        var pAsk = PresetPill("询问", 0);
        var p300 = PresetPill("300", 300);
        var pAll = PresetPill("不限", -1);
        AddSettingRow(clipCard, "剪贴板总大小上限阈值", "超过此体积先确认防止误传（默认 300 MiB）；0 始终询问，-1 始终自动。",
            InlineRow(autoThresholdStepper, pAsk, p300, pAll));

        settingsMaxFilesStepper = new DeskStepper(preferences.ClipboardMaxFiles, 1, 100, "个", 10, 168);
        settingsMaxFilesStepper.ValueChanged += (_, _) =>
        {
            if (suppressingSettingEvents) return;
            SaveSettingsImmediate(preferences with { ClipboardMaxFiles = settingsMaxFilesStepper.Value });
        };
        AddSettingRow(clipCard, "剪贴板单批文件数上限", "最多支持同时复制 100 个底层文件（空文件夹不计入）；更多文件请拖入传输中心。", settingsMaxFilesStepper);

        var autoPaste = new DeskToggle("收到文件后自动可粘贴", preferences.PasteReceivedFiles);
        autoPaste.CheckedChanged += (_, _) => SaveSettingsImmediate(preferences with { PasteReceivedFiles = autoPaste.Checked });
        AddSettingRow(clipCard, "收到文件后可直接 Ctrl+V 粘贴", "关闭后文件仍保存到接收目录，但不改写本机剪贴板。", autoPaste);

        expiryStepper = new DeskStepper(preferences.ClipboardMinutes, 0, DesktopPreferences.MaximumClipboardMinutes, "分钟", 5, 168);
        expiryStepper.ValueChanged += (_, _) => SaveSettingsImmediate(preferences with { ClipboardMinutes = expiryStepper.Value });
        AddSettingRow(clipCard, "剪贴板同步项自动清除", "0 为不自动清除；到期仅清理仍由 LanDesk 写入的项目。", expiryStepper);

        var fileCard = CreateCard(body, "文件接收目录");
        inboxBox = new DeskTextBox(262) { Text = preferences.Inbox ?? DesktopPreferences.DefaultInbox };
        inboxBox.ValueCommitted += (_, _) =>
        {
            SaveSettingsImmediate(preferences with { Inbox = inboxBox.Text.Trim() }, validateInbox: true);
            ReloadSettingControls();
        };
        var browseBtn = new DeskButton("更改路径", ButtonVariant.Secondary).AutoWidth(96, 38, 24);
        browseBtn.Click += (_, _) => BrowseAndSelectInbox();
        var openBtn = new DeskButton("打开", ButtonVariant.Ghost).AutoWidth(68, 38, 22);
        openBtn.Click += (_, _) => OpenInboxFolder();
        AddSettingRow(fileCard, "保存路径", "也可直接在「传输中心」顶部快速打开或更改。", InlineRow(inboxBox, browseBtn, openBtn));
        return body;

        DeskButton PresetPill(string label, int val)
        {
            var b = new DeskButton(label, ButtonVariant.Ghost).AutoWidth(60, 36, 18);
            b.Click += (_, _) =>
            {
                autoThresholdStepper.Value = val;
                SaveSettingsImmediate(preferences with { AutomaticFileMiB = val });
            };
            return b;
        }
    }

    private Control BuildSettingsTabScreenAndNotices()
    {
        var body = CreateScrollBody();
        var noticeCard = CreateCard(body, "桌面提醒与免打扰");
        var progNotice = new DeskToggle("显示传输进度提醒", preferences.ProgressNotifications);
        progNotice.CheckedChanged += (_, _) => SaveSettingsImmediate(preferences with { ProgressNotifications = progNotice.Checked });
        AddSettingRow(noticeCard, "实时传输进度提醒", "在右下角同一无焦点卡片中平滑更新进度与速率。", progNotice);

        var compNotice = completionReminder = new DeskToggle("显示接收完成提醒", preferences.CompletionNotifications);
        compNotice.CheckedChanged += (_, _) =>
        {
            if (updatingReminders) return;
            SaveSettingsImmediate(preferences with { CompletionNotifications = compNotice.Checked });
            SyncReminders();
        };
        var duration = new DeskStepper(preferences.NotificationSeconds, 1, 30, "秒", 1, 152);
        duration.ValueChanged += (_, _) => SaveSettingsImmediate(preferences with { NotificationSeconds = duration.Value });
        AddSettingRow(noticeCard, "接收端同步提醒", "设置接收完成后的显示时间。", InlineRow(compNotice, duration));
        var form = new DeskSegmented(["详细卡片", "精简横幅"], preferences.CompactNotifications ? 1 : 0, 36);
        form.SelectedIndexChanged += (_, _) => SaveSettingsImmediate(preferences with { CompactNotifications = form.SelectedIndex == 1 });
        AddSettingRow(noticeCard, "提醒形式", "精简横幅仅保留摘要，不显示操作按钮。", form);
        var text = textReminder = new DeskToggle("纯文本提醒", preferences.NotifyText);
        var image = new DeskToggle("截图提醒", preferences.NotifyImages);
        var files = new DeskToggle("文件提醒", preferences.NotifyFiles);
        text.CheckedChanged += (_, _) => ChangeTextReminder(text);
        image.CheckedChanged += (_, _) => SaveSettingsImmediate(preferences with { NotifyImages = image.Checked });
        files.CheckedChanged += (_, _) => SaveSettingsImmediate(preferences with { NotifyFiles = files.Checked });
        AddSettingRow(noticeCard, "纯文本同步提醒", "仅显示字符数，隐藏文本内容。", text);
        AddSettingRow(noticeCard, "截图与图像", "从剪贴板同步的图片，包括屏幕截图。", image);
        AddSettingRow(noticeCard, "文件与文件夹", "包含单个文件、多选和文件夹的接收完成提醒。", files);
        void UpdateNotificationControls()
        {
            duration.Enabled = form.Enabled = text.Enabled = image.Enabled = files.Enabled = compNotice.Checked;
        }
        compNotice.CheckedChanged += (_, _) => UpdateNotificationControls();
        UpdateNotificationControls();
        SyncReminders();

        var showNames = new DeskToggle("在提醒中显示文件名", preferences.ShowFileNames);
        showNames.CheckedChanged += (_, _) => SaveSettingsImmediate(preferences with { ShowFileNames = showNames.Checked });
        AddSettingRow(noticeCard, "提醒中展示文件名", "关闭时仅显示方向、进度和数量，保护投屏隐私。", showNames);

        var dnd = new DeskToggle("全屏免打扰", preferences.FullscreenDnd);
        dnd.CheckedChanged += (_, _) => SaveSettingsImmediate(preferences with { FullscreenDnd = dnd.Checked });
        AddSettingRow(noticeCard, "全屏视频与 PPT 演示免打扰", "检测到全屏独占应用或演示模式时静默不弹窗。", dnd);

        var screenCard = CreateCard(body, "穿屏手感与防误触");

        edgeDelaySelect = new DeskSelect(300);
        edgeDelaySelect.SetItems(["无延迟 (0 ms)", "轻微阻力 (60 ms)", "中等阻力 (150 ms)", "较强阻力 (250 ms)"],
            preferences.EdgeDelayMs switch { 0 => 0, <= 90 => 1, <= 200 => 2, _ => 3 });
        edgeDelaySelect.SelectedIndexChanged += (_, _) =>
        {
            var ms = edgeDelaySelect.SelectedIndex switch { 0 => 0, 1 => 60, 2 => 150, _ => 250 };
            SaveSettingsImmediate(preferences with { EdgeDelayMs = ms }, applyInputLive: true);
        };
        AddSettingRow(screenCard, "边缘穿屏防误触延迟", "光标轻贴穿屏边停留片刻再跨越，避免拖动滚动条时误穿。", edgeDelaySelect);

        cornerDeadzoneStepper = new DeskStepper(preferences.CornerDeadzoneDip, 0, 160, "DIP", 8, 168);
        cornerDeadzoneStepper.ValueChanged += (_, _) => SaveSettingsImmediate(preferences with { CornerDeadzoneDip = cornerDeadzoneStepper.Value }, applyInputLive: true);
        AddSettingRow(screenCard, "屏幕角落避让高度", "按显示器 DPI 自动缩放，避免点击最大化窗口关闭按钮时误穿。", cornerDeadzoneStepper);

        sensitivityStepper = new DeskStepper(preferences.MouseSensitivity, 25, 300, "%", 10, 168);
        sensitivityStepper.ValueChanged += (_, _) => SaveSettingsImmediate(preferences with { MouseSensitivity = sensitivityStepper.Value }, applyInputLive: true);
        AddSettingRow(screenCard, "跨屏鼠标灵敏度", "适配跨分辨率与高 DPI 鼠标手感（100% 为原始速度）。", sensitivityStepper);

        hotkeySelect = new DeskSelect(300);
        hotkeySelect.SetItems(["Ctrl+Alt+F12", "Ctrl+Alt+Home（推荐）", "Ctrl+Alt+End", "Ctrl+Alt+Pause"], preferences.RecoveryHotkey);
        hotkeySelect.SelectedIndexChanged += (_, _) => SaveSettingsImmediate(preferences with { RecoveryHotkey = hotkeySelect.SelectedIndex }, applyInputLive: true);
        AddSettingRow(screenCard, "紧急取回本机快捷键", "优先选择不依赖笔记本 Fn 键的组合（同时保留 Ctrl+Alt+F12 兜底）。", hotkeySelect);

        return body;
    }

    private Control BuildSettingsTabNetworkAndAdvanced()
    {
        var body = CreateScrollBody();
        var netCard = CreateCard(body, "网络发现与防火墙");

        var discoveryToggle = new DeskToggle("局域网与直连自动发现", preferences.EnableLanDiscovery);
        discoveryToggle.CheckedChanged += (_, _) => SaveSettingsImmediate(preferences with { EnableLanDiscovery = discoveryToggle.Checked });
        AddSettingRow(netCard, "局域网自动发现（可选）", "支持同一局域网、热点及网线直连自动发现与无缝重连。", discoveryToggle);

        portStepper = new DeskStepper(preferences.Port, 1024, 65535, "", 1, 168);
        portStepper.ValueChanged += (_, _) => { SaveSettingsImmediate(preferences with { Port = portStepper.Value }); RefreshFirewallIndicator(); };
        AddSettingRow(netCard, "局域网监听端口（TCP）", "默认 44821，修改后需在下次连接并更新防火墙规则生效。", portStepper);

        var fwFixBtn = new DeskButton("为当前网卡放行", ButtonVariant.Secondary).AutoWidth(156, 38, 28);
        fwFixBtn.Click += async (_, _) => await FixFirewallForCurrentInterfaceAsync();
        firewallStatusLabel.Margin = DeskStyle.Pad(0, 9, 12, 4);
        AddSettingRow(netCard, "Windows 防火墙入站规则", "严格限定 LanDesk 程序、端口与所选网卡本地子网。", InlineRow(firewallStatusLabel, fwFixBtn));

        var perfCard = CreateCard(body, "带宽限流、诊断与重置");
        idleLimitStepper = new DeskStepper(preferences.IdleLimit, 0, 512, "MiB/s", 5, 178);
        idleLimitStepper.ValueChanged += (_, _) => SaveSettingsImmediate(preferences with { IdleLimit = idleLimitStepper.Value });
        AddSettingRow(perfCard, "常规发送限速", "0 表示不限速，仅限制本机向外发送带宽。", idleLimitStepper);

        inputLimitStepper = new DeskStepper(preferences.InputLimit, 1, 128, "MiB/s", 1, 178);
        inputLimitStepper.ValueChanged += (_, _) => SaveSettingsImmediate(preferences with { InputLimit = inputLimitStepper.Value });
        AddSettingRow(perfCard, "键鼠活跃时发送限速", "穿屏和远程键鼠操控期间自动降速以保障跟手度。", inputLimitStepper);

        maxImageStepper = new DeskStepper(preferences.MaxImageMiB, 1, 24, "MiB", 4, 168);
        maxImageStepper.ValueChanged += (_, _) => SaveSettingsImmediate(preferences with { MaxImageMiB = maxImageStepper.Value });
        AddSettingRow(perfCard, "单张截图编码上限", "限制单次 PNG 截图同步大小，防止超大位图阻塞。", maxImageStepper);

        var diagToggle = new DeskToggle("保存本地输入诊断", preferences.SaveDiagnostics);
        diagToggle.CheckedChanged += (_, _) => SaveSettingsImmediate(preferences with { SaveDiagnostics = diagToggle.Checked });
        var openDiagBtn = new DeskButton("打开诊断目录", ButtonVariant.Ghost).AutoWidth(128, 36, 24);
        openDiagBtn.Click += (_, _) =>
        {
            var folder = Identity.DiagnosticsFolder();
            if (Directory.Exists(folder)) OpenFolder(folder);
            else { settingsSavedLabel.ForeColor = DeskStyle.Muted; settingsSavedLabel.Text = "尚无诊断日志目录。"; }
        };
        AddSettingRow(perfCard, "本地输入诊断日志", "记录穿屏与输入延迟指标（4 MiB 有界轮转）。", InlineRow(diagToggle, openDiagBtn));

        var resetBtn = new DeskButton("恢复默认设置", ButtonVariant.Danger).AutoWidth(140, 38, 28);
        resetBtn.Click += (_, _) =>
        {
            if (!DeskDialog.Confirm(this, "恢复默认设置", "将重置界面、剪贴板、手感与网络偏好为默认值，但保留已配对的设备信任列表与排布。", "恢复默认", "取消", danger: true))
                return;
            var fresh = new DesktopPreferences
            {
                PeerAliases = preferences.PeerAliases,
                PeerEndpoints = preferences.PeerEndpoints,
                DirectEndpoints = preferences.DirectEndpoints,
                GridPositions = preferences.GridPositions,
                GridRevision = preferences.GridRevision
            };
            SaveSettingsImmediate(fresh, applyInputLive: true);
            SyncReminders();
            ReloadSettingControls();
        };
        AddSettingRow(perfCard, "重置偏好配置", "不影响已建立信任的配对设备和已接收文件。", resetBtn);
        return body;
    }

    private void SyncTransferQuickControls()
    {
        if (tcInboxBox is null) return;
        suppressingSettingEvents = true;
        try
        {
            var inbox = preferences.Inbox ?? DesktopPreferences.DefaultInbox;
            if (tcInboxBox.Text != inbox) tcInboxBox.Text = inbox;
            if (inboxBox is not null && inboxBox.Text != inbox) inboxBox.Text = inbox;
            tcClipSyncToggle.Checked = !live.Paused;
            var timingIdx = preferences.ClipboardSyncOnCross ? 0 : 1;
            if (tcSyncTimingSeg.SelectedIndex != timingIdx) tcSyncTimingSeg.SelectedIndex = timingIdx;
            if (settingsSyncTimingSeg is not null && settingsSyncTimingSeg.SelectedIndex != timingIdx)
                settingsSyncTimingSeg.SelectedIndex = timingIdx;
            if (tcThresholdStepper.Value != preferences.AutomaticFileMiB) tcThresholdStepper.Value = preferences.AutomaticFileMiB;
            if (autoThresholdStepper is not null && autoThresholdStepper.Value != preferences.AutomaticFileMiB)
                autoThresholdStepper.Value = preferences.AutomaticFileMiB;
            if (tcMaxFilesStepper.Value != preferences.ClipboardMaxFiles) tcMaxFilesStepper.Value = preferences.ClipboardMaxFiles;
            if (settingsMaxFilesStepper is not null && settingsMaxFilesStepper.Value != preferences.ClipboardMaxFiles)
                settingsMaxFilesStepper.Value = preferences.ClipboardMaxFiles;
        }
        finally { suppressingSettingEvents = false; }
    }

    private void ReloadSettingControls()
    {
        suppressingSettingEvents = true;
        try
        {
            displayNameBox.Text = preferences.EffectiveDisplayName;
            var inbox = preferences.Inbox ?? DesktopPreferences.DefaultInbox;
            inboxBox.Text = inbox;
            if (tcInboxBox is not null) tcInboxBox.Text = inbox;
            autoThresholdStepper.Value = preferences.AutomaticFileMiB;
            if (tcThresholdStepper is not null) tcThresholdStepper.Value = preferences.AutomaticFileMiB;
            settingsMaxFilesStepper.Value = preferences.ClipboardMaxFiles;
            if (tcMaxFilesStepper is not null) tcMaxFilesStepper.Value = preferences.ClipboardMaxFiles;
            var timingIdx = preferences.ClipboardSyncOnCross ? 0 : 1;
            settingsSyncTimingSeg.SelectedIndex = timingIdx;
            if (tcSyncTimingSeg is not null) tcSyncTimingSeg.SelectedIndex = timingIdx;
            expiryStepper.Value = preferences.ClipboardMinutes;
            cornerDeadzoneStepper.Value = preferences.CornerDeadzoneDip;
            sensitivityStepper.Value = preferences.MouseSensitivity;
            portStepper.Value = preferences.Port;
            idleLimitStepper.Value = preferences.IdleLimit;
            inputLimitStepper.Value = preferences.InputLimit;
            maxImageStepper.Value = preferences.MaxImageMiB;
        }
        finally { suppressingSettingEvents = false; }
    }

    private void UpdateTransferPage(TransferProgress? sending, TransferProgress? receiving, bool activeSend, bool activeReceive)
    {
        confirmCard.Visible = confirmationOnPage is not null;
        if (confirmationOnPage is { } copy)
        {
            confirmTitle.Text = $"确认发送  ·  {copy.Summary}";
            confirmSub.Text = $"{copy.FilePreview}（超过自动发送阈值，确认后才开始读取与传输）";
        }
        mismatchCard.Visible = live.HasPeerMismatch;
        if (live.HasPeerMismatch && live.PendingTargetPeerPin is { } targetPin)
        {
            var targetName = preferences.GetPeerDisplayName(targetPin);
            mismatchTitle.Text = $"队列文件绑定至其他设备（{targetName}）";
            mismatchSub.Text = "为防错发已暂停发送。可等待原设备重连，或手动确认改发给当前设备。";
        }
        senderRow.Show(sending);
        receiverRow.Show(receiving);
        pauseSendButton.Enabled = activeSend;
        pauseSendButton.Text = live.SendPaused ? "继续" : "暂停";
        cancelSendButton.Enabled = activeSend;

        transferNoticeLabel.Text = live.Connected
            ? live.Notice is { } notice ? $"{live.Status}  ·  {notice}" : live.Status
            : live.Notice ?? "互联在线后即可共享剪贴板与传输文件";
        transferNoticeLabel.ForeColor = live.Notice is not null
            ? (live.Notice.Contains("已复制") || live.Notice.Contains("已加入") ? DeskStyle.Accent : DeskStyle.Warning)
            : DeskStyle.Muted;

        if (transferSubTabIndex == 0) RefreshHistoryList();
        else RefreshClipboardHistoryList();
    }

    private void RefreshHistoryList()
    {
        var items = history.Snapshot();
        var filtered = historyFilterIndex switch
        {
            1 => items.Where(i => !i.Outgoing).ToArray(),
            2 => items.Where(i => i.Outgoing).ToArray(),
            3 => items.Where(i => i.Status.Contains("失败") || i.Status.Contains("取消")).ToArray(),
            _ => items
        };
        var sig = HashCode.Combine(filtered.Length, historyFilterIndex, filtered.Length > 0 ? filtered[0].Id : Guid.Empty);
        if (sig == lastHistorySignature) return;
        lastHistorySignature = sig;

        DeskStyle.SetRedraw(historyFlow, false);
        historyFlow.SuspendLayout();
        try
        {
            ClearAndDisposeChildren(historyFlow);
            if (filtered.Length == 0)
            {
                var empty = DeskStyle.Label("暂无文件传输记录。按 Ctrl+C 复制文件或将文件/文件夹拖入上方即可开始。", DeskStyle.Small, DeskStyle.Muted);
                empty.Margin = DeskStyle.Pad(4, 16, 4, 16);
                historyFlow.Controls.Add(empty);
                return;
            }
            var rowW = ComputeFlowChildWidth(historyFlow);
            foreach (var item in filtered.Take(20))
                historyFlow.Controls.Add(BuildHistoryRow(item, rowW));
        }
        finally
        {
            historyFlow.ResumeLayout(true);
            DeskStyle.SetRedraw(historyFlow, true);
        }
    }

    private void RefreshHistoryWidths()
    {
        var rowW = ComputeFlowChildWidth(historyFlow);
        foreach (Control c in historyFlow.Controls)
            if (c is Panel) c.Width = rowW;
    }

    private Control BuildHistoryRow(TransferHistoryItem item, int width)
    {
        var row = new BufferedPanel
        {
            Size = new Size(width, DeskStyle.S(82)),
            Margin = DeskStyle.Pad(0, 0, 0, 10),
            Padding = DeskStyle.Pad(16, 12, 14, 12),
            BackColor = DeskStyle.Field,
            Tag = "field"
        };
        row.Paint += (_, e) =>
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            var r = Rectangle.Inflate(row.ClientRectangle, -1, -1);
            using var p = DeskStyle.Rounded(r, DeskStyle.S(8));
            using var pen = new Pen(DeskStyle.Line);
            e.Graphics.DrawPath(pen, p);
        };

        var grid = new BufferedTablePanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 3,
            RowCount = 1,
            BackColor = DeskStyle.Field,
            Tag = "field",
            Margin = Padding.Empty
        };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        var dir = DeskStyle.Label(item.Outgoing ? "↑ 发" : "↓ 收", DeskStyle.BodyStrong, item.Outgoing ? DeskStyle.Blue : DeskStyle.Accent);
        dir.Margin = DeskStyle.Pad(0, 16, 14, 0);
        grid.Controls.Add(dir, 0, 0);

        var textCol = new BufferedTablePanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 2,
            BackColor = DeskStyle.Field,
            Tag = "field",
            Margin = Padding.Empty
        };
        textCol.RowStyles.Add(new RowStyle(SizeType.Absolute, DeskStyle.S(30)));
        textCol.RowStyles.Add(new RowStyle(SizeType.Absolute, DeskStyle.S(26)));

        var name = DeskStyle.Label(item.DisplayName, DeskStyle.Body, DeskStyle.Text);
        name.AutoSize = false;
        name.AutoEllipsis = true;
        name.Dock = DockStyle.Fill;
        name.TextAlign = ContentAlignment.MiddleLeft;
        textCol.Controls.Add(name, 0, 0);

        var metaText = $"{FileReceipt.FormatSize(item.Length)}  ·  {item.Timestamp:HH:mm:ss}  ·  {item.Status}" +
            (string.IsNullOrWhiteSpace(item.Detail) ? "" : $"（{item.Detail}）");
        var metaColor = item.Status.Contains("失败") ? DeskStyle.Danger : item.Status.Contains("取消") ? DeskStyle.Warning : DeskStyle.Muted;
        var meta = DeskStyle.Label(metaText, DeskStyle.Small, metaColor);
        meta.AutoSize = false;
        meta.AutoEllipsis = true;
        meta.Dock = DockStyle.Fill;
        meta.TextAlign = ContentAlignment.MiddleLeft;
        textCol.Controls.Add(meta, 0, 1);
        grid.Controls.Add(textCol, 1, 0);

        if (!string.IsNullOrEmpty(item.SavedPath) && (File.Exists(item.SavedPath) || Directory.Exists(item.SavedPath)))
        {
            var actions = new BufferedFlowPanel
            {
                AutoSize = true,
                WrapContents = false,
                BackColor = DeskStyle.Field,
                Tag = "field",
                Padding = DeskStyle.Pad(10, 7, 0, 0)
            };
            if (item.Outgoing && item.Status.Contains("失败"))
            {
                var retryBtn = new DeskButton("重试", ButtonVariant.Secondary).AutoWidth(72, 34, 22);
                retryBtn.Click += (_, _) => QueueManualFiles([item.SavedPath]);
                actions.Controls.Add(retryBtn);
            }
            else
            {
                var copyBtn = new DeskButton("复制", ButtonVariant.Ghost).AutoWidth(66, 34, 20);
                copyBtn.Margin = DeskStyle.Pad(0, 0, 6, 0);
                copyBtn.Click += async (_, _) => await CopyPathsToClipboardAsync([item.SavedPath]);
                var locateBtn = new DeskButton("定位", ButtonVariant.Ghost).AutoWidth(66, 34, 20);
                locateBtn.Click += (_, _) => LocateFile(item.SavedPath);
                actions.Controls.AddRange([copyBtn, locateBtn]);
                row.DoubleClick += (_, _) => OpenFolder(item.SavedPath);
            }
            grid.Controls.Add(actions, 2, 0);
        }

        row.Controls.Add(grid);
        return row;
    }

    internal void RefreshClipboardHistoryList()
    {
        if (pinnedClipFlow is null || recentClipFlow is null) return;
        var sig = HashCode.Combine(clipboardHistory.Version, clipFilterIndex, clipSearchQuery, historyLimit, expandedClipIds.Count, recentlyCopiedClipId);
        if (sig == lastClipSignature) return;
        var all = clipboardHistory.Snapshot();
        var query = clipSearchQuery;
        IEnumerable<ClipboardHistoryItem> filtered = all;
        filtered = clipFilterIndex switch
        {
            1 => filtered.Where(i => i.Pinned),
            2 => filtered.Where(i => i.Kind == ClipboardHistoryKind.Text),
            3 => filtered.Where(i => i.Kind == ClipboardHistoryKind.Image),
            _ => filtered
        };
        if (!string.IsNullOrWhiteSpace(query))
        {
            filtered = filtered.Where(i =>
                i.Preview.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                (i.FullText is not null && i.FullText.Contains(query, StringComparison.OrdinalIgnoreCase)));
        }
        var list = filtered.ToArray();
        historyRender.Stop();
        lastClipSignature = sig;
        var budgetStart = Stopwatch.GetTimestamp();
        var built = 0;
        var needNextFrame = false;

        var pinned = list.Where(i => i.Pinned).ToArray();
        matchingRecent = list.Length - pinned.Length;
        var recent = list.Where(i => !i.Pinned).Take(historyLimit).ToArray();

        DeskStyle.SetRedraw(transferTabHost, false);
        pinnedClipFlow.SuspendLayout();
        recentClipFlow.SuspendLayout();
        var reuse = new Dictionary<Guid, Control>();
        try
        {
            // Preserve cards and thumbnails, including scroll position, when adding another page.
            foreach (var flow in new[] { pinnedClipFlow, recentClipFlow })
                foreach (var existing in flow.Controls.Cast<Control>().ToArray())
                {
                    if (existing.AccessibleDescription is { } tag && Guid.TryParse(tag, out var id) &&
                        list.Any(i => i.Id == id && i.Pinned == (flow == pinnedClipFlow)) &&
                        existing.Name == CardState(id))
                        reuse[id] = existing;
                    else existing.Dispose();
                }

            string CardState(Guid id) => $"clip-{expandedClipIds.Contains(id)}-{recentlyCopiedClipId == id}";
            void Render(BufferedFlowPanel flow, ClipboardHistoryItem[] entries, int width)
            {
                for (var i = 0; i < entries.Length; i++)
                {
                    var item = entries[i];
                    if (!reuse.Remove(item.Id, out var card))
                    {
                        // Yield to paint and input between small batches of Win32 controls.
                        // Reuse all previously materialized cards on the next tick.
                        if (built >= 4 || (built >= 2 && Stopwatch.GetElapsedTime(budgetStart).TotalMilliseconds >= 16))
                        {
                            needNextFrame = true;
                            break;
                        }
                        built++;
                        card = BuildClipboardCard(item, width);
                        card.AccessibleDescription = item.Id.ToString();
                        card.Name = CardState(item.Id);
                        flow.Controls.Add(card);
                    }
                    if (flow.Controls.GetChildIndex(card) != i) flow.Controls.SetChildIndex(card, i);
                }
            }

            var pinnedW = ComputeFlowChildWidth(pinnedClipFlow);
            pinnedClipCard.Visible = pinned.Length > 0;
            Render(pinnedClipFlow, pinned, pinnedW);

            var recentW = ComputeFlowChildWidth(recentClipFlow);
            if (clipFilterIndex == 1)
            {
                recentClipCard.Visible = pinned.Length == 0;
                if (pinned.Length == 0)
                {
                    var emptyPin = DeskStyle.Label("还没有固定的剪贴板项。点击卡片右上角图钉图标即可固定。", DeskStyle.Small, DeskStyle.Muted);
                    emptyPin.Margin = DeskStyle.Pad(4, 16, 4, 16);
                    recentClipFlow.Controls.Add(emptyPin);
                }
            }
            else
            {
                recentClipCard.Visible = true;
                if (recent.Length == 0)
                {
                    var msg = pinned.Length > 0
                        ? "当前筛选下暂无未固定记录。"
                        : string.IsNullOrWhiteSpace(query)
                            ? "暂无剪贴板记录。互联后复制文本或截图将自动归档，点击任意卡片即可直接复制。"
                            : $"未找到包含「{query}」的剪贴板记录。";
                    var empty = DeskStyle.Label(msg, DeskStyle.Small, DeskStyle.Muted);
                    empty.Margin = DeskStyle.Pad(4, 16, 4, 16);
                    recentClipFlow.Controls.Add(empty);
                }
                else
                {
                    Render(recentClipFlow, recent, recentW);
                }
            }
        }
        finally
        {
            if (needNextFrame)
            {
                lastClipSignature = ~sig;
                historyRender.Start();
            }
            else foreach (var unused in reuse.Values) unused.Dispose();
            pinnedClipFlow.ResumeLayout(true);
            recentClipFlow.ResumeLayout(true);
            DeskStyle.SetRedraw(transferTabHost, true);
        }
    }

    private void RefreshClipboardWidths()
    {
        var pw = ComputeFlowChildWidth(pinnedClipFlow);
        foreach (Control c in pinnedClipFlow.Controls)
            if (c is Panel) c.Width = pw;
        var rw = ComputeFlowChildWidth(recentClipFlow);
        foreach (Control c in recentClipFlow.Controls)
            if (c is Panel) c.Width = rw;
    }

    /// <summary>
    /// Minimalist hover-to-copy clipboard card:
    /// - Hovering highlights card + hand cursor; clicking anywhere on card copies immediately (NO "复制"/"重发" buttons!).
    /// - 3 uniform icon-only buttons on EVERY card: Pin (\uE718/\uE840), Expand/Collapse (\uE70D/\uE70E, disabled/greyed when not expandable), Delete (\uE74D).
    /// </summary>
    private Control BuildClipboardCard(ClipboardHistoryItem item, int width)
    {
        var isImage = item.Kind == ClipboardHistoryKind.Image;
        var canExpand = !isImage && !string.IsNullOrEmpty(item.FullText) &&
            (item.FullText.Length > 100 || item.FullText.Contains('\n'));
        var isExpanded = canExpand && expandedClipIds.Contains(item.Id);
        var looksCode = !isImage && (item.Preview.Contains('{') || item.Preview.Contains("=>") || item.Preview.Contains("://") || item.ByteLength > 512);
        var contentFont = looksCode ? DeskStyle.MonoSmall : DeskStyle.Body;

        var expandedTextHeight = 0;
        var needsScrollBox = false;
        if (isExpanded && item.FullText is { } full)
        {
            var measured = TextRenderer.MeasureText(full, contentFont,
                new Size(Math.Max(DeskStyle.S(360), width - DeskStyle.S(48)), int.MaxValue),
                TextFormatFlags.WordBreak | TextFormatFlags.TextBoxControl);
            if (measured.Height > DeskStyle.S(230))
            {
                expandedTextHeight = DeskStyle.S(230);
                needsScrollBox = true;
            }
            else
            {
                expandedTextHeight = Math.Max(DeskStyle.S(76), measured.Height + DeskStyle.S(16));
            }
        }

        var cardHeight = isImage
            ? DeskStyle.S(158)
            : isExpanded
                ? DeskStyle.S(58) + expandedTextHeight
                : (item.Preview.Contains('\n') ? DeskStyle.S(120) : DeskStyle.S(96));

        var card = new BufferedPanel(selectable: true)
        {
            Size = new Size(width, cardHeight),
            Margin = DeskStyle.Pad(0, 0, 0, 10),
            BackColor = DeskStyle.Field, Cursor = Cursors.Hand, Tag = "field",
            TabStop = true, AccessibleName = isImage ? "截图" : "文本"
        };
        card.SuspendLayout();
        bool hover = false;
        Bitmap? thumb = null;
        var kind = isImage ? $"截图 · {item.ImageWidth} × {item.ImageHeight}" : $"文本 · {item.CharCount:N0} 字";
        var meta = $"{kind}  ·  {FileReceipt.FormatSize(item.ByteLength)}  ·  {item.Timestamp:HH:mm:ss}";
        if (!isImage && item.FullText is null) meta += "  ·  仅预览";
        if (recentlyCopiedClipId == item.Id) meta += "  ·  已复制";
        var preview = isExpanded ? item.FullText : item.Preview;
        card.MouseEnter += (_, _) => { hover = true; card.Invalidate(); };
        card.MouseLeave += (_, _) => { hover = false; card.Invalidate(); };
        card.Click += async (_, _) => await CopyClipboardHistoryItemAsync(item);
        card.KeyDown += async (_, e) =>
        {
            if (e.KeyCode == Keys.Enter) { e.Handled = true; await CopyClipboardHistoryItemAsync(item); }
        };
        card.Paint += (_, e) =>
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var rect = Rectangle.Inflate(card.ClientRectangle, -1, -1);
            if (rect.Width <= 0 || rect.Height <= 0) return;
            g.Clear(DeskStyle.Surface);
            using var path = DeskStyle.Rounded(rect, DeskStyle.S(9));
            using var bg = new SolidBrush(hover ? DeskStyle.SurfaceHover : DeskStyle.Field);
            using var border = new Pen(item.Pinned || card.Focused ? DeskStyle.Accent : hover ? DeskStyle.LineStrong : DeskStyle.Line);
            g.FillPath(bg, path);
            g.DrawPath(border, path);
            const TextFormatFlags line = TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter |
                TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix;
            var left = DeskStyle.S(16);
            TextRenderer.DrawText(g, item.Outgoing ? "↑ 已发" : "↓ 已收", DeskStyle.BodyStrong,
                new Rectangle(left, DeskStyle.S(10), DeskStyle.S(54), DeskStyle.S(28)),
                item.Outgoing ? DeskStyle.Blue : DeskStyle.Accent, line);
            TextRenderer.DrawText(g, meta, DeskStyle.Small,
                new Rectangle(DeskStyle.S(72), DeskStyle.S(10), card.Width - DeskStyle.S(206), DeskStyle.S(28)), DeskStyle.Muted, line);
            var area = new Rectangle(left, DeskStyle.S(44), card.Width - 2 * left, card.Height - DeskStyle.S(54));
            if (isImage && thumb is not null)
                g.DrawImageUnscaled(thumb, area.Location);
            else if (!needsScrollBox)
                TextRenderer.DrawText(g, isImage ? "截图预览" : preview, contentFont, area, DeskStyle.Text,
                    TextFormatFlags.NoPrefix | TextFormatFlags.WordBreak | TextFormatFlags.EndEllipsis);
        };

        // A page may contain dozens of cards but only a handful are visible.
        // Keep each row keyboard-focusable. Defer child HWNDs and image decoding
        // until the row is painted or reached through keyboard navigation.
        var prepared = false;
        void Prepare()
        {
            if (prepared || card.IsDisposed) return;
            prepared = true;
            var pinBtn = new DeskIconButton(item.Pinned ? "\uE840" : "\uE718", item.Pinned ? "取消固定" : "固定", 30)
            {
                Active = item.Pinned,
                Margin = DeskStyle.Pad(0, 1, 4, 0)
            };
            toolTip.SetToolTip(pinBtn, item.Pinned ? "取消固定" : "固定");
            pinBtn.Click += (_, _) =>
            {
                if (session is not null)
                {
                    _ = live.SendAsync(new(CoreOp.PinHistory, Id: item.Id));
                    return;
                }
                if (!clipboardHistory.TogglePin(item.Id))
                {
                    live.Notice = "最多可同时固定 20 条剪贴板记录。";
                    RefreshStatus();
                }
            };

            var expandBtn = new DeskIconButton(isExpanded ? "\uE70E" : "\uE70D", isExpanded ? "收起全文" : "展开全文", 30)
            {
                Enabled = canExpand,
                Active = isExpanded,
                Margin = DeskStyle.Pad(0, 1, 4, 0)
            };
            toolTip.SetToolTip(expandBtn, !canExpand ? "当前内容无需展开" : isExpanded ? "收起" : "展开全文");
            expandBtn.Click += (_, _) =>
            {
                if (!canExpand) return;
                if (!expandedClipIds.Add(item.Id)) expandedClipIds.Remove(item.Id);
                lastClipSignature = -1;
                RefreshClipboardHistoryList();
            };

            var delBtn = new DeskIconButton("\uE74D", "删除", 30)
            {
                DangerHover = true,
                Margin = DeskStyle.Pad(0, 1, 0, 0)
            };
            toolTip.SetToolTip(delBtn, "删除");
            delBtn.Click += (_, _) =>
            {
                expandedClipIds.Remove(item.Id);
                if (session is not null) _ = live.SendAsync(new(CoreOp.DeleteHistory, Id: item.Id));
                else clipboardHistory.Delete(item.Id);
            };

            int offset = 0;
            foreach (var button in new[] { delBtn, expandBtn, pinBtn })
            {
                button.Location = new Point(card.ClientSize.Width - DeskStyle.S(46 + offset), DeskStyle.S(10));
                button.Anchor = AnchorStyles.Top | AnchorStyles.Right;
                card.Controls.Add(button);
                offset += 34;
            }

            if (isImage) _ = PrepareThumbnailAsync();
        }

        async Task PrepareThumbnailAsync()
        {
            await thumbnailSlots.WaitAsync();
            try
            {
                if (card.IsDisposed) return;
                var result = await Task.Run(() => LoadThumbnailClone(item));
                if (card.IsDisposed) result?.Dispose();
                else { thumb = result; card.Invalidate(); }
            }
            finally { thumbnailSlots.Release(); }
        }

        card.Disposed += (_, _) => thumb?.Dispose();
        card.GotFocus += (_, _) => Prepare();
        card.Paint += (_, _) => Prepare();
        if (isExpanded && needsScrollBox)
        {
            card.Controls.Add(new TextBox
            {
                Multiline = true, ReadOnly = true, BorderStyle = BorderStyle.None,
                ScrollBars = ScrollBars.Vertical, WordWrap = true, Font = contentFont,
                BackColor = DeskStyle.Field, ForeColor = DeskStyle.Text, Text = item.FullText,
                Location = new Point(DeskStyle.S(16), DeskStyle.S(44)),
                Size = new Size(width - DeskStyle.S(32), cardHeight - DeskStyle.S(54)),
                Anchor = AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Top, Tag = "field"
            });
        }
        card.ResumeLayout();
        return card;
    }

    private Bitmap? LoadThumbnailClone(ClipboardHistoryItem item)
    {
        var bytes = clipboardHistory.ReadImageBytes(item);
        if (bytes is null || bytes.Length == 0) return null;
        try
        {
            ClipboardFiles.ValidatePngDimensions(bytes);
            using var ms = new MemoryStream(bytes, writable: false);
            using var src = Image.FromStream(ms, useEmbeddedColorManagement: false, validateImageData: false);
            var maxW = DeskStyle.S(220);
            var maxH = DeskStyle.S(100);
            var ratio = Math.Min(1.0, Math.Min(maxW / (double)Math.Max(1, src.Width), maxH / (double)Math.Max(1, src.Height)));
            var w = Math.Max(1, (int)Math.Round(src.Width * ratio));
            var h = Math.Max(1, (int)Math.Round(src.Height * ratio));
            var bmp = new Bitmap(w, h);
            using var g = Graphics.FromImage(bmp);
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.DrawImage(src, 0, 0, w, h);
            return bmp;
        }
        catch { return null; }
    }

    private byte[][]? deviceKeys;
    private byte[][] KnownDeviceKeys(bool force = false)
    {
        if (force || deviceKeys is null) deviceKeys = settingsPath is null ? Identity.KnownPeers() : [];
        return deviceKeys;
    }

    private readonly Dictionary<string, Label> linkLabels = new();
    private static string LinkText(PeerRuntimeInfo info) =>
        info.Quality is { } quality ? $"{info.StatusText} · {quality} · {info.Endpoint}" : $"{info.StatusText} · {info.Endpoint}";

    private void RefreshTrustedDevices(bool force = false)
    {
        var known = KnownDeviceKeys(force);
        var runtimePeers = state.Peers;
        var hc = new HashCode();
        hc.Add(known.Length);
        hc.Add(session is not null);
        foreach (var key in known)
        {
            var pin = Convert.ToHexString(key);
            hc.Add(pin);
            hc.Add(preferences.GetPeerDisplayName(pin));
            if (runtimePeers is not null && runtimePeers.TryGetValue(pin, out var rt))
            {
                hc.Add(rt.LinkStatus);
                hc.Add(rt.ActiveFocus);
                hc.Add(rt.Endpoint);
                hc.Add(rt.StatusText);
            }
            else
            {
                hc.Add(preferences.PeerEndpoints?.GetValueOrDefault(pin));
            }
        }
        var sig = hc.ToHashCode();
        if (!force && sig == lastTrustedDevicesSig)
        {
            if (runtimePeers != null)
                foreach (var (pin, label) in linkLabels)
                    if (runtimePeers.TryGetValue(pin, out var item) && item.Connected && !label.IsDisposed)
                        label.Text = LinkText(item);
            return;
        }
        linkLabels.Clear();
        lastTrustedDevicesSig = sig;

        DeskStyle.SetRedraw(trustedDevicesFlow, false);
        trustedDevicesFlow.SuspendLayout();
        try
        {
            ClearAndDisposeChildren(trustedDevicesFlow);
            if (known.Length == 0)
            {
                var empty = DeskStyle.Label("尚未配对任何设备。点击上方「+ 添加设备」完成一次性 8 位码配对，所有设备平等互联。", DeskStyle.Small, DeskStyle.Muted);
                empty.Margin = DeskStyle.Pad(4, 12, 4, 12);
                trustedDevicesFlow.Controls.Add(empty);
                return;
            }
            var rowW = ComputeFlowChildWidth(trustedDevicesFlow);
            foreach (var key in known)
            {
                var pin = Convert.ToHexString(key);
                var alias = preferences.GetPeerDisplayName(pin);
                PeerRuntimeInfo? rt = null;
                runtimePeers?.TryGetValue(pin, out rt);
                var linkStatus = session is null ? PeerLinkStatus.Offline : (rt?.LinkStatus ?? PeerLinkStatus.Offline);
                var borderCol = linkStatus switch
                {
                    PeerLinkStatus.Connected => DeskStyle.Accent,
                    PeerLinkStatus.Connecting or PeerLinkStatus.Reconnecting => DeskStyle.Warning,
                    PeerLinkStatus.Failed => DeskStyle.Danger,
                    _ => DeskStyle.Line
                };
                var dotPrefix = linkStatus switch
                {
                    PeerLinkStatus.Connected => "● ",
                    PeerLinkStatus.Connecting or PeerLinkStatus.Reconnecting => "◐ ",
                    PeerLinkStatus.Failed => "✕ ",
                    _ => "○ "
                };
                var titleCol = linkStatus switch
                {
                    PeerLinkStatus.Connected => DeskStyle.Accent,
                    PeerLinkStatus.Connecting or PeerLinkStatus.Reconnecting => DeskStyle.Warning,
                    PeerLinkStatus.Failed => DeskStyle.Danger,
                    _ => DeskStyle.Text
                };

                var row = new BufferedPanel
                {
                    Size = new Size(rowW, DeskStyle.S(78)),
                    Margin = DeskStyle.Pad(0, 0, 0, 10),
                    Padding = DeskStyle.Pad(16, 12, 14, 12),
                    BackColor = DeskStyle.Field,
                    Tag = "field"
                };
                row.Paint += (_, e) =>
                {
                    e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                    var r = Rectangle.Inflate(row.ClientRectangle, -1, -1);
                    using var p = DeskStyle.Rounded(r, DeskStyle.S(9));
                    using var pen = new Pen(borderCol);
                    e.Graphics.DrawPath(pen, p);
                };

                var grid = new BufferedTablePanel
                {
                    Dock = DockStyle.Fill,
                    ColumnCount = 2,
                    RowCount = 1,
                    BackColor = DeskStyle.Field,
                    Tag = "field",
                    Margin = Padding.Empty
                };
                grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
                grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

                var textCol = new BufferedTablePanel
                {
                    Dock = DockStyle.Fill,
                    ColumnCount = 1,
                    RowCount = 2,
                    BackColor = DeskStyle.Field,
                    Tag = "field",
                    Margin = Padding.Empty
                };
                textCol.RowStyles.Add(new RowStyle(SizeType.Absolute, DeskStyle.S(28)));
                textCol.RowStyles.Add(new RowStyle(SizeType.Absolute, DeskStyle.S(24)));

                var title = DeskStyle.Label(dotPrefix + alias, DeskStyle.BodyStrong, titleCol);
                title.AutoSize = false;
                title.AutoEllipsis = true;
                title.Dock = DockStyle.Fill;
                title.TextAlign = ContentAlignment.MiddleLeft;
                textCol.Controls.Add(title, 0, 0);

                var epText = rt?.Endpoint ?? preferences.PeerEndpoints?.GetValueOrDefault(pin);
                var statusLabel = rt?.StatusText ?? (session is null ? "未启动" : "等待互联");
                var subText = !string.IsNullOrWhiteSpace(epText)
                    ? $"{epText}  ·  {statusLabel}"
                    : statusLabel;
                if (rt?.Connected == true) subText = LinkText(rt);
                var sub = DeskStyle.Label(subText, DeskStyle.MonoSmall, DeskStyle.Muted);
                linkLabels[pin] = sub;
                sub.AutoSize = false;
                sub.AutoEllipsis = true;
                sub.Dock = DockStyle.Fill;
                sub.TextAlign = ContentAlignment.MiddleLeft;
                textCol.Controls.Add(sub, 0, 1);
                grid.Controls.Add(textCol, 0, 0);

                var btns = new BufferedFlowPanel
                {
                    AutoSize = true,
                    WrapContents = false,
                    BackColor = DeskStyle.Field,
                    Tag = "field",
                    Padding = DeskStyle.Pad(8, 6, 0, 0)
                };

                var renameBtn = new DeskButton("重命名", ButtonVariant.Ghost).AutoWidth(78, 34, 20);
                renameBtn.Margin = DeskStyle.Pad(0, 0, 8, 0);
                renameBtn.Click += (_, _) =>
                {
                    var nextName = DeskDialog.PromptText(this, "重命名设备", $"为「{alias}」设置易识别备注名：", alias);
                    if (nextName is not null)
                    {
                        SavePreferencesQuietly(preferences.WithPeerAlias(pin, nextName));
                        RefreshTrustedDevices(force: true);
                        UpdateScreenVisual();
                    }
                };
                btns.Controls.Add(renameBtn);

                var removeBtn = new DeskButton("移除", ButtonVariant.Danger).AutoWidth(70, 34, 22);
                removeBtn.Click += (_, _) => RemoveTrustedPeer(pin, alias);
                btns.Controls.Add(removeBtn);

                grid.Controls.Add(btns, 1, 0);
                row.Controls.Add(grid);
                trustedDevicesFlow.Controls.Add(row);
            }
        }
        finally
        {
            trustedDevicesFlow.ResumeLayout(true);
            DeskStyle.SetRedraw(trustedDevicesFlow, true);
        }
    }

    private void RefreshTrustedDeviceWidths()
    {
        var rowW = ComputeFlowChildWidth(trustedDevicesFlow);
        foreach (Control c in trustedDevicesFlow.Controls)
            if (c is Panel) c.Width = rowW;
    }

    private async void RemoveTrustedPeer(string pin, string alias)
    {
        if (!DeskDialog.Confirm(this, "移除设备信任", $"确定移除「{alias}」？\n移除后再次互联需重新使用 8 位配对码。", "移除信任", "取消", danger: true))
            return;
        try
        {
            if (session is not null)
            {
                if (!await live.ForgetAsync(pin)) throw new IOException("未能移除信任，请重试。");
            }
            else
            {
                using var identity = new Identity();
                identity.ForgetPeer(Convert.FromHexString(pin));
            }
            SavePreferencesQuietly(preferences.WithoutPeer(pin));
            RefreshTrustedDevices(force: true);
            UpdateScreenVisual();
        }
        catch (Exception error) { SetConnectionError(error.Message); }
    }

    private void RefreshAddresses(LocalBinding? preferred = null, bool autoPreferWired = false)
    {
        var bindings = settingsPath is null ? ConnectionRuntime.LocalBindings() : [];
        var selectIdx = -1;
        if (preferred is not null)
        {
            selectIdx = Array.FindIndex(bindings, b => b.Address.Equals(preferred.Address));
            if (selectIdx < 0)
                selectIdx = Array.FindIndex(bindings, b => string.Equals(b.Interface, preferred.Interface, StringComparison.OrdinalIgnoreCase));
        }
        else if (autoPreferWired)
        {
            // Automatically prioritize active Direct Ethernet (169.254.x.x) or Wired Ethernet over stale saved Wi-Fi!
            selectIdx = Array.FindIndex(bindings, b => b.IsDirectEthernet);
            if (selectIdx < 0)
                selectIdx = Array.FindIndex(bindings, b => b.IsWiredEthernet);
        }
        if (selectIdx < 0)
        {
            var prevAddr = preferences.Address;
            var prevAlias = preferences.InterfaceAlias;
            selectIdx = Array.FindIndex(bindings, b => b.Address.ToString() == prevAddr);
            if (selectIdx < 0 && !string.IsNullOrWhiteSpace(prevAlias))
                selectIdx = Array.FindIndex(bindings, b => string.Equals(b.Interface, prevAlias, StringComparison.OrdinalIgnoreCase));
        }
        if (selectIdx < 0 && bindings.Length > 0) selectIdx = 0;
        hostAddressSelect.SetItems(bindings.Cast<object>(), selectIdx);
        if (selectIdx >= 0 && selectIdx < bindings.Length)
        {
            var chosen = bindings[selectIdx];
            if (preferences.Address != chosen.Address.ToString() ||
                !string.Equals(preferences.InterfaceAlias, chosen.Interface, StringComparison.OrdinalIgnoreCase))
            {
                SavePreferencesQuietly(preferences with { Address = chosen.Address.ToString(), InterfaceAlias = chosen.Interface });
            }
        }
        RefreshFirewallIndicator();
    }

    private void UpdateScreenVisual()
    {
        var selfPin = live.LocalPinHex ?? (settingsPath is null ? Identity.TryReadLocalFingerprintHex() : null) ?? "LOCAL-SELF-DEVICE";
        var known = KnownDeviceKeys().Select(Convert.ToHexString).ToArray();
        var baseTopo = live.CurrentTopology ?? preferences.ToTopology();
        var topo = baseTopo.EnsureDevices(selfPin, known);

        var items = new List<GridDeviceItem>(known.Length + 1)
        {
            new(selfPin, preferences.EffectiveDisplayName, IsSelf: true, Status: PeerLinkStatus.Connected, ActiveFocus: false)
        };
        var runtimePeers = state.Peers;
        foreach (var pin in known)
        {
            PeerLinkStatus linkStatus = PeerLinkStatus.Offline;
            var activeFocus = false;
            if (session is not null && runtimePeers is not null && runtimePeers.TryGetValue(pin, out var rt))
            {
                linkStatus = rt.LinkStatus;
                activeFocus = rt.ActiveFocus;
            }
            items.Add(new GridDeviceItem(pin, preferences.GetPeerDisplayName(pin), IsSelf: false, Status: linkStatus, ActiveFocus: activeFocus));
        }
        screenGrid.UpdateState(topo, items, lockLocal);
    }

    private void SetConnectionControls()
    {
        var free = session is null;
        connectButton.Enabled = free;
        disconnectButton.Enabled = !free;
        RefreshTrustedDevices();
    }

    internal void ShowPage(int index)
    {
        ViewPage(index);
        if (!Visible) Show();
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        Activate();
        RefreshStatus();
    }

    internal void ViewPage(int index)
    {
        if (pageIndex == index && pageControls.Length > 0 && pageControls[index].Visible) return;
        pageIndex = index;
        DeskStyle.SetRedraw(pages, false);
        pages.SuspendLayout();
        try
        {
            for (var i = 0; i < pageControls.Length; i++)
            {
                pageControls[i].Visible = i == index;
                navigation[i].Selected = i == index;
                navigation[i].Invalidate();
            }
        }
        finally
        {
            pages.ResumeLayout(true);
            DeskStyle.SetRedraw(pages, true);
        }
        if (index == 0) { UpdateScreenVisual(); RefreshTrustedDevices(); }
        else if (index == 1 && transferSubTabIndex == 1) RefreshClipboardHistoryList();
    }

    private static (BufferedPanel Page, BufferedFlowPanel Body) Page(string name, string subtitle)
    {
        var page = new BufferedPanel
        {
            Dock = DockStyle.Fill,
            Padding = DeskStyle.Pad(36, 28, 28, 20),
            BackColor = DeskStyle.Background,
            Tag = "canvas"
        };
        var body = CreateScrollBody();
        page.Controls.Add(body);
        var title = DeskStyle.Label(name, DeskStyle.Heading);
        title.Margin = DeskStyle.Pad(2, 0, 0, 4);
        body.Controls.Add(title);
        if (!string.IsNullOrWhiteSpace(subtitle))
        {
            var hint = DeskStyle.Label(subtitle, DeskStyle.Small, DeskStyle.Muted);
            hint.Margin = DeskStyle.Pad(3, 0, 0, 18);
            body.Controls.Add(hint);
        }
        return (page, body);
    }

    private static BufferedFlowPanel CreateScrollBody()
    {
        var body = new BufferedFlowPanel
        {
            Dock = DockStyle.Fill,
            AutoScroll = true,
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            BackColor = DeskStyle.Background,
            Padding = DeskStyle.Pad(0, 0, 14, 16),
            Tag = "canvas"
        };
        DeskStyle.NativeTheme(body);
        body.SizeChanged += (_, _) =>
        {
            var w = Math.Max(DeskStyle.S(580), body.ClientSize.Width - DeskStyle.S(26));
            foreach (Control child in body.Controls)
                if (child is DeskCard or Panel) child.Width = w;
        };
        return body;
    }

    private static BufferedTablePanel CreateCard(FlowLayoutPanel body, string heading) =>
        CreateCard(body, heading, out _);

    private static BufferedTablePanel CreateCard(FlowLayoutPanel body, string heading, out DeskCard cardOut)
    {
        var card = new DeskCard
        {
            Width = Math.Max(DeskStyle.S(580), body.ClientSize.Width - DeskStyle.S(26)),
            Height = DeskStyle.S(84),
            Margin = DeskStyle.Pad(0, 0, 0, 16),
            Padding = DeskStyle.Pad(24, 18, 24, 20)
        };
        var form = new BufferedTablePanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = DeskStyle.Surface,
            ColumnCount = 2,
            GrowStyle = TableLayoutPanelGrowStyle.AddRows,
            Tag = "surface"
        };
        form.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 40));
        form.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 60));
        card.Controls.Add(form);
        form.SizeChanged += (_, _) =>
        {
            var h = form.Height + card.Padding.Vertical;
            if (card.Height != h) card.Height = h;
        };
        if (!string.IsNullOrEmpty(heading))
        {
            var hLabel = DeskStyle.Label(heading, DeskStyle.Strong);
            hLabel.Margin = DeskStyle.Pad(0, 0, 0, 12);
            AddCardRow(form, hLabel);
        }
        body.Controls.Add(card);
        cardOut = card;
        return form;
    }

    private static void AddCardRow(TableLayoutPanel form, Control control)
    {
        var row = form.RowCount++;
        form.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        control.Margin = DeskStyle.Pad(0, 2, 0, 8);
        form.Controls.Add(control, 0, row);
        form.SetColumnSpan(control, 2);
    }

    private static void AddSettingRow(TableLayoutPanel card, string label, string detail, Control input)
    {
        var row = card.RowCount++;
        card.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var lhs = new BufferedFlowPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            Margin = DeskStyle.Pad(0, 10, 22, 12),
            BackColor = DeskStyle.Surface,
            Tag = "surface"
        };
        var t = DeskStyle.Label(label, DeskStyle.Body, DeskStyle.Text);
        t.Margin = DeskStyle.Pad(0, 0, 0, 3);
        var d = DeskStyle.Label(detail, DeskStyle.Small, DeskStyle.Muted);
        d.MaximumSize = new Size(DeskStyle.S(380), 0);
        lhs.Controls.Add(t);
        lhs.Controls.Add(d);
        card.Controls.Add(lhs, 0, row);

        var rhs = new BufferedFlowPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            WrapContents = true,
            FlowDirection = FlowDirection.LeftToRight,
            Margin = DeskStyle.Pad(0, 10, 0, 12),
            BackColor = DeskStyle.Surface,
            Tag = "surface"
        };
        rhs.Controls.Add(input);
        card.Controls.Add(rhs, 1, row);
    }

    private static BufferedFlowPanel InlineRow(params Control[] controls)
    {
        var line = new BufferedFlowPanel
        {
            AutoSize = true,
            WrapContents = true,
            Margin = Padding.Empty,
            BackColor = DeskStyle.Surface,
            Tag = "surface"
        };
        foreach (var c in controls)
        {
            c.Margin = DeskStyle.Pad(0, 0, 8, 6);
            line.Controls.Add(c);
        }
        return line;
    }

    private static int ComputeFlowChildWidth(FlowLayoutPanel flow)
    {
        var avail = flow.Parent?.ClientSize.Width ?? DeskStyle.S(760);
        return Math.Max(DeskStyle.S(520), avail - DeskStyle.S(6));
    }

    private static void ClearAndDisposeChildren(Control container)
    {
        var old = new Control[container.Controls.Count];
        container.Controls.CopyTo(old, 0);
        container.Controls.Clear();
        foreach (var c in old) c.Dispose();
    }

    private static void ApplyThemeTree(Control root)
    {
        if (root is Form f) { f.BackColor = DeskStyle.Background; f.ForeColor = DeskStyle.Text; }
        else if (root.Tag is "canvas") root.BackColor = DeskStyle.Background;
        else if (root.Tag is "rail") root.BackColor = DeskStyle.Rail;
        else if (root.Tag is "surface" or "dropzone") root.BackColor = DeskStyle.Surface;
        else if (root.Tag is "field") root.BackColor = DeskStyle.Field;

        if (root is Label lbl && lbl.ForeColor != DeskStyle.Accent && lbl.ForeColor != DeskStyle.Warning && lbl.ForeColor != DeskStyle.Danger && lbl.ForeColor != DeskStyle.Blue)
            lbl.ForeColor = lbl.Font == DeskStyle.Small ? DeskStyle.Muted : DeskStyle.Text;
        else if (root is DeskTextBox tb) tb.SyncTheme();
        else if (root is DeskStepper st) st.SyncTheme();
        if (root is FlowLayoutPanel flp && flp.AutoScroll) DeskStyle.ApplyNativeTheme(flp);
        foreach (Control child in root.Controls) ApplyThemeTree(child);
    }

    private static void OpenFolder(string path) =>
        Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose();

    private static void LocateFile(string filePath) =>
        Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{filePath}\"") { UseShellExecute = true })?.Dispose();

    private sealed class TransferRow
    {
        private readonly Label file = DeskStyle.Label("暂无活跃任务", DeskStyle.Body, DeskStyle.Muted);
        private readonly Label details = DeskStyle.Label("", DeskStyle.MonoSmall, DeskStyle.Muted);
        private readonly DeskProgressBar bar = new() { Dock = DockStyle.Fill };

        internal BufferedTablePanel Panel { get; }

        internal TransferRow(string direction, params Control[] actionButtons)
        {
            Panel = new BufferedTablePanel
            {
                AutoSize = true,
                Dock = DockStyle.Top,
                ColumnCount = 2,
                RowCount = 3,
                BackColor = DeskStyle.Surface,
                Tag = "surface",
                Margin = DeskStyle.Pad(0, 0, 0, 10)
            };
            Panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            Panel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            Panel.RowStyles.Add(new RowStyle(SizeType.Absolute, DeskStyle.S(32)));
            Panel.RowStyles.Add(new RowStyle(SizeType.Absolute, DeskStyle.S(26)));
            Panel.RowStyles.Add(new RowStyle(SizeType.Absolute, DeskStyle.S(14)));

            var titleLine = new BufferedFlowPanel { Dock = DockStyle.Fill, WrapContents = false, BackColor = DeskStyle.Surface, Tag = "surface", Margin = Padding.Empty };
            var dirLbl = DeskStyle.Label(direction, DeskStyle.BodyStrong, direction == "发送" ? DeskStyle.Blue : DeskStyle.Accent);
            dirLbl.Margin = DeskStyle.Pad(0, 3, 12, 0);
            file.Margin = DeskStyle.Pad(0, 3, 0, 0);
            titleLine.Controls.AddRange([dirLbl, file]);
            Panel.Controls.Add(titleLine, 0, 0);

            if (actionButtons.Length > 0)
            {
                var btns = InlineRow(actionButtons);
                btns.WrapContents = false;
                btns.Padding = DeskStyle.Pad(8, 4, 0, 0);
                Panel.Controls.Add(btns, 1, 0);
                Panel.SetRowSpan(btns, 2);
            }

            details.AutoSize = false;
            details.AutoEllipsis = true;
            details.Dock = DockStyle.Fill;
            Panel.Controls.Add(details, 0, 1);

            Panel.Controls.Add(bar, 0, 2);
            Panel.SetColumnSpan(bar, 2);
        }

        internal void Show(TransferProgress? progress)
        {
            if (progress is null)
            {
                file.Text = "暂无活跃任务";
                file.ForeColor = DeskStyle.Muted;
                details.Text = "";
                bar.Set(0, false);
                return;
            }
            file.Text = TransferPresentation.Title(progress, true);
            file.ForeColor = DeskStyle.Text;
            details.Text = TransferPresentation.Caption(progress);
            bar.Set(TransferPresentation.Position(progress), TransferPresentation.Active(progress),
                progress.Stage == TransferStage.Paused ? DeskStyle.Warning
                : progress.Stage is TransferStage.Failed or TransferStage.Cancelled ? DeskStyle.Danger : null);
        }
    }
}
