using System;
using System.Threading;
using System.Threading.Tasks;

namespace Clicky;

public partial class Companion
{
    // "Minimize Notepad" takes that app's window off the screen, wherever it is. "Minimize this" takes the window in front.
    private async Task<bool> TryMinimizeAsync(string text, Destination target, CancellationToken token)
    {
        if (Commands.MinimizeRequest(text) is not { } name) return false;
        Destination window = target;
        string label = target.Name;
        if (name.Length != 0)
        {
            var app = WorkflowApp.Resolve(name, apps, preferences, preferExisting: true);
            label = app.Name;
            if (await app.ExistingAsync(token) is not { } open) throw new InvalidOperationException($"{label} isn’t open.");
            window = open;
        }
        if (window.Window == IntPtr.Zero) throw new InvalidOperationException("There is no window in front to minimize.");
        if (!Desktop.Minimized(window.Window)) await Executor.Shared.MinimizeAsync(window, token);
        token.ThrowIfCancellationRequested();
        Done("Minimized " + label);
        return true;
    }
}
