namespace LanDesk;

// A timer exists only during a transition. No idle frame loop or cross-thread painting.
internal sealed class Motion : IDisposable
{
    private System.Windows.Forms.Timer? timer;
    internal double Value { get; private set; }

    internal void Snap(double value)
    {
        Dispose();
        Value = value;
    }

    internal void To(Control owner, int target)
    {
        if (!owner.IsHandleCreated || !owner.Visible || !DeskStyle.MotionEnabled) { Snap(target); return; }
        Dispose();
        var from = Value;
        var start = Environment.TickCount64;
        timer = new() { Interval = 15 };
        timer.Tick += (_, _) =>
        {
            var t = Math.Clamp((Environment.TickCount64 - start) / 135d, 0, 1);
            Value = target + (from - target) * Math.Pow(1 - t, 3);
            if (t >= 1 || !owner.Visible || !DeskStyle.Animations) Snap(target);
            if (!owner.IsDisposed) owner.Invalidate();
        };
        timer.Start();
    }

    public void Dispose()
    {
        timer?.Dispose();
        timer = null;
    }
}

internal sealed class TrayTheme(ThemePalette p) : ProfessionalColorTable
{
    public static void Apply(ContextMenuStrip menu)
    {
        menu.ShowImageMargin = false;
        menu.ShowCheckMargin = true;
        var palette = DeskStyle.TrayPalette();
        menu.Renderer = SystemInformation.HighContrast ? new ToolStripSystemRenderer() :
            new TextMenuRenderer(palette) { RoundedEdges = false };
        menu.BackColor = SystemInformation.HighContrast ? SystemColors.Menu : palette.Surface;
        foreach (ToolStripItem item in menu.Items)
            item.ForeColor = SystemInformation.HighContrast ? SystemColors.MenuText : palette.Text;
    }

    public override Color ToolStripDropDownBackground => p.Surface;
    public override Color ImageMarginGradientBegin => p.Surface;
    public override Color ImageMarginGradientMiddle => p.Surface;
    public override Color ImageMarginGradientEnd => p.Surface;
    public override Color MenuItemSelected => p.SurfaceHover;
    public override Color MenuItemBorder => p.SurfaceHover;
    public override Color MenuBorder => p.Line;
    public override Color SeparatorDark => p.Line;
    public override Color SeparatorLight => p.Surface;
    private sealed class TextMenuRenderer(ThemePalette palette) : ToolStripProfessionalRenderer(new TrayTheme(palette))
    {
        protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
        {
            using var brush = new SolidBrush(e.Item.Selected && e.Item.Enabled ? palette.SurfaceHover : palette.Surface);
            e.Graphics.FillRectangle(brush, new Rectangle(Point.Empty, e.Item.Size));
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = e.Item.Enabled ? palette.Text : palette.Muted;
            TextRenderer.DrawText(e.Graphics, e.Text, e.TextFont, e.TextRectangle, e.TextColor, e.TextFormat);
        }

        protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
        {
            // Use the native check column, with no image, badge or selected image frame.
            var rect = e.ImageRectangle;
            rect.Y = 0;
            rect.Height = e.Item.Height;
            TextRenderer.DrawText(e.Graphics, "✓", e.Item.Font, rect, palette.Text,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter |
                TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
        }
    }
}
