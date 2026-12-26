using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Net;

namespace LanDesk;

internal static class DeskDialog
{
    internal static bool Confirm(IWin32Window owner, string title, string message, string okText = "确认",
        string cancelText = "取消", bool danger = false)
    {
        using var dlg = CreateBase(title, 460, 212);
        var body = new Label
        {
            Text = message,
            Font = DeskStyle.Body,
            ForeColor = DeskStyle.Muted,
            AutoSize = false
        };
        body.SetBounds(DeskStyle.S(24), DeskStyle.S(58), dlg.ClientSize.Width - DeskStyle.S(48), DeskStyle.S(76));
        dlg.Controls.Add(body);

        var ok = new DeskButton(okText, danger ? ButtonVariant.Danger : ButtonVariant.Primary).AutoWidth(104, 38, 28);
        ok.Location = new Point(dlg.ClientSize.Width - ok.Width - DeskStyle.S(24), dlg.ClientSize.Height - DeskStyle.S(58));
        ok.Click += (_, _) => { dlg.DialogResult = DialogResult.OK; dlg.Close(); };

        var cancel = new DeskButton(cancelText, ButtonVariant.Secondary).AutoWidth(96, 38, 28);
        cancel.Location = new Point(ok.Left - cancel.Width - DeskStyle.S(10), ok.Top);
        cancel.Click += (_, _) => { dlg.DialogResult = DialogResult.Cancel; dlg.Close(); };

        dlg.Controls.Add(cancel);
        dlg.Controls.Add(ok);
        dlg.AcceptButton = ok;
        dlg.CancelButton = cancel;
        return dlg.ShowDialog(owner) == DialogResult.OK;
    }

    internal static string? PromptText(IWin32Window owner, string title, string prompt, string initial, int maxLength = 48)
    {
        using var dlg = CreateBase(title, 460, 228);
        var label = DeskStyle.Label(prompt, DeskStyle.Body, DeskStyle.Muted);
        label.Location = new Point(DeskStyle.S(24), DeskStyle.S(58));
        dlg.Controls.Add(label);

        var box = new DeskTextBox(412) { Text = initial, MaxLength = maxLength };
        box.Location = new Point(DeskStyle.S(24), DeskStyle.S(90));
        dlg.Controls.Add(box);

        var ok = new DeskButton("保存", ButtonVariant.Primary).AutoWidth(104, 38, 28);
        ok.Location = new Point(dlg.ClientSize.Width - ok.Width - DeskStyle.S(24), dlg.ClientSize.Height - DeskStyle.S(58));
        ok.Click += (_, _) => { dlg.DialogResult = DialogResult.OK; dlg.Close(); };

        var cancel = new DeskButton("取消", ButtonVariant.Secondary).AutoWidth(96, 38, 28);
        cancel.Location = new Point(ok.Left - cancel.Width - DeskStyle.S(10), ok.Top);
        cancel.Click += (_, _) => { dlg.DialogResult = DialogResult.Cancel; dlg.Close(); };

        dlg.Controls.Add(cancel);
        dlg.Controls.Add(ok);
        dlg.AcceptButton = ok;
        dlg.CancelButton = cancel;
        dlg.Shown += (_, _) => box.Focus();
        return dlg.ShowDialog(owner) == DialogResult.OK ? box.Text.Trim() : null;
    }

    internal static Form CreateBase(string title, int width, int height)
    {
        var form = new Form
        {
            Text = title,
            FormBorderStyle = FormBorderStyle.FixedDialog,
            MaximizeBox = false,
            MinimizeBox = false,
            ShowInTaskbar = false,
            StartPosition = FormStartPosition.CenterParent,
            AutoScaleMode = AutoScaleMode.None,
            ClientSize = DeskStyle.Sz(width, height),
            BackColor = DeskStyle.Surface,
            ForeColor = DeskStyle.Text,
            Font = DeskStyle.Body
        };
        var heading = DeskStyle.Label(title, DeskStyle.Strong, DeskStyle.Text);
        heading.Location = new Point(DeskStyle.S(24), DeskStyle.S(20));
        form.Controls.Add(heading);
        form.HandleCreated += (_, _) => DeskStyle.Caption(form);
        return form;
    }
}

