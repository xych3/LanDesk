using System.ComponentModel;
using System.Drawing.Drawing2D;

namespace LanDesk;

internal sealed class BufferedPanel : Panel
{
    internal BufferedPanel(bool selectable = false)
    {
        if (selectable) SetStyle(ControlStyles.Selectable, true);
        DoubleBuffered = true;
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint, true);
    }
}

internal sealed class BufferedFlowPanel : FlowLayoutPanel
{
    internal BufferedFlowPanel()
    {
        DoubleBuffered = true;
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint, true);
    }
}

internal sealed class BufferedTablePanel : TableLayoutPanel
{
    internal BufferedTablePanel()
    {
        DoubleBuffered = true;
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint, true);
    }
}

internal enum ButtonVariant { Secondary, Primary, Ghost, Danger, Nav, SyncOn, SyncOff }

internal sealed class DeskButton : Button
{
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal ButtonVariant Variant { get; set; } = ButtonVariant.Secondary;
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal bool Selected { get; set; }
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal string? Glyph { get; init; }
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal int BadgeCount { get; set; }

    private bool hovered;
    private bool pressed;

    internal DeskButton(string text, ButtonVariant variant = ButtonVariant.Secondary)
    {
        Text = text;
        Variant = variant;
        Font = DeskStyle.BodyStrong;
        Size = new Size(FitWidth(text), DeskStyle.S(38));
        FlatStyle = FlatStyle.Flat;
        FlatAppearance.BorderSize = 0;
        Cursor = Cursors.Hand;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint, true);
    }

    internal static int FitWidth(string text, int minWidth = 78, int padX = 32) =>
        Math.Max(DeskStyle.S(minWidth), TextRenderer.MeasureText(text, DeskStyle.BodyStrong).Width + DeskStyle.S(padX));

    internal DeskButton AutoWidth(int minWidth = 76, int height = 38, int padX = 30)
    {
        Size = new Size(FitWidth(Text, minWidth, padX), DeskStyle.S(height));
        return this;
    }

    protected override void OnMouseEnter(EventArgs e) { hovered = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { hovered = false; pressed = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnMouseDown(MouseEventArgs e) { pressed = true; Invalidate(); base.OnMouseDown(e); }
    protected override void OnMouseUp(MouseEventArgs e) { pressed = false; Invalidate(); base.OnMouseUp(e); }
    protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
    protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }
    protected override void OnEnabledChanged(EventArgs e) { Invalidate(); base.OnEnabledChanged(e); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var parentBg = Parent?.BackColor ?? DeskStyle.Background;
        e.Graphics.Clear(parentBg);
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        var bounds = Rectangle.Inflate(ClientRectangle, -1, -1);
        if (bounds.Width <= 2 || bounds.Height <= 2) return;

        var radius = DeskStyle.S(Variant == ButtonVariant.Nav ? 9 : 8);
        Color fillColor;
        Color borderColor = Color.Transparent;
        Color textColor;

        if (!Enabled)
        {
            fillColor = Variant == ButtonVariant.Ghost ? parentBg : DeskStyle.Field;
            borderColor = Variant == ButtonVariant.Ghost ? Color.Transparent : DeskStyle.Line;
            textColor = DeskStyle.Disabled;
        }
        else
        {
            switch (Variant)
            {
                case ButtonVariant.Primary:
                    fillColor = hovered ? DeskStyle.AccentHover : DeskStyle.Accent;
                    textColor = DeskStyle.Ink;
                    break;
                case ButtonVariant.SyncOn:
                case ButtonVariant.SyncOff:
                    var active = Variant == ButtonVariant.SyncOn;
                    fillColor = active ? DeskStyle.Palette.SuccessBg : DeskStyle.DangerBg;
                    textColor = active ? DeskStyle.Accent : DeskStyle.Danger;
                    borderColor = hovered ? textColor : Color.FromArgb(100, textColor);
                    break;
                case ButtonVariant.Danger:
                    fillColor = hovered ? DeskStyle.DangerBg : DeskStyle.Surface;
                    borderColor = hovered ? DeskStyle.Danger : DeskStyle.Line;
                    textColor = DeskStyle.Danger;
                    break;
                case ButtonVariant.Ghost:
                    fillColor = hovered ? DeskStyle.SurfaceHover : parentBg;
                    textColor = hovered ? DeskStyle.Text : DeskStyle.Muted;
                    break;
                case ButtonVariant.Nav:
                    fillColor = Selected ? DeskStyle.SurfaceHover : hovered ? DeskStyle.Surface : DeskStyle.Rail;
                    borderColor = Selected ? DeskStyle.Line : Color.Transparent;
                    textColor = Selected ? DeskStyle.Text : DeskStyle.Muted;
                    break;
                default: // Secondary
                    fillColor = Selected ? DeskStyle.SuccessBg : hovered ? DeskStyle.SurfaceHover : DeskStyle.Surface;
                    borderColor = Selected ? DeskStyle.Accent : hovered ? DeskStyle.LineStrong : DeskStyle.Line;
                    textColor = Selected ? DeskStyle.Accent : DeskStyle.Text;
                    break;
            }
        }

        if (pressed && Enabled) fillColor = ControlPaint.Dark(fillColor, 0.04f);

        using var path = DeskStyle.Rounded(bounds, radius);
        using var brush = new SolidBrush(fillColor);
        e.Graphics.FillPath(brush, path);

        if (Focused && Enabled)
        {
            using var focusPen = new Pen(DeskStyle.Blue, 1.5f);
            e.Graphics.DrawPath(focusPen, path);
        }
        else if (borderColor != Color.Transparent)
        {
            using var stroke = new Pen(borderColor, 1f);
            e.Graphics.DrawPath(stroke, path);
        }

        if (Variant == ButtonVariant.Nav && Selected)
        {
            using var pill = new SolidBrush(DeskStyle.Accent);
            var barInset = DeskStyle.S(9);
            e.Graphics.FillRectangle(pill, bounds.Left + DeskStyle.S(2), bounds.Top + barInset, DeskStyle.S(3), Math.Max(DeskStyle.S(10), bounds.Height - barInset * 2));
        }

        var flags = TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine;
        if (Glyph is null)
        {
            var pad = bounds.Width <= DeskStyle.S(40) ? DeskStyle.S(2) : DeskStyle.S(6);
            var textRect = Rectangle.Inflate(bounds, -pad, 0);
            var btnFlags = Text.Length <= 2
                ? TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.NoClipping
                : flags | TextFormatFlags.HorizontalCenter;
            TextRenderer.DrawText(e.Graphics, Text, Font, textRect, textColor, btnFlags);
        }
        else
        {
            var iconColor = !Enabled ? DeskStyle.Disabled : Selected ? DeskStyle.Accent : DeskStyle.Muted;
            // DPI-scaled centered glyph box with NoClipping so Segoe Fluent Icons never clip at 100%-250% DPI!
            var gx = DeskStyle.S(14);
            var gw = DeskStyle.S(28);
            var tx = gx + gw + DeskStyle.S(10);
            TextRenderer.DrawText(e.Graphics, Glyph, DeskStyle.Glyph, new Rectangle(gx, 0, gw, Height), iconColor,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding | TextFormatFlags.NoClipping);
            var rightPad = BadgeCount > 0 ? DeskStyle.S(42) : DeskStyle.S(14);
            TextRenderer.DrawText(e.Graphics, Text, Font, new Rectangle(tx, 0, Math.Max(DeskStyle.S(24), Width - tx - rightPad), Height), textColor, flags);
            if (BadgeCount > 0)
            {
                var badgeText = BadgeCount > 9 ? "9+" : BadgeCount.ToString();
                var bw = DeskStyle.S(24);
                var bh = DeskStyle.S(20);
                var badgeRect = new Rectangle(Width - bw - DeskStyle.S(10), (Height - bh) / 2, bw, bh);
                using var badgePath = DeskStyle.Rounded(badgeRect, bh / 2);
                using var badgeFill = new SolidBrush(DeskStyle.Accent);
                e.Graphics.FillPath(badgeFill, badgePath);
                TextRenderer.DrawText(e.Graphics, badgeText, DeskStyle.Small, badgeRect, DeskStyle.Ink,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
            }
        }
    }
}

internal sealed class DeskToggle : CheckBox
{
    private bool hovered;

    private readonly Motion motion = new();

    internal DeskToggle(string label, bool value)
    {
        Checked = value;
        motion.Snap(value ? 1 : 0);
        AccessibleName = label;
        Size = DeskStyle.Sz(48, 28);
        Cursor = Cursors.Hand;
        FlatStyle = FlatStyle.Flat;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint, true);
    }

    protected override void OnMouseEnter(EventArgs e) { hovered = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { hovered = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnCheckedChanged(EventArgs e)
    {
        motion.To(this, Checked ? 1 : 0);
        Invalidate();
        base.OnCheckedChanged(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) motion.Dispose();
        base.Dispose(disposing);
    }
    protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
    protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }
    protected override void OnEnabledChanged(EventArgs e) { Invalidate(); base.OnEnabledChanged(e); }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.Clear(Parent?.BackColor ?? DeskStyle.Surface);
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        var h = DeskStyle.S(22);
        var margin = DeskStyle.S(2);
        var bounds = new Rectangle(margin, (Height - h) / 2, Width - margin * 2, h);
        using var path = DeskStyle.Rounded(bounds, h / 2);
        var trackColor = !Enabled ? DeskStyle.Line
            : Checked ? (hovered ? DeskStyle.AccentHover : DeskStyle.Accent)
            : (hovered ? DeskStyle.LineStrong : DeskStyle.Line);
        var knobColor = !Enabled ? DeskStyle.Disabled
            : Checked ? DeskStyle.Ink : DeskStyle.Text;
        using var track = new SolidBrush(trackColor);
        using var knob = new SolidBrush(knobColor);
        e.Graphics.FillPath(track, path);
        var inset = DeskStyle.S(3);
        var knobSize = h - inset * 2;
        var knobX = bounds.Left + inset + (int)Math.Round((bounds.Width - knobSize - 2 * inset) * motion.Value);
        e.Graphics.FillEllipse(knob, knobX, bounds.Top + inset, knobSize, knobSize);
        if (Focused)
        {
            using var outline = new Pen(DeskStyle.Blue, 1.5f);
            e.Graphics.DrawPath(outline, path);
        }
    }
}

