using System;
using System.ComponentModel;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace Clicky;

// Keep native tray placement, dismissal, accessibility and keyboard navigation.
internal sealed class TrayMenu : ContextMenuStrip
{
    // Segoe Fluent Icons code points, drawn by MenuRenderer for items without an image.
    private const string PauseGlyph = "\uE769", ResumeGlyph = "\uE768", SettingsGlyph = "\uE713", QuitGlyph = "\uE7E8";
    private readonly ToolStripMenuItem open, pause;
    private readonly MenuRenderer glide = new();
    // The Windows 11 menu text size; 10.5 pt with 32 px rows read as oversized next to native menus.
    private readonly Font menuFont = new("Segoe UI Variable Text", 9f);
    private readonly Bitmap mascot;

    internal TrayMenu(Icon? icon, Action show, Action togglePause, Action settings, Action quit)
    {
        Font = menuFont;
        mascot = (icon ?? SystemIcons.Application).ToBitmap();
        open = new ToolStripMenuItem("Show Glide", mascot, (_, _) => show());
        pause = new ToolStripMenuItem("Pause Glide", null, (_, _) => togglePause()) { Tag = PauseGlyph };
        Items.Add(open);
        Items.Add(pause);
        Items.Add(new ToolStripMenuItem("Settings", null, (_, _) => settings()) { Tag = SettingsGlyph });
        Items.Add(new ToolStripSeparator());
        Items.Add(new ToolStripMenuItem("Quit Glide", null, (_, _) => quit()) { Tag = QuitGlyph });
        ApplyTheme();
    }

    // The global shortcut is already registered by Shortcuts.
    internal void SetShortcut(string? shortcut) => open.ShortcutKeyDisplayString = shortcut ?? "";

    internal void SetPaused(bool paused, string? shortcut)
    {
        pause.Text = paused ? "Resume Glide" : "Pause Glide";
        pause.Tag = paused ? ResumeGlyph : PauseGlyph;
        pause.ShortcutKeyDisplayString = shortcut ?? "";
        // Show stays available: opening the panel resumes, like any other way of asking Glide.
        open.Text = paused ? "Resume and show" : "Show Glide";
        pause.Invalidate();
    }

    protected override void OnOpening(CancelEventArgs e)
    {
        ApplyTheme();
        base.OnOpening(e);
    }

    private void ApplyTheme()
    {
        if (SystemInformation.HighContrast) RenderMode = ToolStripRenderMode.System;
        else Renderer = glide;
        int Scale(int value) => LogicalToDeviceUnits(value);
        ImageScalingSize = new Size(Scale(16), Scale(16));
        foreach (ToolStripItem item in Items)
            if (item is ToolStripMenuItem) item.Padding = new Padding(0, Scale(5), 0, Scale(5));
        open.Margin = new Padding(0, Scale(4), 0, 0);
        Items[^1].Margin = new Padding(0, 0, 0, Scale(4));
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        const int cornerPreference = 33;
        int round = 2;
        DwmSetWindowAttribute(Handle, cornerPreference, in round, sizeof(int));
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, in int value, int size);

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing)
        {
            menuFont.Dispose();
            mascot.Dispose();
        }
    }

    private sealed class MenuRenderer : ToolStripRenderer
    {
        private static readonly Color Surface = Color.FromArgb(0x20, 0x21, 0x25);
        private static readonly Color Ink = Color.FromArgb(0xf5, 0xf5, 0xf6);
        private static readonly Color Muted = Color.FromArgb(0xab, 0xaf, 0xb9);
        private static readonly Color Line = Color.FromArgb(0x3d, 0x3f, 0x46);

        protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e) => e.Graphics.Clear(Surface);

        private static Rectangle IconBounds(ToolStripItem item)
        {
            int size = item.Owner!.LogicalToDeviceUnits(16);
            return new Rectangle(item.Owner.LogicalToDeviceUnits(12), (item.Height - size) / 2, size, size);
        }

        protected override void OnRenderItemImage(ToolStripItemImageRenderEventArgs e)
        {
            if (e.Image == null) return;
            var state = e.Graphics.Save();
            e.Graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
            e.Graphics.DrawImage(e.Image, IconBounds(e.Item));
            e.Graphics.Restore(state);
        }

        protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
        {
            using var pen = new Pen(Line);
            e.Graphics.DrawRectangle(pen, 0, 0, e.ToolStrip.Width - 1, e.ToolStrip.Height - 1);
        }

        protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
        {
            var item = e.Item;
            var g = e.Graphics;
            int Scale(int value) => e.ToolStrip!.LogicalToDeviceUnits(value);
            if (item.Selected || item.Pressed)
            {
                using var fill = new SolidBrush(item.Pressed ? Line : Color.FromArgb(0x30, 0x32, 0x38));
                var state = g.Save();
                g.SmoothingMode = SmoothingMode.AntiAlias;
                var row = new Rectangle(Scale(4), 0, item.Width - 2 * Scale(4), item.Height - 1);
                g.FillRoundedRectangle(fill, row, new Size(Scale(8), Scale(8)));
                g.Restore(state);
            }

            if (item.Image != null || item.Tag is not string glyph) return;
            using var symbols = new Font("Segoe Fluent Icons", Scale(13), GraphicsUnit.Pixel);
            TextRenderer.DrawText(g, glyph, symbols, IconBounds(item), Color.FromArgb(0xd7, 0xd7, 0xd7),
                TextFormatFlags.NoPadding | TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            bool label = e.Text == e.Item.Text;
            e.TextColor = label ? Ink : Muted;
            var rect = e.TextRectangle;
            rect.X = label ? e.ToolStrip!.LogicalToDeviceUnits(38)
                : e.Item.Width - e.ToolStrip!.LogicalToDeviceUnits(12) - rect.Width;
            e.TextRectangle = rect;
            base.OnRenderItemText(e);
        }

        protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
        {
            using var pen = new Pen(Line);
            int inset = e.ToolStrip!.LogicalToDeviceUnits(12);
            int y = e.Item.Height / 2;
            e.Graphics.DrawLine(pen, inset, y, e.Item.Width - inset, y);
        }
    }
}