/// <summary>
/// Symmetric decentralized Pairing Dialog: ANY device can either display an 8-digit code or enter a peer's code.
/// No "主控/副机" hierarchy!
/// </summary>
internal sealed class PairingDialog : Form
{
    private readonly CoreClient live;
    private readonly IPAddress? preferredAddress;
    private readonly int port;
    private readonly bool lanDiscoveryEnabled;
    private readonly System.Windows.Forms.Timer tickTimer = new() { Interval = 250 };

    private readonly DeskSegmented modeSeg;
    private readonly BufferedPanel offerPanel;
    private readonly BufferedPanel joinPanel;
    private readonly Label codeLabel;
    private readonly DeskProgressBar countdownBar;
    private readonly Label offerStatusLabel;
    private readonly DeskTextBox ipBox;
    private readonly DeskTextBox codeBox;
    private readonly BufferedFlowPanel discoveredPanel;
    private readonly DeskButton scanButton;
    private readonly Label joinStatusLabel;
    private readonly DeskButton joinSubmitBtn;

    private CancellationTokenSource? activeCts;
    private Task? activePairTask;
    private int pairGeneration;
    private long offerExpiresTick;

    internal PairingDialog(CoreClient live, IPAddress? preferredAddress, int port, bool lanDiscoveryEnabled)
    {
        this.live = live;
        this.preferredAddress = preferredAddress;
        this.port = port;
        this.lanDiscoveryEnabled = lanDiscoveryEnabled;

        Text = "添加配对设备";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterParent;
        AutoScaleMode = AutoScaleMode.None;
        ClientSize = DeskStyle.Sz(560, 520);
        BackColor = DeskStyle.Surface;
        ForeColor = DeskStyle.Text;
        Font = DeskStyle.Body;

        var pad = DeskStyle.S(26);
        var contentW = ClientSize.Width - pad * 2;

        var title = DeskStyle.Label("添加新设备", DeskStyle.Heading, DeskStyle.Text);
        title.Location = new Point(pad, DeskStyle.S(18));
        Controls.Add(title);

        modeSeg = new DeskSegmented(["显示本机配对码", "输入对方配对码"], 0, 38);
        modeSeg.Location = new Point(pad, DeskStyle.S(68));
        modeSeg.SelectedIndexChanged += (_, _) => SwitchMode(modeSeg.SelectedIndex);
        Controls.Add(modeSeg);

        // Panel 0: Display 8-digit pairing code
        offerPanel = new BufferedPanel { BackColor = DeskStyle.Surface };
        offerPanel.SetBounds(pad, DeskStyle.S(120), contentW, ClientSize.Height - DeskStyle.S(136));

        var offerHint = DeskStyle.Label("在另一台设备打开「添加设备 → 输入对方配对码」，填入下方 8 位数字即可完成双向信任。", DeskStyle.Small, DeskStyle.Muted);
        offerHint.AutoSize = false;
        offerHint.SetBounds(0, 0, contentW, DeskStyle.S(42));
        offerPanel.Controls.Add(offerHint);

        var codeCard = new BufferedPanel { BackColor = DeskStyle.Field };
        codeCard.SetBounds(0, DeskStyle.S(48), contentW, DeskStyle.S(154));
        codeCard.Paint += (_, e) =>
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            var r = Rectangle.Inflate(codeCard.ClientRectangle, -1, -1);
            using var p = DeskStyle.Rounded(r, DeskStyle.S(10));
            using var pen = new Pen(DeskStyle.Line);
            e.Graphics.DrawPath(pen, p);
        };
        codeLabel = DeskStyle.Label("----  ----", DeskStyle.CodeHero, DeskStyle.Accent);
        codeLabel.AutoSize = false;
        codeLabel.TextAlign = ContentAlignment.MiddleCenter;
        codeLabel.SetBounds(DeskStyle.S(12), DeskStyle.S(14), codeCard.Width - DeskStyle.S(24), DeskStyle.S(64));
        codeCard.Controls.Add(codeLabel);

        var addrText = preferredAddress is not null ? $"本机局域网地址：{preferredAddress}:{port}" : $"监听端口：{port}（支持局域网/热点/网线直连）";
        var addrLabel = DeskStyle.Label(addrText, DeskStyle.MonoSmall, DeskStyle.Muted);
        addrLabel.Location = new Point(DeskStyle.S(16), DeskStyle.S(94));
        codeCard.Controls.Add(addrLabel);