internal sealed class DeskTextBox : Control
{
    private readonly TextBox inner;
    private bool focused;
    private bool invalid;

    internal event EventHandler? ValueChanged;
    internal event EventHandler? ValueCommitted;

    internal DeskTextBox(int width = 280, bool monospace = false)
    {
        Size = DeskStyle.Sz(width, 38);
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        inner = new TextBox
        {
            BorderStyle = BorderStyle.None,
            Font = monospace ? DeskStyle.Mono : DeskStyle.Body,
            BackColor = DeskStyle.Field,
            ForeColor = DeskStyle.Text
        };
        inner.GotFocus += (_, _) => { focused = true; Invalidate(); };
        inner.LostFocus += (_, _) => { focused = false; Invalidate(); ValueCommitted?.Invoke(this, EventArgs.Empty); };
        inner.TextChanged += (_, _) => ValueChanged?.Invoke(this, EventArgs.Empty);
        inner.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Enter)
            {
                e.SuppressKeyPress = true;
                ValueCommitted?.Invoke(this, EventArgs.Empty);
            }
        };
        Controls.Add(inner);
        LayoutInner();
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    [System.Diagnostics.CodeAnalysis.AllowNull]
    public override string Text
    {
        get => inner.Text;
        set => inner.Text = value ?? "";
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal string PlaceholderText
    {
        get => inner.PlaceholderText;
        set => inner.PlaceholderText = value;
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal int MaxLength
    {
        get => inner.MaxLength;
        set => inner.MaxLength = value;
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal bool ReadOnly
    {
        get => inner.ReadOnly;
        set { inner.ReadOnly = value; Invalidate(); }
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal bool Invalid
    {
        get => invalid;
        set { invalid = value; Invalidate(); }
    }

    internal void SyncTheme()
    {
        inner.BackColor = Enabled ? DeskStyle.Field : DeskStyle.Surface;
        inner.ForeColor = Enabled ? DeskStyle.Text : DeskStyle.Disabled;
        Invalidate();
    }

    public new bool Focus() => inner.Focus();

    protected override void OnEnabledChanged(EventArgs e)
    {
        inner.Enabled = Enabled;
        SyncTheme();
        base.OnEnabledChanged(e);
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        LayoutInner();
    }

    private void LayoutInner()
    {
        if (inner is null) return;
        var padX = DeskStyle.S(12);
        var y = Math.Max(DeskStyle.S(4), (Height - inner.PreferredHeight) / 2);
        inner.SetBounds(padX, y, Math.Max(DeskStyle.S(24), Width - padX * 2), inner.PreferredHeight);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.Clear(Parent?.BackColor ?? DeskStyle.Surface);
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        var bounds = Rectangle.Inflate(ClientRectangle, -1, -1);
        if (bounds.Width <= 2 || bounds.Height <= 2) return;
        inner.BackColor = Enabled ? DeskStyle.Field : DeskStyle.Surface;
        inner.ForeColor = Enabled ? DeskStyle.Text : DeskStyle.Disabled;
        using var path = DeskStyle.Rounded(bounds, DeskStyle.S(7));
        using var fill = new SolidBrush(inner.BackColor);
        e.Graphics.FillPath(fill, path);
        var border = invalid ? DeskStyle.Danger : focused ? DeskStyle.Blue : DeskStyle.Line;
        using var pen = new Pen(border, focused || invalid ? 1.5f : 1f);
        e.Graphics.DrawPath(pen, path);
    }
}

internal sealed class DeskStepper : Control
{
    private readonly TextBox input;
    private readonly int min;
    private readonly int max;
    private readonly int step;
    private readonly string unit;
    private int value;
    private bool focused;
    private int hoverPart; // 0 none, 1 minus, 2 plus
    private bool suppress;

    internal event EventHandler? ValueChanged;

    internal DeskStepper(int initial, int min, int max, string unit = "", int step = 1, int width = 168)
    {
        this.min = min;
        this.max = max;
        this.step = Math.Max(1, step);
        this.unit = unit;
        value = Math.Clamp(initial, min, max);
        Size = DeskStyle.Sz(width, 38);
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);

        input = new TextBox
        {
            BorderStyle = BorderStyle.None,
            Font = DeskStyle.Mono,
            TextAlign = HorizontalAlignment.Center,
            Text = value.ToString(),
            BackColor = DeskStyle.Field,
            ForeColor = DeskStyle.Text
        };
        input.GotFocus += (_, _) => { focused = true; Invalidate(); };
        input.LostFocus += (_, _) => { focused = false; CommitText(); Invalidate(); };
        input.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; CommitText(); }
            else if (e.KeyCode == Keys.Up) { e.SuppressKeyPress = true; SetValue(value + this.step); }
            else if (e.KeyCode == Keys.Down) { e.SuppressKeyPress = true; SetValue(value - this.step); }
        };
        Controls.Add(input);
        LayoutInner();
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal int Value
    {
        get => value;
        set => SetValue(value, fireEvent: false);
    }

    private int ButtonSpan => DeskStyle.S(32);
    private Rectangle MinusRect => new(2, 2, ButtonSpan, Height - 4);
    private Rectangle PlusRect => new(Width - ButtonSpan - 2, 2, ButtonSpan, Height - 4);

    internal void SyncTheme()
    {
        input.BackColor = Enabled ? DeskStyle.Field : DeskStyle.Surface;
        input.ForeColor = Enabled ? DeskStyle.Text : DeskStyle.Disabled;
        Invalidate();
    }

    private void SetValue(int next, bool fireEvent = true)
    {
        var clamped = Math.Clamp(next, min, max);
        var changed = clamped != value;
        value = clamped;
        suppress = true;
        input.Text = value.ToString();
        suppress = false;
        Invalidate();
        if (changed && fireEvent) ValueChanged?.Invoke(this, EventArgs.Empty);
    }

    private void CommitText()
    {
        if (suppress) return;
        if (int.TryParse(input.Text.Trim(), out var parsed)) SetValue(parsed, fireEvent: true);
        else input.Text = value.ToString();
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        LayoutInner();
    }

    protected override void OnEnabledChanged(EventArgs e)
    {
        input.Enabled = Enabled;
        SyncTheme();
        base.OnEnabledChanged(e);
    }

    private void LayoutInner()
    {
        if (input is null) return;
        var unitWidth = string.IsNullOrEmpty(unit) ? 0 : TextRenderer.MeasureText(unit, DeskStyle.Small).Width + DeskStyle.S(4);
        var y = Math.Max(DeskStyle.S(4), (Height - input.PreferredHeight) / 2);
        var x = ButtonSpan + DeskStyle.S(6);
        var w = Math.Max(DeskStyle.S(26), Width - (ButtonSpan + DeskStyle.S(6)) * 2 - unitWidth);
        input.SetBounds(x, y, w, input.PreferredHeight);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        var next = MinusRect.Contains(e.Location) ? 1 : PlusRect.Contains(e.Location) ? 2 : 0;
        if (next != hoverPart) { hoverPart = next; Cursor = next != 0 ? Cursors.Hand : Cursors.Default; Invalidate(); }
        base.OnMouseMove(e);
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        hoverPart = 0;
        Cursor = Cursors.Default;
        Invalidate();
        base.OnMouseLeave(e);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (!Enabled || e.Button != MouseButtons.Left) return;
        if (MinusRect.Contains(e.Location)) SetValue(value - step);
        else if (PlusRect.Contains(e.Location)) SetValue(value + step);
        base.OnMouseDown(e);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.Clear(Parent?.BackColor ?? DeskStyle.Surface);
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        var bounds = Rectangle.Inflate(ClientRectangle, -1, -1);
        if (bounds.Width <= 4 || bounds.Height <= 4) return;
        input.BackColor = Enabled ? DeskStyle.Field : DeskStyle.Surface;
        input.ForeColor = Enabled ? DeskStyle.Text : DeskStyle.Disabled;

        using var path = DeskStyle.Rounded(bounds, 6);
        using var bg = new SolidBrush(input.BackColor);
        e.Graphics.FillPath(bg, path);

        if (Enabled && hoverPart == 1)
        {
            using var h = new SolidBrush(DeskStyle.SurfaceHover);
            using var p = DeskStyle.Rounded(MinusRect, 5);
            e.Graphics.FillPath(h, p);
        }
        else if (Enabled && hoverPart == 2)
        {
            using var h = new SolidBrush(DeskStyle.SurfaceHover);
            using var p = DeskStyle.Rounded(PlusRect, 5);
            e.Graphics.FillPath(h, p);
        }

        using var sep = new Pen(DeskStyle.Line, 1f);
        var sepLeft = ButtonSpan + 2;
        var sepRight = Width - ButtonSpan - 3;
        e.Graphics.DrawLine(sep, sepLeft, DeskStyle.S(6), sepLeft, Height - DeskStyle.S(6));
        e.Graphics.DrawLine(sep, sepRight, DeskStyle.S(6), sepRight, Height - DeskStyle.S(6));

        var flags = TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine;
        TextRenderer.DrawText(e.Graphics, "−", DeskStyle.BodyStrong, MinusRect,
            Enabled && value > min ? DeskStyle.Text : DeskStyle.Disabled, flags);
        TextRenderer.DrawText(e.Graphics, "+", DeskStyle.BodyStrong, PlusRect,
            Enabled && value < max ? DeskStyle.Text : DeskStyle.Disabled, flags);

        if (!string.IsNullOrEmpty(unit))
        {
            var unitRect = new Rectangle(input.Right + DeskStyle.S(2), 0, Math.Max(10, sepRight - input.Right - DeskStyle.S(4)), Height);
            TextRenderer.DrawText(e.Graphics, unit, DeskStyle.Small, unitRect, DeskStyle.Muted,
                TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.SingleLine);
        }

        using var pen = new Pen(focused ? DeskStyle.Blue : DeskStyle.Line, focused ? 1.5f : 1f);
        e.Graphics.DrawPath(pen, path);
    }
}

/// <summary>100% theme-consistent custom dropdown with dedicated double-buffered popup form (zero ToolStripDropDown disposal bugs).</summary>
internal sealed class DeskSelect : Control
{
    private readonly List<object> items = [];
    private int selectedIndex = -1;
    private bool hovered;
    private bool open;
    private long lastClosedTick;
    private SelectPopup? activePopup;
    private string placeholder = "请选择…";

    internal event EventHandler? SelectedIndexChanged;

    internal DeskSelect(int width = 280)
    {
        Size = DeskStyle.Sz(width, 38);
        Cursor = Cursors.Hand;
        TabStop = true;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.Selectable, true);
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal string Placeholder
    {
        get => placeholder;
        set { placeholder = value; Invalidate(); }
    }

    internal int Count => items.Count;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal int SelectedIndex
    {
        get => selectedIndex;
        set
        {
            var next = value < 0 || value >= items.Count ? -1 : value;
            if (selectedIndex == next) return;
            selectedIndex = next;
            Invalidate();
            SelectedIndexChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal object? SelectedItem
    {
        get => selectedIndex >= 0 && selectedIndex < items.Count ? items[selectedIndex] : null;
        set
        {
            var idx = value is null ? -1 : items.IndexOf(value);
            SelectedIndex = idx;
        }
    }

    internal void SetItems(IEnumerable<object> source, int selectIndex = -1)
    {
        ClosePopup();
        items.Clear();
        items.AddRange(source);
        var next = selectIndex >= 0 && selectIndex < items.Count ? selectIndex : -1;
        selectedIndex = next;
        Invalidate();
    }

    internal T? GetSelected<T>() where T : class => SelectedItem as T;

    protected override void OnMouseEnter(EventArgs e) { hovered = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { hovered = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
    protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }
    protected override void OnEnabledChanged(EventArgs e)
    {
        if (!Enabled) ClosePopup();
        Invalidate();
        base.OnEnabledChanged(e);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (!Enabled || items.Count == 0) return;
        if (e.KeyCode is Keys.Space or Keys.Enter || (e.KeyCode == Keys.Down && e.Alt)) { OpenPopup(); e.Handled = true; }
        else if (e.KeyCode == Keys.Down && selectedIndex < items.Count - 1) { SelectedIndex++; e.Handled = true; }
        else if (e.KeyCode == Keys.Up && selectedIndex > 0) { SelectedIndex--; e.Handled = true; }
        base.OnKeyDown(e);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (!Enabled || e.Button != MouseButtons.Left) return;
        Focus();
        if (open)
        {
            ClosePopup();
        }
        else if (Environment.TickCount64 - lastClosedTick > 180)
        {
            OpenPopup();
        }
        base.OnMouseDown(e);
    }

    internal void OpenPopup()
    {
        if (items.Count == 0 || !IsHandleCreated) return;
        ClosePopup();
        var labels = items.Select(item => item?.ToString() ?? "").ToArray();
        var popup = new SelectPopup(this, labels, selectedIndex, idx =>
        {
            if (!IsDisposed) SelectedIndex = idx;
        });
        popup.FormClosed += (_, _) =>
        {
            if (ReferenceEquals(activePopup, popup)) activePopup = null;
            open = false;
            lastClosedTick = Environment.TickCount64;
            if (!IsDisposed) Invalidate();
        };
        activePopup = popup;
        open = true;
        Invalidate();
        popup.ShowPopup();
    }

    internal void ClosePopup()
    {
        var popup = activePopup;
        activePopup = null;
        open = false;
        if (popup is not null && !popup.IsDisposed)
            popup.CloseSafe();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) ClosePopup();
        base.Dispose(disposing);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.Clear(Parent?.BackColor ?? DeskStyle.Surface);
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        var bounds = Rectangle.Inflate(ClientRectangle, -1, -1);
        if (bounds.Width <= 4 || bounds.Height <= 4) return;

        using var path = DeskStyle.Rounded(bounds, 6);
        var bg = !Enabled ? DeskStyle.Surface : hovered || open ? DeskStyle.SurfaceHover : DeskStyle.Field;
        using var fill = new SolidBrush(bg);
        e.Graphics.FillPath(fill, path);

        var border = open || Focused ? DeskStyle.Blue : hovered && Enabled ? DeskStyle.LineStrong : DeskStyle.Line;
        using var pen = new Pen(border, open || Focused ? 1.5f : 1f);
        e.Graphics.DrawPath(pen, path);

        var display = SelectedItem?.ToString();
        var isPlaceholder = string.IsNullOrEmpty(display);
        var textColor = !Enabled ? DeskStyle.Disabled : isPlaceholder ? DeskStyle.Muted : DeskStyle.Text;
        var textRect = new Rectangle(DeskStyle.S(12), 0, Math.Max(DeskStyle.S(24), Width - DeskStyle.S(42)), Height);
        TextRenderer.DrawText(e.Graphics, isPlaceholder ? placeholder : display, DeskStyle.Body, textRect, textColor,
            TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);

        var cx = Width - DeskStyle.S(18);
        var cy = Height / 2 - DeskStyle.S(2);
        var arm = DeskStyle.S(4);
        using var chevronPen = new Pen(Enabled ? DeskStyle.Muted : DeskStyle.Disabled, 1.8f)
        {
            StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round
        };
        e.Graphics.DrawLines(chevronPen, [new Point(cx - arm, cy), new Point(cx, cy + arm), new Point(cx + arm, cy)]);
    }

    private sealed class SelectPopup : Form
    {
        private readonly Control anchor;
        private readonly string[] labels;
        private readonly int selectedIndex;
        private readonly Action<int> onPick;
        private readonly int rowHeight;
        private readonly int visibleRows;
        private int hoverIndex;
        private int scrollOffset;
        private bool closing;

        internal SelectPopup(Control anchor, string[] labels, int selectedIndex, Action<int> onPick)
        {
            this.anchor = anchor;
            this.labels = labels;
            this.selectedIndex = selectedIndex;
            this.onPick = onPick;
            hoverIndex = selectedIndex >= 0 && selectedIndex < labels.Length ? selectedIndex : 0;

            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            TopMost = true;
            KeyPreview = true;
            AutoScaleMode = AutoScaleMode.None;
            BackColor = DeskStyle.Surface;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);

            var lineH = TextRenderer.MeasureText("测Wg", DeskStyle.Body).Height;
            rowHeight = Math.Max(DeskStyle.S(38), lineH + DeskStyle.S(16));
            visibleRows = Math.Min(labels.Length, 8);

            var maxTextW = 0;
            foreach (var label in labels)
                maxTextW = Math.Max(maxTextW, TextRenderer.MeasureText(label, DeskStyle.BodyStrong).Width);
            var scrollPad = labels.Length > visibleRows ? DeskStyle.S(14) : 0;
            var width = Math.Clamp(Math.Max(anchor.Width, maxTextW + DeskStyle.S(48) + scrollPad), DeskStyle.S(220), DeskStyle.S(560));
            var height = visibleRows * rowHeight + DeskStyle.S(12);
            ClientSize = new Size(width, height);

            if (selectedIndex >= visibleRows)
                scrollOffset = Math.Clamp(selectedIndex - visibleRows + 1, 0, Math.Max(0, labels.Length - visibleRows));
        }

        internal void ShowPopup()
        {
            var screenPoint = anchor.PointToScreen(new Point(0, anchor.Height + 3));
            var work = Screen.FromControl(anchor).WorkingArea;
            var x = screenPoint.X;
            var y = screenPoint.Y;
            if (y + Height > work.Bottom)
                y = Math.Max(work.Top, anchor.PointToScreen(new Point(0, -Height - 3)).Y);
            if (x + Width > work.Right)
                x = Math.Max(work.Left, work.Right - Width - 4);
            Location = new Point(x, y);
            var ownerForm = anchor.FindForm();
            if (ownerForm is not null && !ownerForm.IsDisposed) Show(ownerForm);
            else Show();
            Activate();
        }

        internal void CloseSafe()
        {
            if (closing || IsDisposed) return;
            closing = true;
            if (IsHandleCreated)
            {
                try { BeginInvoke(new Action(() => { if (!IsDisposed) Close(); })); }
                catch (InvalidOperationException) { }
            }
            else
            {
                Close();
            }
        }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ClassStyle |= 0x00020000; // CS_DROPSHADOW
                return cp;
            }
        }

        protected override void OnDeactivate(EventArgs e)
        {
            base.OnDeactivate(e);
            CloseSafe();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            var idx = HitTestRow(e.Y);
            if (idx != hoverIndex && idx >= 0)
            {
                hoverIndex = idx;
                Cursor = Cursors.Hand;
                Invalidate();
            }
            base.OnMouseMove(e);
        }

        protected override void OnMouseClick(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left)
            {
                var idx = HitTestRow(e.Y);
                if (idx >= 0 && idx < labels.Length)
                {
                    CloseSafe();
                    onPick(idx);
                    return;
                }
            }
            base.OnMouseClick(e);
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            if (labels.Length > visibleRows)
            {
                var step = e.Delta > 0 ? -1 : 1;
                scrollOffset = Math.Clamp(scrollOffset + step, 0, labels.Length - visibleRows);
                Invalidate();
            }
            base.OnMouseWheel(e);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Escape) { e.Handled = true; CloseSafe(); return; }
            if (e.KeyCode == Keys.Down && hoverIndex < labels.Length - 1)
            {
                hoverIndex++;
                EnsureVisible(hoverIndex);
                Invalidate();
                e.Handled = true;
            }
            else if (e.KeyCode == Keys.Up && hoverIndex > 0)
            {
                hoverIndex--;
                EnsureVisible(hoverIndex);
                Invalidate();
                e.Handled = true;
            }
            else if (e.KeyCode is Keys.Enter or Keys.Space && hoverIndex >= 0 && hoverIndex < labels.Length)
            {
                e.Handled = true;
                var pick = hoverIndex;
                CloseSafe();
                onPick(pick);
            }
            base.OnKeyDown(e);
        }

        private void EnsureVisible(int idx)
        {
            if (idx < scrollOffset) scrollOffset = idx;
            else if (idx >= scrollOffset + visibleRows) scrollOffset = idx - visibleRows + 1;
        }

        private int HitTestRow(int y)
        {
            var rel = y - 5;
            if (rel < 0) return -1;
            var slot = rel / rowHeight;
            if (slot < 0 || slot >= visibleRows) return -1;
            var idx = scrollOffset + slot;
            return idx >= 0 && idx < labels.Length ? idx : -1;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(DeskStyle.Surface);
            g.SmoothingMode = SmoothingMode.AntiAlias;

            var hasScroll = labels.Length > visibleRows;
            var itemW = ClientSize.Width - 10 - (hasScroll ? 10 : 0);

            for (var slot = 0; slot < visibleRows; slot++)
            {
                var idx = scrollOffset + slot;
                if (idx >= labels.Length) break;
                var y = 5 + slot * rowHeight;
                var rowRect = new Rectangle(5, y + 1, itemW, rowHeight - 2);
                var isSelected = idx == selectedIndex;
                var isHover = idx == hoverIndex;

                if (isHover || isSelected)
                {
                    using var p = DeskStyle.Rounded(rowRect, 6);
                    using var fill = new SolidBrush(isHover ? DeskStyle.SurfaceHover : DeskStyle.SuccessBg);
                    g.FillPath(fill, p);
                }
                if (isSelected)
                {
                    using var bar = new SolidBrush(DeskStyle.Accent);
                    g.FillRectangle(bar, rowRect.X + 4, rowRect.Y + 7, 3, rowRect.Height - 14);
                }
                var textRect = new Rectangle(rowRect.X + 14, rowRect.Y, Math.Max(20, rowRect.Width - 22), rowRect.Height);
                TextRenderer.DrawText(g, labels[idx], isSelected ? DeskStyle.BodyStrong : DeskStyle.Body,
                    textRect, isSelected ? DeskStyle.Accent : DeskStyle.Text,
                    TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
            }

            if (hasScroll)
            {
                var trackH = ClientSize.Height - 12;
                var thumbH = Math.Max(24, (int)(trackH * (visibleRows / (double)labels.Length)));
                var maxScroll = Math.Max(1, labels.Length - visibleRows);
                var thumbY = 6 + (int)((trackH - thumbH) * (scrollOffset / (double)maxScroll));
                using var thumb = new SolidBrush(DeskStyle.LineStrong);
                using var tp = DeskStyle.Rounded(new Rectangle(ClientSize.Width - 8, thumbY, 4, thumbH), 2);
                g.FillPath(thumb, tp);
            }

            using var border = new Pen(DeskStyle.LineStrong, 1f);
            g.DrawRectangle(border, 0, 0, ClientSize.Width - 1, ClientSize.Height - 1);
        }
    }
}

