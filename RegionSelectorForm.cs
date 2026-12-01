using System.Drawing;
using Forms = System.Windows.Forms;

namespace RouletteTracker;

internal sealed class RegionSelectorForm : Forms.Form
{
    private Point start;
    private Point current;
    private bool dragging;
    public Rectangle? SelectedRegion { get; private set; }

    public RegionSelectorForm()
    {
        var bounds = Forms.Screen.PrimaryScreen?.Bounds ?? new Rectangle(0, 0, 1280, 720);
        Bounds = bounds;
        FormBorderStyle = Forms.FormBorderStyle.None;
        StartPosition = Forms.FormStartPosition.Manual;
        TopMost = true;
        ShowInTaskbar = false;
        DoubleBuffered = true;
        BackColor = Color.Black;
        Opacity = 0.35;
        Cursor = Forms.Cursors.Cross;
        KeyPreview = true;
        KeyDown += (_, e) => { if (e.KeyCode == Forms.Keys.Escape) { DialogResult = Forms.DialogResult.Cancel; Close(); } };
        MouseDown += (_, e) =>
        {
            if (e.Button != Forms.MouseButtons.Left) return;
            start = PointToScreen(e.Location);
            current = start;
            dragging = true;
            Invalidate();
        };
        MouseMove += (_, e) =>
        {
            if (!dragging) return;
            current = PointToScreen(e.Location);
            Invalidate();
        };
        MouseUp += (_, e) =>
        {
            if (!dragging || e.Button != Forms.MouseButtons.Left) return;
            current = PointToScreen(e.Location);
            dragging = false;
            SelectedRegion = MakeRectangle(start, current);
            DialogResult = Forms.DialogResult.OK;
            Close();
        };
    }

    protected override void OnPaint(Forms.PaintEventArgs e)
    {
        base.OnPaint(e);
        using var pen = new Pen(Color.Lime, 3);
        using var brush = new SolidBrush(Color.White);
        e.Graphics.DrawString("拖动框选菱形中央的号码文字，按 Esc 取消", Font, brush, 20, 20);
        if (dragging)
        {
            var rect = MakeRectangle(start, current);
            rect.Offset(-Bounds.X, -Bounds.Y);
            e.Graphics.DrawRectangle(pen, rect);
        }
    }

    private static Rectangle MakeRectangle(Point a, Point b)
        => Rectangle.FromLTRB(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Max(a.X, b.X), Math.Max(a.Y, b.Y));
}