        if (preferredAddress is not null)
        {
            var copyIp = new DeskButton("复制 IP", ButtonVariant.Ghost).AutoWidth(82, 32, 22);
            copyIp.Location = new Point(codeCard.Width - copyIp.Width - DeskStyle.S(14), DeskStyle.S(86));
            copyIp.Click += (_, _) =>
            {
                try { Clipboard.SetText(preferredAddress.ToString()); copyIp.Text = "已复制"; }
                catch { }
            };
            codeCard.Controls.Add(copyIp);
        }

        countdownBar = new DeskProgressBar();
        countdownBar.SetBounds(DeskStyle.S(16), DeskStyle.S(130), codeCard.Width - DeskStyle.S(32), DeskStyle.S(7));
        countdownBar.Set(1000, true);
        codeCard.Controls.Add(countdownBar);
        offerPanel.Controls.Add(codeCard);

        offerStatusLabel = DeskStyle.Label("正在开启配对窗口…", DeskStyle.Small, DeskStyle.Muted);
        offerStatusLabel.AutoSize = false;
        offerStatusLabel.SetBounds(0, DeskStyle.S(216), contentW, DeskStyle.S(66));
        offerPanel.Controls.Add(offerStatusLabel);

        var regenBtn = new DeskButton("重新生成", ButtonVariant.Secondary).AutoWidth(116, 38, 28);
        regenBtn.Location = new Point(0, offerPanel.Height - DeskStyle.S(46));
        regenBtn.Click += (_, _) => StartOfferAsync();
        offerPanel.Controls.Add(regenBtn);

        var offerCloseBtn = new DeskButton("关闭", ButtonVariant.Secondary).AutoWidth(96, 38, 28);
        offerCloseBtn.Location = new Point(contentW - offerCloseBtn.Width, offerPanel.Height - DeskStyle.S(46));
        offerCloseBtn.Click += (_, _) => Close();
        offerPanel.Controls.Add(offerCloseBtn);
        Controls.Add(offerPanel);

        // Panel 1: Enter peer's 8-digit pairing code
        joinPanel = new BufferedPanel { BackColor = DeskStyle.Surface, Visible = false };
        joinPanel.SetBounds(pad, DeskStyle.S(120), contentW, ClientSize.Height - DeskStyle.S(136));

        var scanHead = DeskStyle.Label("局域网 / 网线发现的待配对设备", DeskStyle.BodyStrong, DeskStyle.Text);
        scanHead.Location = new Point(0, DeskStyle.S(6));
        joinPanel.Controls.Add(scanHead);

        scanButton = new DeskButton("重新扫描", ButtonVariant.Ghost).AutoWidth(96, 32, 22);
        scanButton.Location = new Point(contentW - scanButton.Width, 0);
        scanButton.Click += async (_, _) => await ScanPeersAsync();
        joinPanel.Controls.Add(scanButton);

        discoveredPanel = new BufferedFlowPanel
        {
            BackColor = DeskStyle.Field,
            AutoScroll = true,
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            Padding = DeskStyle.Pad(10)
        };
        discoveredPanel.SetBounds(0, DeskStyle.S(38), contentW, DeskStyle.S(92));
        joinPanel.Controls.Add(discoveredPanel);

        var ipLabel = DeskStyle.Label("对方设备 IPv4 地址", DeskStyle.BodyStrong, DeskStyle.Text);
        ipLabel.Location = new Point(0, DeskStyle.S(142));
        joinPanel.Controls.Add(ipLabel);
        ipBox = new DeskTextBox(508, monospace: true)
        {
            PlaceholderText = "填写对方显示的局域网或直连 IPv4"
        };
        ipBox.Location = new Point(0, DeskStyle.S(170));
        joinPanel.Controls.Add(ipBox);

        var codeHead = DeskStyle.Label("8 位配对码", DeskStyle.BodyStrong, DeskStyle.Text);
        codeHead.Location = new Point(0, DeskStyle.S(220));
        joinPanel.Controls.Add(codeHead);
        codeBox = new DeskTextBox(508, monospace: true)
        {
            MaxLength = 12,
            PlaceholderText = "输入对方显示的 8 位数字配对码"
        };
        codeBox.Location = new Point(0, DeskStyle.S(248));
        joinPanel.Controls.Add(codeBox);

        joinStatusLabel = DeskStyle.Label("", DeskStyle.Small, DeskStyle.Muted);
        joinStatusLabel.AutoSize = false;
        joinStatusLabel.SetBounds(0, DeskStyle.S(296), contentW, DeskStyle.S(42));
        joinPanel.Controls.Add(joinStatusLabel);

