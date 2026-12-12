using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace LanDesk;

internal static class TransferPresentation
{
    internal static bool Active(TransferProgress? item) => item is not null &&
        item.Stage is not (TransferStage.Completed or TransferStage.Partial or TransferStage.Failed or TransferStage.Cancelled);

    internal static int Position(TransferProgress item)
    {
        if (item.Stage == TransferStage.Completed) return 1000;
        var total = item.TotalBytes;
        return total <= 0 ? 0 : (int)(Math.Clamp(item.CompletedBytes, 0, total) * 1000 / total);
    }

    internal static string Title(TransferProgress item, bool names) =>
        (item.Index > 0 ? $"{item.Index}/{item.Count}  " : "") + (names ? item.Name : "文件传输");

    internal static string Caption(TransferProgress item)
    {
        var status = item.Stage switch
        {
            TransferStage.Preparing => "正在核验源文件",
            TransferStage.Transferring => "传输中",
            TransferStage.Verifying => "正在校验提交",
            TransferStage.Completed => "已完成",
            TransferStage.Reconnecting => "等待重连",
            TransferStage.Retrying => "等待重试",
            TransferStage.Partial => "批次部分完成",
            TransferStage.Failed => "传输未完成",
            TransferStage.Cancelled => "已取消发送",
            TransferStage.Paused => "已暂停（可随时继续）",
            _ => "正在建立数据连接"
        };
        if (item.TotalBytes < 0) return status;
        var parts = new List<string> { status };
        if (item.Stage == TransferStage.Transferring)
        {
            var bps = item.BytesPerSecond;
            if (bps >= 1024) parts.Add(TransferProgress.FormatSpeed(bps));
            if (item.EstimatedRemaining is { } eta) parts.Add(TransferProgress.FormatEta(eta));
        }
        parts.Add($"{FileReceipt.FormatSize(Math.Max(0, item.CompletedBytes))} / {FileReceipt.FormatSize(item.TotalBytes)}");
        return string.Join("  ·  ", parts);
    }
}

internal sealed class TransferToast : Form
{
    private readonly Label badge;
    private readonly Label headline;
    private readonly Label description;
    private readonly DeskProgressBar bar;
    private readonly DeskProgressBar secondary;
    private readonly DeskButton closeBtn;
    private readonly DeskButton primaryBtn;
    private readonly DeskButton secondaryBtn;
    private readonly DeskButton tertiaryBtn;

    private Action? onPrimary;
    private Action? onSecondary;
    private Action? onTertiary;
    private bool primaryShown;
    private bool secondaryShown;
    private bool tertiaryShown;
    private bool twoDirections;
    private Color borderAccent = Color.Empty;

    internal TransferToast(Action dismiss)
    {
        AutoScaleMode = AutoScaleMode.None;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        TopMost = true;
        Size = DeskStyle.Sz(436, 182);
        DoubleBuffered = true;

        var pad = DeskStyle.S(18);
        badge = DeskStyle.Label("LanDesk  ·  文件传输", DeskStyle.Small, DeskStyle.Blue);
        badge.Location = new Point(pad, DeskStyle.S(14));
        Controls.Add(badge);

        closeBtn = new DeskButton("×", ButtonVariant.Ghost) { Size = DeskStyle.Sz(32, 30) };
        closeBtn.Location = new Point(Width - closeBtn.Width - DeskStyle.S(10), DeskStyle.S(8));
        closeBtn.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        closeBtn.AccessibleName = "关闭本条提醒";
        closeBtn.Click += (_, _) => dismiss();
        Controls.Add(closeBtn);

        headline = DeskStyle.Label("", DeskStyle.Strong, DeskStyle.Text);
        headline.AutoSize = false;
        headline.AutoEllipsis = true;
        headline.SetBounds(pad, DeskStyle.S(42), Width - pad * 2, DeskStyle.S(28));
        headline.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
        Controls.Add(headline);

        description = DeskStyle.Label("", DeskStyle.Small, DeskStyle.Muted);
        description.AutoSize = false;
        description.AutoEllipsis = true;
        description.UseMnemonic = false;
        headline.UseMnemonic = false;
        description.SetBounds(pad, DeskStyle.S(72), Width - pad * 2, DeskStyle.S(42));
        description.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
        Controls.Add(description);

        bar = new DeskProgressBar { Location = new Point(pad, DeskStyle.S(118)), Width = Width - pad * 2, Height = DeskStyle.S(7) };
        bar.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
        Controls.Add(bar);

        secondary = new DeskProgressBar { Location = new Point(pad, DeskStyle.S(130)), Width = Width - pad * 2, Height = DeskStyle.S(7), Visible = false };
        secondary.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
        Controls.Add(secondary);

        primaryBtn = new DeskButton("", ButtonVariant.Primary) { Size = DeskStyle.Sz(118, 34), Visible = false };
        primaryBtn.Click += (_, _) => onPrimary?.Invoke();
        Controls.Add(primaryBtn);

        secondaryBtn = new DeskButton("", ButtonVariant.Secondary) { Size = DeskStyle.Sz(118, 34), Visible = false };
        secondaryBtn.Click += (_, _) => onSecondary?.Invoke();
        Controls.Add(secondaryBtn);

        tertiaryBtn = new DeskButton("", ButtonVariant.Ghost) { Size = DeskStyle.Sz(92, 34), Visible = false };
        tertiaryBtn.Click += (_, _) => onTertiary?.Invoke();
        Controls.Add(tertiaryBtn);

        ApplyTheme();
        LayoutButtons();
    }