internal sealed class DeskSegmented : Control
{
    private readonly string[] labels;
    private readonly int[] measuredWidths;
    private int selectedIndex;
    private int hoverIndex = -1;

    internal event EventHandler? SelectedIndexChanged;

    private readonly Motion motion = new();

    protected override void Dispose(bool disposing)
    {
        if (disposing) motion.Dispose();
        base.Dispose(disposing);
    }

    internal DeskSegmented(string[] labels, int initial = 0, int height = 38, int uniformWidth = 0)
    {
        this.labels = labels;
        measuredWidths = labels.Select(l => uniformWidth > 0 ? DeskStyle.S(uniformWidth) : Math.Max(DeskStyle.S(74), TextRenderer.MeasureText(l, DeskStyle.BodyStrong).Width + DeskStyle.S(32))).ToArray();
        selectedIndex = Math.Clamp(initial, 0, Math.Max(0, labels.Length - 1));
        Height = DeskStyle.S(height);
        Width = measuredWidths.Sum() + DeskStyle.S(6);
        motion.Snap(selectedIndex);
        Cursor = Cursors.Hand;
        TabStop = true;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal int SelectedIndex
    {
        get => selectedIndex;
        set
        {
            var clamped = Math.Clamp(value, 0, Math.Max(0, labels.Length - 1));
            if (selectedIndex == clamped) return;
            selectedIndex = clamped;
            motion.To(this, clamped);
            Invalidate();
            SelectedIndexChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private Rectangle SegmentRect(int i)
    {
        var pad = DeskStyle.S(3);
        var innerW = Math.Max(1, Width - pad * 2);
        var totalMeasured = Math.Max(1, measuredWidths.Sum());
        var prefix = 0;
        for (var k = 0; k < i; k++) prefix += measuredWidths[k];
        var x = pad + (int)Math.Round(prefix * (innerW / (double)totalMeasured));
        var nextX = i == labels.Length - 1
            ? Width - pad
            : pad + (int)Math.Round((prefix + measuredWidths[i]) * (innerW / (double)totalMeasured));
        return new Rectangle(x, pad, Math.Max(1, nextX - x), Height - pad * 2);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        var next = -1;
        for (var i = 0; i < labels.Length; i++)
            if (SegmentRect(i).Contains(e.Location)) { next = i; break; }
        if (next != hoverIndex) { hoverIndex = next; Invalidate(); }
        base.OnMouseMove(e);
    }

    protected override void OnMouseLeave(EventArgs e) { hoverIndex = -1; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
    protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }
    protected override void OnEnabledChanged(EventArgs e) { Invalidate(); base.OnEnabledChanged(e); }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (!Enabled || e.Button != MouseButtons.Left) return;
        for (var i = 0; i < labels.Length; i++)
            if (SegmentRect(i).Contains(e.Location)) { SelectedIndex = i; break; }
        base.OnMouseDown(e);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.Clear(Parent?.BackColor ?? DeskStyle.Surface);
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        var outer = Rectangle.Inflate(ClientRectangle, -1, -1);
        if (outer.Width <= 4 || outer.Height <= 4) return;
        using var outerPath = DeskStyle.Rounded(outer, 8);
        using var outerBg = new SolidBrush(DeskStyle.Field);
        using var outerPen = new Pen(Focused ? DeskStyle.Blue : DeskStyle.Line, 1f);
        e.Graphics.FillPath(outerBg, outerPath);
        e.Graphics.DrawPath(outerPen, outerPath);

        for (var i = 0; i < labels.Length; i++)
        {
            var r = SegmentRect(i);
            var isSel = i == selectedIndex;
            if (isSel || (Enabled && i == hoverIndex))
            {
                var highlight = r;
                if (isSel && motion.Value != selectedIndex)
                {
                    var k = Math.Clamp((int)motion.Value, 0, labels.Length - 1);
                    var a = SegmentRect(k);
                    var b = SegmentRect(Math.Min(labels.Length - 1, k + 1));
                    highlight.X = a.X + (int)Math.Round((b.X - a.X) * (motion.Value - k));
                    highlight.Width = a.Width + (int)Math.Round((b.Width - a.Width) * (motion.Value - k));
                }
                using var segPath = DeskStyle.Rounded(highlight, 6);
                using var fill = new SolidBrush(isSel
                    ? (Enabled ? DeskStyle.SurfaceHover : DeskStyle.Surface)
                    : DeskStyle.Surface);
                e.Graphics.FillPath(fill, segPath);
                if (isSel)
                {
                    using var border = new Pen(Enabled ? DeskStyle.LineStrong : DeskStyle.Line, 1f);
                    e.Graphics.DrawPath(border, segPath);
                }
            }
            var fg = !Enabled ? DeskStyle.Disabled : isSel ? DeskStyle.Accent : DeskStyle.Muted;
            TextRenderer.DrawText(e.Graphics, labels[i], isSel ? DeskStyle.BodyStrong : DeskStyle.Body, r, fg,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
        }
    }
}

internal sealed class DeskProgressBar : Control
{
    private int thousandths;
    private Color? customColor;

    internal DeskProgressBar()
    {
        Height = DeskStyle.S(8);
        SetStyle(ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
    }

    internal void Set(int value, bool working, Color? overrideColor = null)
    {
        var clamped = Math.Clamp(value, 0, 1000);
        var color = overrideColor ?? (working ? DeskStyle.Accent : DeskStyle.Blue);
        if (thousandths == clamped && customColor == color) return;
        thousandths = clamped;
        customColor = color;
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.Clear(Parent?.BackColor ?? DeskStyle.Surface);
        if (Width < 4 || Height < 2) return;
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        var rect = new Rectangle(0, 0, Width - 1, Height - 1);
        using var trackPath = DeskStyle.Rounded(rect, Height / 2);
        using var track = new SolidBrush(DeskStyle.Line);
        e.Graphics.FillPath(track, trackPath);
        var fillW = Math.Clamp((int)(Width * (thousandths / 1000d)), 0, Width);
        if (fillW < 3) return;
        var fillRect = new Rectangle(0, 0, fillW - 1, Height - 1);
        using var fillPath = DeskStyle.Rounded(fillRect, Height / 2);
        using var fg = new SolidBrush(customColor ?? DeskStyle.Accent);
        e.Graphics.FillPath(fg, fillPath);
    }
}

internal sealed class DeskCard : Panel
{
    internal DeskCard()
    {
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.Clear(Parent?.BackColor ?? DeskStyle.Background);
        var bounds = Rectangle.Inflate(ClientRectangle, -1, -1);
        if (bounds.Width < 2 || bounds.Height < 2) return;
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        using var shape = DeskStyle.Rounded(bounds, 12);
        using var fill = new SolidBrush(DeskStyle.Surface);
        using var stroke = new Pen(DeskStyle.Line, 1f);
        e.Graphics.FillPath(fill, shape);
        e.Graphics.DrawPath(stroke, shape);
    }
}

internal enum BannerKind { Info, Warning, Danger, Success }

internal sealed class DeskBanner : Panel
{
    private readonly Label textLabel;
    private readonly DeskButton actionButton;
    private BannerKind kind;
    private Action? onAction;

    internal DeskBanner()
    {
        Height = DeskStyle.S(50);
        Padding = DeskStyle.Pad(16, 8, 12, 8);
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        textLabel = new Label
        {
            AutoSize = false,
            AutoEllipsis = true,
            Font = DeskStyle.Body,
            TextAlign = ContentAlignment.MiddleLeft,
            BackColor = Color.Transparent,
            Dock = DockStyle.Fill
        };
        actionButton = new DeskButton("", ButtonVariant.Secondary)
        {
            Size = DeskStyle.Sz(128, 34),
            Dock = DockStyle.Right,
            Visible = false
        };
        actionButton.Click += (_, _) => onAction?.Invoke();
        Controls.Add(textLabel);
        Controls.Add(actionButton);
        Visible = false;
    }

    internal void ShowBanner(BannerKind kind, string text, string? actionText = null, Action? action = null)
    {
        this.kind = kind;
        textLabel.Text = text;
        textLabel.ForeColor = DeskStyle.Text;
        onAction = action;
        if (!string.IsNullOrEmpty(actionText) && action is not null)
        {
            actionButton.Text = actionText;
            var measured = TextRenderer.MeasureText(actionText, DeskStyle.BodyStrong).Width + DeskStyle.S(30);
            actionButton.Width = Math.Clamp(measured, DeskStyle.S(102), DeskStyle.S(200));
            actionButton.Visible = true;
        }
        else actionButton.Visible = false;
        Visible = true;
        Invalidate();
    }

    internal void Clear() => Visible = false;

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.Clear(Parent?.BackColor ?? DeskStyle.Surface);
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        var rect = Rectangle.Inflate(ClientRectangle, -1, -1);
        if (rect.Width < 4 || rect.Height < 4) return;
        var (bg, accent) = kind switch
        {
            BannerKind.Warning => (DeskStyle.WarningBg, DeskStyle.Warning),
            BannerKind.Danger => (DeskStyle.DangerBg, DeskStyle.Danger),
            BannerKind.Success => (DeskStyle.SuccessBg, DeskStyle.Accent),
            _ => (DeskStyle.SurfaceHover, DeskStyle.Blue)
        };
        using var path = DeskStyle.Rounded(rect, 8);
        using var fill = new SolidBrush(bg);
        using var border = new Pen(accent, 1f);
        e.Graphics.FillPath(fill, path);
        e.Graphics.DrawPath(border, path);
        using var stripe = new SolidBrush(accent);
        e.Graphics.FillRectangle(stripe, rect.Left + 2, rect.Top + 6, 3, Math.Max(8, rect.Height - 12));
    }
}

internal sealed class DeskIconButton : Button
{
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal string IconGlyph { get; set; }
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal bool Active { get; set; }
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal bool DangerHover { get; set; }

    private bool hovered;
    private bool pressed;

    internal DeskIconButton(string glyph, string accessibleName, int sizeDip = 32)
    {
        IconGlyph = glyph;
        AccessibleName = accessibleName;
        Size = DeskStyle.Sz(sizeDip, sizeDip);
        FlatStyle = FlatStyle.Flat;
        FlatAppearance.BorderSize = 0;
        Cursor = Cursors.Hand;
        TabStop = true;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint, true);
    }

    protected override void OnMouseEnter(EventArgs e) { hovered = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { hovered = false; pressed = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnMouseDown(MouseEventArgs e) { pressed = true; Invalidate(); base.OnMouseDown(e); }
    protected override void OnMouseUp(MouseEventArgs e) { pressed = false; Invalidate(); base.OnMouseUp(e); }
    protected override void OnEnabledChanged(EventArgs e)
    {
        Cursor = Enabled ? Cursors.Hand : Cursors.Default;
        Invalidate();
        base.OnEnabledChanged(e);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var parentBg = Parent?.BackColor ?? DeskStyle.Field;
        e.Graphics.Clear(parentBg);
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        var rect = Rectangle.Inflate(ClientRectangle, -1, -1);
        if (rect.Width < 4 || rect.Height < 4) return;

        Color bg = parentBg;
        Color fg;
        if (!Enabled)
        {
            fg = DeskStyle.Disabled;
        }
        else if (Active)
        {
            bg = hovered ? DeskStyle.SurfaceHover : DeskStyle.SuccessBg;
            fg = DeskStyle.Accent;
        }
        else if (hovered)
        {
            bg = DangerHover ? DeskStyle.DangerBg : DeskStyle.SurfaceHover;
            fg = DangerHover ? DeskStyle.Danger : DeskStyle.Text;
        }
        else
        {
            fg = DeskStyle.Muted;
        }
        if (pressed && Enabled) bg = ControlPaint.Dark(bg, 0.04f);

        if (bg != parentBg)
        {
            using var path = DeskStyle.Rounded(rect, DeskStyle.S(7));
            using var fill = new SolidBrush(bg);
            e.Graphics.FillPath(fill, path);
        }
        TextRenderer.DrawText(e.Graphics, IconGlyph, DeskStyle.GlyphSmall, ClientRectangle, fg,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix |
            TextFormatFlags.SingleLine | TextFormatFlags.NoPadding | TextFormatFlags.NoClipping);
    }
}

internal sealed record GridDeviceItem(
    string Pin,
    string Name,
    bool IsSelf,
    PeerLinkStatus Status,
    bool ActiveFocus = false);

/// <summary>
/// Interactive 3x4 drag-and-drop multi-device screen topology grid (supports up to 12 peer devices).
/// Displays PowerToys-style color-coded live connection status per device + legend directly on the grid.
/// </summary>
internal sealed class ScreenGridVisual : Control
{
    private readonly Dictionary<string, GridDeviceItem> devices = new(StringComparer.OrdinalIgnoreCase);
    private DeviceTopology topology = DeviceTopology.Empty;
    private bool locked;
    private int lastStateHash;
    private string? draggingPin;
    private Point dragCursor;
    private GridSlot? hoverCell;
    private GridSlot? dragOrigin;

    internal event Action<DeviceTopology>? TopologyEdited;

    internal ScreenGridVisual()
    {
        Height = DeskStyle.S(306);
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
    }

    internal void UpdateState(DeviceTopology topo, IEnumerable<GridDeviceItem> items, bool isLocked)
    {
        var list = items as IReadOnlyList<GridDeviceItem> ?? items.ToArray();
        var hc = new HashCode();
        hc.Add(topo.Revision);
        hc.Add(isLocked);
        hc.Add(list.Count);
        foreach (var item in list)
        {
            hc.Add(item.Pin, StringComparer.OrdinalIgnoreCase);
            hc.Add(item.Name);
            hc.Add(item.IsSelf);
            hc.Add(item.Status);
            hc.Add(item.ActiveFocus);
            if (topo.Positions.TryGetValue(item.Pin, out var slot))
            {
                hc.Add(slot.Row);
                hc.Add(slot.Col);
            }
        }
        var nextHash = hc.ToHashCode();
        if (nextHash == lastStateHash && devices.Count == list.Count) return;
        lastStateHash = nextHash;

        topology = topo;
        locked = isLocked;
        devices.Clear();
        foreach (var item in list) devices[item.Pin] = item;
        Invalidate();
    }

    private Rectangle CellRect(int row, int col)
    {
        var padX = DeskStyle.S(12);
        var padTop = DeskStyle.S(8);
        var footerH = DeskStyle.S(54);
        var gapX = DeskStyle.S(14);
        var gapY = DeskStyle.S(12);
        var availW = Math.Max(DeskStyle.S(240), Width - padX * 2);
        var availH = Math.Max(DeskStyle.S(160), Height - padTop - footerH);
        var cellW = (availW - gapX * (DeviceTopology.Cols - 1)) / DeviceTopology.Cols;
        var cellH = (availH - gapY * (DeviceTopology.Rows - 1)) / DeviceTopology.Rows;
        return new Rectangle(padX + col * (cellW + gapX), padTop + row * (cellH + gapY), cellW, cellH);
    }

    private GridSlot? HitTestCell(Point pt)
    {
        for (var r = 0; r < DeviceTopology.Rows; r++)
            for (var c = 0; c < DeviceTopology.Cols; c++)
                if (CellRect(r, c).Contains(pt))
                    return new GridSlot(r, c);
        return null;
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left && HitTestCell(e.Location) is { } slot &&
            topology.DeviceAt(slot.Row, slot.Col) is { } pin)
        {
            draggingPin = pin;
            dragOrigin = slot;
            dragCursor = e.Location;
            hoverCell = slot;
            Capture = true;
            Cursor = Cursors.SizeAll;
            Invalidate();
        }
        base.OnMouseDown(e);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        var hit = HitTestCell(e.Location);
        if (draggingPin is not null)
        {
            dragCursor = e.Location;
            hoverCell = hit;
            Invalidate();
        }
        else
        {
            var overDevice = hit is { } s && topology.DeviceAt(s.Row, s.Col) is not null;
            Cursor = overDevice ? Cursors.SizeAll : Cursors.Default;
            if (hoverCell != hit) { hoverCell = hit; Invalidate(); }
        }
        base.OnMouseMove(e);
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        if (draggingPin is null) { hoverCell = null; Invalidate(); }
        base.OnMouseLeave(e);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        if (draggingPin is { } pin)
        {
            var drop = HitTestCell(e.Location);
            draggingPin = null;
            dragOrigin = null;
            Capture = false;
            Cursor = Cursors.Default;
            if (drop is { } target)
            {
                var updated = topology.MoveOrSwap(pin, target.Row, target.Col);
                if (updated.Revision != topology.Revision)
                {
                    topology = updated;
                    TopologyEdited?.Invoke(updated);
                }
            }
            Invalidate();
        }
        base.OnMouseUp(e);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Parent?.BackColor ?? DeskStyle.Surface);
        g.SmoothingMode = SmoothingMode.AntiAlias;

        // 1. Draw color-coded connection seams between all adjacent occupied devices (Left/Right & Top/Bottom)
        for (var r = 0; r < DeviceTopology.Rows; r++)
        {
            for (var c = 0; c < DeviceTopology.Cols; c++)
            {
                var pin = topology.DeviceAt(r, c);
                if (pin is null || !devices.TryGetValue(pin, out var dev)) continue;
                var rect = CellRect(r, c);
                if (c + 1 < DeviceTopology.Cols && topology.DeviceAt(r, c + 1) is { } rPin && devices.TryGetValue(rPin, out var rDev))
                {
                    var rightRect = CellRect(r, c + 1);
                    var (seamColor, dashed) = SeamStyle(dev, rDev, locked);
                    var midX = (rect.Right + rightRect.Left) / 2;
                    using var pen = new Pen(seamColor, dashed ? 1.8f : 2.4f) { DashStyle = dashed ? DashStyle.Dot : DashStyle.Solid };
                    g.DrawLine(pen, midX, rect.Top + DeskStyle.S(12), midX, rect.Bottom - DeskStyle.S(12));
                }
                if (r + 1 < DeviceTopology.Rows && topology.DeviceAt(r + 1, c) is { } bPin && devices.TryGetValue(bPin, out var bDev))
                {
                    var botRect = CellRect(r + 1, c);
                    var (seamColor, dashed) = SeamStyle(dev, bDev, locked);
                    var midY = (rect.Bottom + botRect.Top) / 2;
                    using var pen = new Pen(seamColor, dashed ? 1.8f : 2.4f) { DashStyle = dashed ? DashStyle.Dot : DashStyle.Solid };
                    g.DrawLine(pen, rect.Left + DeskStyle.S(18), midY, rect.Right - DeskStyle.S(18), midY);
                }
            }
        }

        // 2. Draw all 3x4 cells
        for (var r = 0; r < DeviceTopology.Rows; r++)
        {
            for (var c = 0; c < DeviceTopology.Cols; c++)
            {
                var rect = CellRect(r, c);
                var slot = new GridSlot(r, c);
                var pin = topology.DeviceAt(r, c);
                var isTarget = draggingPin is not null && hoverCell == slot;

                if (pin is not null && devices.TryGetValue(pin, out var dev) &&
                    !string.Equals(pin, draggingPin, StringComparison.OrdinalIgnoreCase))
                {
                    DrawTile(g, rect, dev, isHovered: hoverCell == slot && draggingPin is null, isDropTarget: isTarget, locked: locked);
                }
                else
                {
                    using var path = DeskStyle.Rounded(rect, DeskStyle.S(10));
                    using var bg = new SolidBrush(isTarget ? DeskStyle.SuccessBg : DeskStyle.Field);
                    using var pen = new Pen(isTarget ? DeskStyle.Accent : DeskStyle.Line, isTarget ? 1.5f : 1f)
                        { DashStyle = DashStyle.Dash };
                    g.FillPath(bg, path);
                    g.DrawPath(pen, path);
                    if (isTarget)
                    {
                        TextRenderer.DrawText(g, "放置于此", DeskStyle.Small, rect, DeskStyle.Accent,
                            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
                    }
                }
            }
        }

        // 3. Draw floating dragged tile following cursor
        if (draggingPin is not null && devices.TryGetValue(draggingPin, out var dragged))
        {
            var sample = CellRect(0, 0);
            var ghost = new Rectangle(dragCursor.X - sample.Width / 2, dragCursor.Y - sample.Height / 2, sample.Width, sample.Height);
            DrawTile(g, ghost, dragged, isHovered: true, isDropTarget: true, locked: locked);
        }

        // 4. PowerToys-style color legend + concise drag hint
        DrawLegendRow(g, Height - DeskStyle.S(48));
        var hint = locked
            ? $"已锁定键鼠在本机（穿屏已暂停） · 当前 {devices.Count}/12 台设备"
            : $"拖动设备块即可调整上下左右相邻位置，所有在线设备自动同步 · 当前 {devices.Count}/12 台设备";
        TextRenderer.DrawText(g, hint, DeskStyle.Small,
            new Rectangle(0, Height - DeskStyle.S(24), Width, DeskStyle.S(22)),
            locked ? DeskStyle.Warning : DeskStyle.Muted,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
    }

    private static (Color Color, bool Dashed) SeamStyle(GridDeviceItem a, GridDeviceItem b, bool isLocked)
    {
        if (isLocked) return (DeskStyle.Warning, true);
        var aUp = a.IsSelf || a.Status == PeerLinkStatus.Connected;
        var bUp = b.IsSelf || b.Status == PeerLinkStatus.Connected;
        if (aUp && bUp) return (DeskStyle.Accent, false);
        if (a.Status == PeerLinkStatus.Failed || b.Status == PeerLinkStatus.Failed) return (DeskStyle.Danger, true);
        if (a.Status is PeerLinkStatus.Connecting or PeerLinkStatus.Reconnecting ||
            b.Status is PeerLinkStatus.Connecting or PeerLinkStatus.Reconnecting)
            return (DeskStyle.Warning, true);
        return (DeskStyle.LineStrong, true);
    }

    private void DrawLegendRow(Graphics g, int y)
    {
        (Color Dot, string Label)[] legend =
        [
            (DeskStyle.Blue, "本机"),
            (DeskStyle.Accent, "已连接"),
            (DeskStyle.Warning, "连接 / 重连中"),
            (DeskStyle.Muted, "未连接"),
            (DeskStyle.Danger, "连接失败")
        ];
        var dotD = DeskStyle.S(8);
        var gapDotText = DeskStyle.S(6);
        var gapItem = DeskStyle.S(20);
        var widths = new int[legend.Length];
        var totalW = 0;
        for (var i = 0; i < legend.Length; i++)
        {
            widths[i] = dotD + gapDotText + TextRenderer.MeasureText(legend[i].Label, DeskStyle.Small).Width;
            totalW += widths[i] + (i > 0 ? gapItem : 0);
        }
        var x = Math.Max(DeskStyle.S(12), (Width - totalW) / 2);
        var rowH = DeskStyle.S(22);
        for (var i = 0; i < legend.Length; i++)
        {
            using var brush = new SolidBrush(legend[i].Dot);
            g.FillEllipse(brush, x, y + (rowH - dotD) / 2, dotD, dotD);
            var txtX = x + dotD + gapDotText;
            var txtW = widths[i] - dotD - gapDotText + DeskStyle.S(4);
            TextRenderer.DrawText(g, legend[i].Label, DeskStyle.Small, new Rectangle(txtX, y, txtW, rowH),
                DeskStyle.Muted, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
            x += widths[i] + gapItem;
        }
    }

    private static void DrawTile(Graphics g, Rectangle rect, GridDeviceItem dev, bool isHovered, bool isDropTarget, bool locked)
    {
        using var path = DeskStyle.Rounded(rect, DeskStyle.S(10));
        var selfBlueTint = DeskStyle.IsDark ? Color.FromArgb(24, 42, 66) : Color.FromArgb(232, 242, 255);

        Color bgCol;
        Color borderCol;
        Color statusCol;
        string statusText;
        float borderWidth;
        var dashedBorder = false;

        if (dev.IsSelf)
        {
            bgCol = isDropTarget ? DeskStyle.SuccessBg : selfBlueTint;
            borderCol = locked ? DeskStyle.Warning : DeskStyle.Blue;
            statusCol = locked ? DeskStyle.Warning : DeskStyle.Blue;
            statusText = locked ? "● 本机（已锁定）" : "● 本机在线";
            borderWidth = 1.8f;
        }
        else
        {
            switch (dev.Status)
            {
                case PeerLinkStatus.Connected:
                    bgCol = isDropTarget ? DeskStyle.SuccessBg : (isHovered ? DeskStyle.SurfaceHover : DeskStyle.SuccessBg);
                    borderCol = DeskStyle.Accent;
                    statusCol = DeskStyle.Accent;
                    statusText = dev.ActiveFocus ? "⇄ 跨屏控制中" : "● 已连接";
                    borderWidth = dev.ActiveFocus ? 2.1f : 1.7f;
                    break;
                case PeerLinkStatus.Connecting:
                case PeerLinkStatus.Reconnecting:
                    bgCol = isDropTarget ? DeskStyle.SuccessBg : DeskStyle.WarningBg;
                    borderCol = DeskStyle.Warning;
                    statusCol = DeskStyle.Warning;
                    statusText = dev.Status == PeerLinkStatus.Connecting ? "◐ 连接中…" : "◐ 重连中…";
                    borderWidth = 1.4f;
                    dashedBorder = true;
                    break;
                case PeerLinkStatus.Failed:
                    bgCol = isDropTarget ? DeskStyle.SuccessBg : DeskStyle.DangerBg;
                    borderCol = DeskStyle.Danger;
                    statusCol = DeskStyle.Danger;
                    statusText = "✕ 连接失败";
                    borderWidth = 1.4f;
                    break;
                default:
                    bgCol = isDropTarget ? DeskStyle.SuccessBg : (isHovered ? DeskStyle.SurfaceHover : DeskStyle.Field);
                    borderCol = isDropTarget ? DeskStyle.Accent : DeskStyle.LineStrong;
                    statusCol = DeskStyle.Muted;
                    statusText = "○ 未连接";
                    borderWidth = 1.1f;
                    break;
            }
        }

        using var bg = new SolidBrush(bgCol);
        using var pen = new Pen(borderCol, borderWidth) { DashStyle = dashedBorder ? DashStyle.Dash : DashStyle.Solid };
        g.FillPath(bg, path);
        g.DrawPath(pen, path);

        var padX = DeskStyle.S(10);
        var titleRect = new Rectangle(rect.Left + padX, rect.Top + DeskStyle.S(11), rect.Width - padX * 2, DeskStyle.S(24));
        var subRect = new Rectangle(rect.Left + padX, rect.Top + DeskStyle.S(36), rect.Width - padX * 2, DeskStyle.S(20));
        TextRenderer.DrawText(g, dev.Name, DeskStyle.BodyStrong, titleRect, DeskStyle.Text,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine);
        TextRenderer.DrawText(g, statusText, DeskStyle.Small, subRect, statusCol,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
    }
}