        joinSubmitBtn = new DeskButton("验证并添加", ButtonVariant.Primary).AutoWidth(124, 38, 28);
        joinSubmitBtn.Location = new Point(contentW - joinSubmitBtn.Width, joinPanel.Height - DeskStyle.S(46));
        joinSubmitBtn.Click += async (_, _) => await SubmitJoinAsync();

        var joinCancelBtn = new DeskButton("取消", ButtonVariant.Secondary).AutoWidth(96, 38, 28);
        joinCancelBtn.Location = new Point(joinSubmitBtn.Left - joinCancelBtn.Width - DeskStyle.S(10), joinSubmitBtn.Top);
        joinCancelBtn.Click += (_, _) => Close();
        joinPanel.Controls.Add(joinCancelBtn);
        joinPanel.Controls.Add(joinSubmitBtn);
        Controls.Add(joinPanel);

        HandleCreated += (_, _) => DeskStyle.Caption(this);
        tickTimer.Tick += (_, _) => UpdateCountdown();
        tickTimer.Start();
        Shown += (_, _) => SwitchMode(0);
    }

    private void SwitchMode(int idx)
    {
        pairGeneration++;
        offerPanel.Visible = idx == 0;
        joinPanel.Visible = idx == 1;
        if (idx == 0)
        {
            StartOfferAsync();
        }
        else
        {
            _ = CancelActiveAsync();
            if (lanDiscoveryEnabled) _ = ScanPeersAsync();
            else ShowDiscoveryMessage("已在设置中关闭自动发现，请直接输入对方 IPv4。");
        }
    }

    private async Task CancelActiveAsync()
    {
        var old = Interlocked.Exchange(ref activeCts, null);
        try { old?.Cancel(); } catch { }
        var pending = activePairTask;
        if (pending is not null)
        {
            try { await pending; }
            catch { }
            if (ReferenceEquals(activePairTask, pending)) activePairTask = null;
        }
        old?.Dispose();
    }

    private async void StartOfferAsync()
    {
        var gen = ++pairGeneration;
        offerExpiresTick = 0;
        countdownBar.Set(1000, true);
        codeLabel.Text = "----  ----";
        offerStatusLabel.ForeColor = DeskStyle.Muted;
        offerStatusLabel.Text = "正在生成一次性 8 位安全配对码…";
        await CancelActiveAsync();
        if (IsDisposed || gen != pairGeneration) return;

        var cts = new CancellationTokenSource();
        activeCts = cts;
        var task = live.StartPairingOfferAsync(st =>
        {
            if (IsDisposed || !IsHandleCreated) return;
            try
            {
                BeginInvoke(() =>
                {
                    if (IsDisposed || gen != pairGeneration) return;
                    if (st.Code is { Length: 8 } c) codeLabel.Text = $"{c[..4]}  {c[4..]}";
                    if (st.PairingExpiresTick is { } exp) offerExpiresTick = exp;
                    offerStatusLabel.ForeColor = st.Phase == ConnectionPhase.Failed ? DeskStyle.Danger : DeskStyle.Muted;
                    offerStatusLabel.Text = st.Text;
                });
            }
            catch (InvalidOperationException) { }
        }, cts.Token);
        activePairTask = task;
        try
        {
            var (_, name) = await task;
            if (!IsDisposed && gen == pairGeneration)
            {
                DialogResult = DialogResult.OK;
                Close();
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            if (!IsDisposed && gen == pairGeneration)
            {
                offerStatusLabel.ForeColor = DeskStyle.Danger;
                offerStatusLabel.Text = error.Message;
            }
        }
        finally
        {
            if (ReferenceEquals(activePairTask, task)) activePairTask = null;
            if (ReferenceEquals(Interlocked.CompareExchange(ref activeCts, null, cts), cts)) cts.Dispose();
        }
    }

    private async Task ScanPeersAsync()
    {
        scanButton.Enabled = false;
        ShowDiscoveryMessage("正在扫描局域网及直连网卡上的待配对设备…");
        try
        {
            var hosts = await Task.Run(() => LanDiscovery.DiscoverPairingHostsAsync(CancellationToken.None));
            if (IsDisposed) return;
            discoveredPanel.Controls.Clear();
            if (hosts.Length == 0)
            {
                ShowDiscoveryMessage("未发现正在等待配对的设备。请确认对方已打开「添加设备 → 显示本机配对码」，或手动输入 IPv4。");
                return;
            }
            foreach (var h in hosts)
            {
                var itemBtn = new DeskButton($"{h.Name}   ·   {h.Address}", ButtonVariant.Secondary)
                {
                    Size = new Size(discoveredPanel.ClientSize.Width - DeskStyle.S(24), DeskStyle.S(36)),
                    Margin = DeskStyle.Pad(0, 0, 0, 6)
                };
                itemBtn.Click += (_, _) =>
                {
                    ipBox.Text = h.Address.ToString();
                    codeBox.Focus();
                };
                discoveredPanel.Controls.Add(itemBtn);
            }
            if (string.IsNullOrWhiteSpace(ipBox.Text))
                ipBox.Text = hosts[0].Address.ToString();
        }
        finally
        {
            if (!IsDisposed) scanButton.Enabled = true;
        }
    }

    private void ShowDiscoveryMessage(string text)
    {
        discoveredPanel.Controls.Clear();
        var lbl = DeskStyle.Label(text, DeskStyle.Small, DeskStyle.Muted);
        lbl.MaximumSize = new Size(discoveredPanel.ClientSize.Width - DeskStyle.S(22), 0);
        discoveredPanel.Controls.Add(lbl);
    }

    private async Task SubmitJoinAsync()
    {
        if (!IPAddress.TryParse(ipBox.Text.Trim(), out var ip) ||
            ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork || IPAddress.IsLoopback(ip))
        {
            joinStatusLabel.ForeColor = DeskStyle.Danger;
            joinStatusLabel.Text = "请输入有效的局域网或直连 IPv4 地址。";
            ipBox.Invalid = true;
            ipBox.Focus();
            return;
        }
        ipBox.Invalid = false;
        var digits = new string(codeBox.Text.Where(char.IsAsciiDigit).ToArray());
        if (digits.Length != 8)
        {
            joinStatusLabel.ForeColor = DeskStyle.Danger;
            joinStatusLabel.Text = "请输入 8 位数字配对码。";
            codeBox.Invalid = true;
            codeBox.Focus();
            return;
        }
        codeBox.Invalid = false;
        joinSubmitBtn.Enabled = false;
        var gen = ++pairGeneration;
        await CancelActiveAsync();
        if (IsDisposed || gen != pairGeneration)
        {
            if (!IsDisposed) joinSubmitBtn.Enabled = true;
            return;
        }

        var cts = new CancellationTokenSource();
        activeCts = cts;
        var task = live.JoinPairingAsync(ip, port, digits, st =>
        {
            if (IsDisposed || !IsHandleCreated) return;
            try
            {
                BeginInvoke(() =>
                {
                    if (IsDisposed || gen != pairGeneration) return;
                    joinStatusLabel.ForeColor = st.Phase == ConnectionPhase.Failed ? DeskStyle.Danger : DeskStyle.Blue;
                    joinStatusLabel.Text = st.Text;
                });
            }
            catch (InvalidOperationException) { }
        }, cts.Token);
        activePairTask = task;
        try
        {
            await task;
            if (!IsDisposed && gen == pairGeneration)
            {
                DialogResult = DialogResult.OK;
                Close();
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            if (!IsDisposed && gen == pairGeneration)
            {
                joinStatusLabel.ForeColor = DeskStyle.Danger;
                joinStatusLabel.Text = error.Message;
                joinSubmitBtn.Enabled = true;
            }
        }
        finally
        {
            if (ReferenceEquals(activePairTask, task)) activePairTask = null;
            if (ReferenceEquals(Interlocked.CompareExchange(ref activeCts, null, cts), cts)) cts.Dispose();
            if (!IsDisposed && gen != pairGeneration) joinSubmitBtn.Enabled = true;
        }
    }

    private void UpdateCountdown()
    {
        if (!offerPanel.Visible || offerExpiresTick <= 0) return;
        var rem = Math.Max(0, (offerExpiresTick - Stopwatch.GetTimestamp()) / (double)Stopwatch.Frequency);
        countdownBar.Set((int)(rem / 300.0 * 1000), true);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        pairGeneration++;
        var old = Interlocked.Exchange(ref activeCts, null);
        try { old?.Cancel(); } catch { }
        if (old is not null)
        {
            if (activePairTask is { IsCompleted: false } pending)
                _ = pending.ContinueWith(_ => old.Dispose(), TaskScheduler.Default);
            else
                old.Dispose();
        }
        tickTimer.Stop();
        tickTimer.Dispose();
        base.OnFormClosed(e);
    }
}