    internal bool IsHovered => Visible && Bounds.Contains(Cursor.Position);

    internal static bool IsFullscreenBusy()
    {
        try
        {
            if (SHQueryUserNotificationState(out var state) == 0)
                return state is 2 or 3 or 4 or 6; // BUSY, D3D_FULL_SCREEN, PRESENTATION_MODE, QUIET_TIME
        }
        catch { }
        return false;
    }

    internal void ApplyTheme()
    {
        BackColor = DeskStyle.Surface;
        ForeColor = DeskStyle.Text;
        badge.ForeColor = DeskStyle.Blue;
        headline.ForeColor = DeskStyle.Text;
        description.ForeColor = DeskStyle.Muted;
        Invalidate(true);
    }

    protected override bool ShowWithoutActivation => true;
    protected override CreateParams CreateParams
    {
        get
        {
            var parameters = base.CreateParams;
            parameters.ExStyle |= 0x08000080; // WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW
            return parameters;
        }
    }

    internal bool Compact;

    internal void ShowProgress(TransferProgress? sending, TransferProgress? receiving, bool names,
        Action showTransfers, Action? cancelSending)
    {
        var item = receiving ?? sending!;
        var dual = receiving is not null && sending is not null;
        ResetTextArea();
        SetToastHeight((dual ? 190 : 176) - (Compact ? 36 : 0));
        twoDirections = dual;
        borderAccent = dual ? DeskStyle.Blue : Color.Empty;
        badge.Text = dual ? "LanDesk  ·  双向传输" : receiving is not null ? "LanDesk  ·  正在接收" : "LanDesk  ·  正在发送";
        headline.Text = dual ? "正在同时接收与发送" : TransferPresentation.Title(item, names);
        description.Text = dual
            ? $"接收 · {TransferPresentation.Caption(receiving!)}\n发送 · {TransferPresentation.Caption(sending!)}"
            : TransferPresentation.Caption(item);
        bar.Visible = true;
        bar.Set(TransferPresentation.Position(item), item.Stage != TransferStage.Paused,
            item.Stage == TransferStage.Paused ? DeskStyle.Warning : null);
        secondary.Visible = dual;
        if (dual && sending is not null) secondary.Set(TransferPresentation.Position(sending), true);

        ConfigureButtons(
            primary: ("查看传输", ButtonVariant.Secondary, showTransfers),
            secondary: sending is not null && cancelSending is not null ? ("取消发送", ButtonVariant.Danger, cancelSending) : null,
            tertiary: null);
        Present();
    }

