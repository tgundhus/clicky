using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Windows.Forms;

namespace Clicky;

internal static class TrayChecks
{
    internal static void Run(string? directory)
    {
        using var icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath!);
        string calls = "";
        using var menu = new TrayMenu(icon, () => calls += "O", () => calls += "P", () => calls += "S", () => calls += "Q");
        var show = (ToolStripMenuItem)menu.Items[0];
        var pause = (ToolStripMenuItem)menu.Items[1];
        if (menu.Items.Count != 5 || menu.Items[3] is not ToolStripSeparator || pause.Text != "Pause Glide")
            throw new Exception("Tray actions and separator must be preserved.");

        foreach (string? shortcut in new[] { "Ctrl + Alt + Shift + Space", null, "Ctrl + Space" })
        {
            menu.SetShortcut(shortcut);
            if (show.ShortcutKeyDisplayString != (shortcut ?? "") || show.ShortcutKeys != Keys.None)
                throw new Exception("The tray should only display the currently registered shortcut.");
            menu.Size = menu.GetPreferredSize(Size.Empty);
            menu.PerformLayout();
            // Native Windows 11 menus use rows near 28 px; 24 px is the WCAG minimum target.
            if (show.Width < menu.ClientSize.Width - menu.LogicalToDeviceUnits(3) ||
                show.Height < menu.LogicalToDeviceUnits(24) || show.Height > menu.LogicalToDeviceUnits(32) ||
                menu.Items[4].Bounds.Bottom > menu.Height)
                throw new Exception("Tray action hit areas must span the menu, fit inside it and stay compact.");
            if (directory == null) continue;
            Directory.CreateDirectory(directory);
            using var image = new Bitmap(menu.Width, menu.Height);
            menu.Items[1].Select();
            menu.DrawToBitmap(image, menu.ClientRectangle);
            string name = shortcut switch { null => "tray-none", "Ctrl + Space" => "tray", _ => "tray-long" };
            image.Save(Path.Combine(directory, name + ".png"), ImageFormat.Png);
        }
        menu.SetPaused(true, "Ctrl + Alt + Shift + G");
        if (pause.Text != "Resume Glide" || pause.ShortcutKeyDisplayString != "Ctrl + Alt + Shift + G" ||
            show.Text != "Resume and show")
            throw new Exception("Paused tray must offer Resume with its shortcut.");
        if (directory != null)
        {
            menu.Size = menu.GetPreferredSize(Size.Empty);
            menu.PerformLayout();
            using var image = new Bitmap(menu.Width, menu.Height);
            pause.Select();
            menu.DrawToBitmap(image, menu.ClientRectangle);
            image.Save(Path.Combine(directory, "tray-paused.png"), ImageFormat.Png);
        }
        menu.SetPaused(false, "Ctrl + Alt + Shift + G");
        if (pause.Text != "Pause Glide" || show.Text != "Show Glide")
            throw new Exception("Resumed tray must offer Pause again.");
        // Exercise the real menu's keyboard handling without sending input to the desktop.
        show.Select();
        Press(Keys.Down);
        Press(Keys.Down);
        Press(Keys.Down);
        if (!menu.Items[4].Selected) throw new Exception("Arrow navigation must skip the separator.");
        Press(Keys.Up);
        Press(Keys.Enter);
        if (calls != "S") throw new Exception("Enter should only open Settings.");
        show.Select();
        Press(Keys.Escape);
        if (calls != "S") throw new Exception("Escape must dismiss without invoking a command.");
        foreach (ToolStripItem item in menu.Items)
            if (item is ToolStripMenuItem) item.PerformClick();
        if (calls != "SOPSQ") throw new Exception("Tray commands did not activate their original actions exactly once.");
        Console.WriteLine("Tray layout, shortcuts, keyboard and commands passed.");

        void Press(Keys key)
        {
            var message = Message.Create(menu.Handle, 0x0100, (IntPtr)key, IntPtr.Zero);
            if (!menu.PreProcessMessage(ref message)) throw new Exception($"Tray did not handle {key}.");
        }
    }
}
