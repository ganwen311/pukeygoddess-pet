using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace FxePet.UI;

/// <summary>
/// Sleek dark-charcoal & sakura-pink renderer for WinForms ContextMenuStrip (zero external dependencies).
/// </summary>
internal sealed class DarkPinkMenuRenderer : ToolStripProfessionalRenderer
{
    private static readonly Color BgColor = Color.FromArgb(29, 29, 37);
    private static readonly Color BorderColor = Color.FromArgb(56, 56, 72);
    private static readonly Color HoverFillColor = Color.FromArgb(62, 40, 52);
    private static readonly Color HoverBorderColor = Color.FromArgb(217, 107, 140);
    private static readonly Color AccentPink = Color.FromArgb(247, 168, 190);
    private static readonly Color TextNormal = Color.FromArgb(236, 236, 242);
    private static readonly Color TextHover = Color.FromArgb(255, 242, 246);
    private static readonly Color SeparatorColor = Color.FromArgb(50, 50, 64);

    public DarkPinkMenuRenderer() : base(new DarkPinkColorTable())
    {
        RoundedEdges = true;
    }

    protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
    {
        using var brush = new SolidBrush(BgColor);
        e.Graphics.FillRectangle(brush, e.AffectedBounds);
    }

    protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
    {
        var r = new Rectangle(0, 0, e.ToolStrip.Width - 1, e.ToolStrip.Height - 1);
        using var pen = new Pen(BorderColor, 1f);
        e.Graphics.DrawRectangle(pen, r);
    }

    protected override void OnRenderImageMargin(ToolStripRenderEventArgs e)
    {
        // Keep unified dark background (no bright light-grey Win98 left margin strip)
        using var brush = new SolidBrush(BgColor);
        e.Graphics.FillRectangle(brush, e.AffectedBounds);
    }

    protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;

        var rect = new Rectangle(5, 1, e.Item.Width - 10, e.Item.Height - 2);
        if (e.Item.Selected && e.Item.Enabled)
        {
            using var path = CreateRoundedRect(rect, 5);
            using var fill = new SolidBrush(HoverFillColor);
            using var pen = new Pen(HoverBorderColor, 1f);
            g.FillPath(fill, path);
            g.DrawPath(pen, path);
        }
    }

    protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
    {
        e.TextColor = (e.Item.Selected && e.Item.Enabled) ? TextHover : TextNormal;
        base.OnRenderItemText(e);
    }

    protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;

        var r = e.ImageRectangle;
        var box = new Rectangle(r.X + 2, r.Y + 2, Math.Max(12, r.Width - 4), Math.Max(12, r.Height - 4));
        using var path = CreateRoundedRect(box, 4);
        using var fill = new SolidBrush(HoverBorderColor);
        g.FillPath(fill, path);

        // Crisp white checkmark inside sakura-pink badge
        using var checkPen = new Pen(Color.White, 1.8f)
        {
            StartCap = LineCap.Round,
            EndCap = LineCap.Round,
            LineJoin = LineJoin.Round
        };
        float x = box.X;
        float y = box.Y;
        float w = box.Width;
        float h = box.Height;
        g.DrawLines(checkPen, new[]
        {
            new PointF(x + w * 0.24f, y + h * 0.52f),
            new PointF(x + w * 0.44f, y + h * 0.72f),
            new PointF(x + w * 0.78f, y + h * 0.30f)
        });
    }

    protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
    {
        int y = e.Item.Height / 2;
        using var pen = new Pen(SeparatorColor, 1f);
        e.Graphics.DrawLine(pen, 10, y, e.Item.Width - 10, y);
    }

    private static GraphicsPath CreateRoundedRect(Rectangle bounds, int radius)
    {
        int d = radius * 2;
        var path = new GraphicsPath();
        path.AddArc(bounds.X, bounds.Y, d, d, 180, 90);
        path.AddArc(bounds.Right - d, bounds.Y, d, d, 270, 90);
        path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
        path.AddArc(bounds.X, bounds.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    private sealed class DarkPinkColorTable : ProfessionalColorTable
    {
        public override Color ToolStripDropDownBackground => BgColor;
        public override Color ImageMarginGradientBegin => BgColor;
        public override Color ImageMarginGradientMiddle => BgColor;
        public override Color ImageMarginGradientEnd => BgColor;
        public override Color MenuBorder => BorderColor;
        public override Color MenuItemBorder => HoverBorderColor;
        public override Color MenuItemSelected => HoverFillColor;
        public override Color SeparatorDark => SeparatorColor;
        public override Color SeparatorLight => SeparatorColor;
        public override Color CheckBackground => AccentPink;
    }
}