    internal void ShowReceipt(FileReceipt receipt, bool names, TransferProgress? sending, TransferProgress? receiving,
        Action openInbox, Action copyReceipt, Action showTransfers)
    {
        var active = receiving ?? sending;
        var dual = receiving is not null && sending is not null;
        ResetTextArea();
        twoDirections = dual;
        // Neutral border on receiver completion (no bright green border!)
        borderAccent = receipt.Missing > 0 ? DeskStyle.Warning : DeskStyle.LineStrong;
        badge.Text = receipt.Missing > 0 ? "LanDesk  ·  部分完成" : "LanDesk  ·  接收完成";
        headline.Text = !receipt.CanCopy
            ? "接收未完成"
            : receipt.Missing > 0
                ? receipt.CopiedToClipboard ? "部分文件已收 · 成功项可粘贴" : "部分文件已保存"
                : receipt.CopiedToClipboard ? "接收完成 · 可直接 Ctrl+V 粘贴" : "接收完成 · 文件已保存";

        if (active is null)
        {
            description.Text = receipt.Summary;
            bar.Visible = true;
            bar.Set(!receipt.CanCopy ? 0 : 1000, false, receipt.Missing > 0 ? DeskStyle.Warning : DeskStyle.Accent);
            secondary.Visible = false;
        }
        else if (dual)
        {
            description.Text = $"接收 · {TransferPresentation.Caption(receiving!)}\n发送 · {TransferPresentation.Caption(sending!)}";
            bar.Visible = secondary.Visible = true;
            bar.Set(TransferPresentation.Position(receiving!), true);
            secondary.Set(TransferPresentation.Position(sending!), true);
        }
        else
        {
            var dir = receiving is null ? "发送" : "接收";
            description.Text = $"{receipt.Summary}\n{dir} · {TransferPresentation.Caption(active)}";
            bar.Visible = true;
            bar.Set(TransferPresentation.Position(active), true);
            secondary.Visible = false;
        }

        if (names && receipt.CanCopy)
            description.Text = receipt.NameLines(Compact ? 1 : 3) + "\n" + description.Text;
        var measured = TextRenderer.MeasureText(description.Text, description.Font,
            new Size(description.Width, int.MaxValue), TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);
        description.Height = Math.Clamp(measured.Height + DeskStyle.S(4), DeskStyle.S(24), DeskStyle.S(280));
        bar.Top = description.Bottom + DeskStyle.S(6);
        secondary.Top = bar.Top + DeskStyle.S(12);
        Height = (dual ? secondary.Bottom : bar.Bottom) + DeskStyle.S(Compact ? 16 : 58);
        if (Visible) PositionBottomRight();
        ConfigureButtons(
            primary: receipt.HasFiles && !receipt.CopiedToClipboard
                ? ("重新复制", ButtonVariant.Primary, copyReceipt)
                : ("打开目录", ButtonVariant.Primary, openInbox),
            secondary: receipt.HasFiles && !receipt.CopiedToClipboard
                ? ("打开目录", ButtonVariant.Secondary, openInbox)
                : ("查看详情", ButtonVariant.Secondary, showTransfers),
            tertiary: receipt.HasFiles && !receipt.CopiedToClipboard
                ? ("详情", ButtonVariant.Ghost, showTransfers)
                : null);
        Present();
    }

    internal void ShowConfirmation(ClipboardFileCopy pending, TransferProgress? sending, TransferProgress? receiving,
        Action sendNow, Action ignoreNow)
    {
        var dual = receiving is not null && sending is not null;
        ResetTextArea();
        SetToastHeight(178);
        twoDirections = dual;
        borderAccent = DeskStyle.Warning;
        badge.Text = "LanDesk  ·  大文件发送确认";
        headline.Text = $"确认发送  ·  {pending.Summary}";
        description.Text = $"{pending.FilePreview}\n超过自动发送阈值，仅在您点击「立即发送」后才读取并传输。";
        bar.Visible = true;
        bar.Set((int)(pending.RemainingFraction * 1000), true, DeskStyle.Warning);
        secondary.Visible = false;

        ConfigureButtons(
            required: true,
            primary: ("立即发送", ButtonVariant.Primary, sendNow),
            secondary: ("忽略", ButtonVariant.Secondary, ignoreNow),
            tertiary: null);
        Present();
    }

    internal void ShowClipboardNotice(string title, string detail, bool isWarning, Action showClipboard)
    {
        ResetTextArea();
        SetToastHeight(Compact ? 120 : 164);
        twoDirections = false;
        borderAccent = isWarning ? DeskStyle.Warning : DeskStyle.LineStrong;
        badge.Text = isWarning ? "LanDesk  ·  同步提醒" : "LanDesk  ·  剪贴板接收";
        headline.Text = title;
        description.Text = detail;
        bar.Visible = false;
        secondary.Visible = false;
        ConfigureButtons(
            primary: ("查看剪贴板", ButtonVariant.Secondary, showClipboard),
            secondary: null,
            tertiary: null);
        Present();
    }

    private void ResetTextArea()
    {
        description.Height = DeskStyle.S(42);
        bar.Top = DeskStyle.S(118);
        secondary.Top = DeskStyle.S(130);
    }

    private void SetToastHeight(int targetDip)
    {
        var target = DeskStyle.S(targetDip);
        if (Height == target) return;
        Height = target;
        LayoutButtons();
        if (Visible) PositionBottomRight();
    }

    private void ConfigureButtons(
        (string Text, ButtonVariant Variant, Action Action)? primary,
        (string Text, ButtonVariant Variant, Action Action)? secondary,
        (string Text, ButtonVariant Variant, Action Action)? tertiary, bool required = false)
    {
        if (Compact && !required) primary = secondary = tertiary = null;
        primaryShown = ApplyBtn(primaryBtn, primary, ref onPrimary);
        secondaryShown = ApplyBtn(secondaryBtn, secondary, ref onSecondary);
        tertiaryShown = ApplyBtn(tertiaryBtn, tertiary, ref onTertiary);
        LayoutButtons();
    }

    private static bool ApplyBtn(DeskButton btn, (string Text, ButtonVariant Variant, Action Action)? spec, ref Action? target)
    {
        if (spec is { } s)
        {
            btn.Text = s.Text;
            btn.Variant = s.Variant;
            var w = TextRenderer.MeasureText(s.Text, DeskStyle.BodyStrong).Width + DeskStyle.S(28);
            btn.Size = new Size(Math.Clamp(w, DeskStyle.S(86), DeskStyle.S(160)), DeskStyle.S(34));
            target = s.Action;
            btn.Visible = true;
            btn.Invalidate();
            return true;
        }
        target = null;
        btn.Visible = false;
        return false;
    }

    private void LayoutButtons()
    {
        var y = Height - DeskStyle.S(46);
        var right = Width - DeskStyle.S(18);
        var gap = DeskStyle.S(8);
        if (primaryShown)
        {
            primaryBtn.Location = new Point(right - primaryBtn.Width, y);
            right = primaryBtn.Left - gap;
        }
        if (secondaryShown)
        {
            secondaryBtn.Location = new Point(right - secondaryBtn.Width, y);
            right = secondaryBtn.Left - gap;
        }
        if (tertiaryShown)
        {
            tertiaryBtn.Location = new Point(right - tertiaryBtn.Width, y);
        }
    }

    private void Present()
    {
        if (!Visible)
        {
            PositionBottomRight();
            Show();
        }
        Invalidate();
    }

    private void PositionBottomRight()
    {
        var work = (Screen.PrimaryScreen ?? Screen.FromPoint(Cursor.Position)).WorkingArea;
        var margin = DeskStyle.S(18);
        Location = new Point(work.Right - Width - margin, work.Bottom - Height - margin);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        var strokeColor = borderAccent != Color.Empty ? borderAccent : DeskStyle.LineStrong;
        using var border = new Pen(strokeColor, 1.2f);
        var bounds = Rectangle.Inflate(ClientRectangle, -1, -1);
        if (bounds.Width > 0 && bounds.Height > 0)
        {
            using var shape = DeskStyle.Rounded(bounds, DeskStyle.S(12));
            e.Graphics.DrawPath(border, shape);
        }
    }

    [DllImport("shell32.dll")]
    private static extern int SHQueryUserNotificationState(out int state);
}
