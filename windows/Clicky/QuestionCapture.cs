using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;
using Windows.Foundation;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using WinRT;

namespace Clicky;

// One user-invoked question, one window surface. With the user's separate opt-in, the monitor that window is on,
// and only while no window showing on that monitor is one Glide would refuse to share by itself.
internal static class QuestionCapture
{
    private const string Stale = "Switch to the window you want to share and ask again.";
    private const string Blocked = "Glide couldn’t capture this window safely. Nothing was shared.";
    private const string Blank = "The window image was blank. Try windowed or borderless mode.";
    private const string Resize = "Resize the window and try again.";
    private const int LongEdge = 2560;
    private static readonly SemaphoreSlim Active = new(1, 1);
    private static readonly Regex SensitiveTitle = new(
        @"\b(?:passwords?|passord\w*|credential[s]?|legitimasjonsbehandling\w*|windows security|windows-sikkerhet|" +
        @"keepass\w*|1password|bitwarden|dashlane|lastpass|nordpass|proton pass|keeper security|bankid)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static bool AllowTitle(Destination target, ReadOnlySpan<char> title)
    {
        if (SensitiveTitle.IsMatch(title)) return false;
        bool browser = BrowserEvidence.IsBrowser(target) || target.Name?.ToLowerInvariant() is
            "arc" or "zen" or "librewolf" or "chromium" or "floorp" or "waterfox" or "duckduckgo" or "torbrowser";
        return !browser || !title.IsWhiteSpace() && !RecentActivity.IsPrivateWindow(title);
    }

    private static bool CanReadCaption(Destination target)
    {
        // Read only the other process's top-level caption, never a field. Discard it
        // before capture. A truncated title could hide a private-window suffix.
        char[] title = new char[1024];
        try
        {
            int count = GetWindowText(target.Window, title, title.Length);
            return count < title.Length - 1 && AllowTitle(target, title.AsSpan(0, count));
        }
        finally { Array.Clear(title); }
    }

    internal static bool IsCurrent(Destination target, nint panel = 0)
    {
        nint window = target.Window;
        if (!ScreenPlanRunner.EligibleWindow(target) || target.ProcessId == Environment.ProcessId ||
            window == GetShellWindow() || window == GetDesktopWindow() || GetAncestor(window, 2) != window ||
            GetWindowThreadProcessId(window, out int pid) == 0 || pid != target.ProcessId ||
            !IsWindowVisible(window) || !IsWindowEnabled(window) || Desktop.Minimized(window) || Cloaked(window) ||
            GetWindowDisplayAffinity(window, out uint affinity) && affinity != 0) return false;
        var name = new StringBuilder(256);
        if (GetClassName(window, name, name.Capacity) == 0 ||
            name.ToString() is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd") return false;

        nint front = Desktop.Foreground();
        if (front == window) return CanReadCaption(target);
        if (panel == 0 || front != panel || GetWindowThreadProcessId(panel, out int owner) == 0 ||
            owner != Environment.ProcessId) return false;

        // Typing activates the bar. A different app that has taken its place behind
        // Glide makes the original destination stale, even if its handle still exists.
        const int NoActivate = 0x08000000, ToolWindow = 0x80;
        for (int i = 0; i < 128; i++)
        {
            front = GetWindow(front, 2); // GW_HWNDNEXT
            if (front == 0) return false;
            if (front == window) return CanReadCaption(target);
            if (IsWindowVisible(front) && !Desktop.Minimized(front) &&
                GetWindowThreadProcessId(front, out pid) != 0 && pid != Environment.ProcessId &&
                (GetWindowLong(front, -20) & (NoActivate | ToolWindow)) == 0 && !Cloaked(front))
                return false;
        }
        return false;
    }

    // Every window showing on the monitor of the window in front, top to bottom, until one covers the whole
    // monitor: what lies under that one is not in the picture. One refused window keeps the picture to the
    // window in front.
    internal static bool MonitorShareable(Destination target, nint panel = 0)
    {
        if (!IsCurrent(target, panel)) return false;
        nint monitor = MonitorFromWindow(target.Window, 2);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (monitor == 0 || !GetMonitorInfo(monitor, ref info)) return false;
        try
        {
            foreach (var open in WorkflowApp.OpenWindows(CancellationToken.None))
            {
                if (MonitorFromWindow(open.Window, 0) != monitor && !Overlaps(open.Window, info.Monitor)) continue;
                string name;
                try { using var process = System.Diagnostics.Process.GetProcessById(open.ProcessId); name = process.ProcessName; }
                catch (Exception error) when (error is ArgumentException or InvalidOperationException) { return false; }
                var shown = new Destination(open.Window, open.ProcessId, name);
                if (!MonitorWindowAllowed(shown, GetWindowDisplayAffinity(open.Window, out uint affinity) ? affinity : 1) ||
                    !CanReadCaption(shown)) return false;
                if (GetWindowRect(open.Window, out Bounds bounds) && bounds.Left <= info.Work.Left && bounds.Top <= info.Work.Top &&
                    bounds.Right >= info.Work.Right && bounds.Bottom >= info.Work.Bottom) break;
            }
            return true;
        }
        catch (InvalidOperationException) { return false; }
    }

    internal static bool MonitorWindowAllowed(Destination shown, uint affinity) =>
        affinity == 0 && ScreenPlanRunner.EligibleWindow(shown);

    private static bool Overlaps(nint window, Bounds monitor) =>
        GetWindowRect(window, out Bounds bounds) && bounds.Left < monitor.Right && bounds.Right > monitor.Left &&
        bounds.Top < monitor.Bottom && bounds.Bottom > monitor.Top;

    private static bool Cloaked(nint window) =>
        DwmGetWindowAttribute(window, 14, out int flags, sizeof(int)) != 0 || flags != 0;

    internal static async Task<byte[]> CaptureAsync(Destination target, CancellationToken token, nint panel = 0,
        bool monitor = false)
    {
        token.ThrowIfCancellationRequested();
        if (!IsCurrent(target, panel)) throw new InvalidOperationException(Stale);
        if (!Active.Wait(0)) throw new InvalidOperationException("Another window image is still being prepared.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(3));
        var stop = deadline.Token;
        try
        {
            // Keep the slot until even a delayed native call returns. No UI thread waits on the driver.
            return await Task.Run(async () =>
            {
                byte[]? jpeg = null;
                try
                {
                    stop.ThrowIfCancellationRequested();
                    CheckFocus(target, panel);
                    stop.ThrowIfCancellationRequested();
                    if (monitor && !MonitorShareable(target, panel)) throw new InvalidOperationException(Blocked);
                    using var image = await ReadAsync(target.Window, stop, monitor);
                    if (!IsCurrent(target, panel)) throw new InvalidOperationException(Stale);
                    if (monitor && !MonitorShareable(target, panel)) throw new InvalidOperationException(Blocked);
                    jpeg = await EncodeAsync(image, stop);
                    CheckFocus(target, panel);
                    stop.ThrowIfCancellationRequested();
                    return jpeg;
                }
                catch
                {
                    if (jpeg != null) CryptographicOperations.ZeroMemory(jpeg);
                    throw;
                }
                finally { Active.Release(); }
            }).WaitAsync(stop).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) { throw new InvalidOperationException("Window capture timed out. Nothing was shared."); }
        catch (InvalidOperationException error) when (error.Message is Stale or Blocked or Blank or Resize) { throw; }
        catch (Exception error) { throw new InvalidOperationException(Blocked, error); }
    }

    private static void CheckFocus(Destination target, nint panel)
    {
        if (!IsCurrent(target, panel)) throw new InvalidOperationException(Stale);
        uint thread = GetWindowThreadProcessId(target.Window, out _);
        var info = new GuiThreadInfo { Size = Marshal.SizeOf<GuiThreadInfo>() };
        if (thread == 0 || !GetGUIThreadInfo(thread, ref info)) throw new InvalidOperationException(Blocked);
        if (info.Focus != 0)
        {
            var focus = Desktop.Foreground() == target.Window
                ? AutomationElement.FocusedElement : AutomationElement.FromHandle(info.Focus);
            if (focus == null || focus.Current.IsPassword) throw new InvalidOperationException(Blocked);
        }
        if (!IsCurrent(target, panel)) throw new InvalidOperationException(Stale);
    }

    internal static async Task<SoftwareBitmap> ReadAsync(nint window, CancellationToken token, bool monitor = false)
    {
        if (!GraphicsCaptureSession.IsSupported()) throw new InvalidOperationException(Blocked);
        var factory = GraphicsCaptureItem.As<IGraphicsCaptureItemInterop>();
        Guid itemId = new("79C3F95B-31F7-4EC2-A464-632EF5D30760");
        nint raw = monitor ? factory.CreateForMonitor(MonitorFromWindow(window, 2), in itemId) : factory.CreateForWindow(window, in itemId);
        GraphicsCaptureItem item;
        try { item = GraphicsCaptureItem.FromAbi(raw) ?? throw new InvalidOperationException(Blocked); }
        finally { if (raw != 0) Marshal.Release(raw); }
        var size = item.Size;
        CheckSize(size.Width, size.Height);
        using var device = CreateDevice();
        using var pool = Direct3D11CaptureFramePool.CreateFreeThreaded(device,
            DirectXPixelFormat.B8G8R8A8UIntNormalized, 1, size);
        using var session = pool.CreateCaptureSession(item);
        session.IsCursorCaptureEnabled = false;
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        pool.FrameArrived += (_, _) => arrived.TrySetResult();
        token.ThrowIfCancellationRequested();
        session.StartCapture();
        await arrived.Task.WaitAsync(token).ConfigureAwait(false);
        using var frame = pool.TryGetNextFrame();
        if (frame == null || frame.ContentSize.Width != size.Width || frame.ContentSize.Height != size.Height)
            throw new InvalidOperationException(Stale);
        return await SoftwareBitmap.CreateCopyFromSurfaceAsync(frame.Surface).AsTask(token).ConfigureAwait(false);
    }

    private static IDirect3DDevice CreateDevice()
    {
        // D3D_DRIVER_TYPE_HARDWARE, D3D11_CREATE_DEVICE_BGRA_SUPPORT, D3D11_SDK_VERSION.
        Marshal.ThrowExceptionForHR(D3D11CreateDevice(0, 1, 0, 32, 0, 0, 7, out nint d3d, 0, 0));
        nint dxgi = 0, device = 0;
        try
        {
            Guid iid = new("54EC77FA-1377-44E6-8C32-88FD5F44C84C");
            Marshal.ThrowExceptionForHR(Marshal.QueryInterface(d3d, in iid, out dxgi));
            Marshal.ThrowExceptionForHR(CreateDirect3D11DeviceFromDXGIDevice(dxgi, out device));
            return MarshalInterface<IDirect3DDevice>.FromAbi(device);
        }
        finally
        {
            if (device != 0) Marshal.Release(device);
            if (dxgi != 0) Marshal.Release(dxgi);
            Marshal.Release(d3d);
        }
    }

    internal static void CheckSize(int width, int height)
    {
        if (width is < 120 or > 8192 || height is < 90 or > 8192 || (long)width * height > 33_554_432)
            throw new InvalidOperationException(Resize);
    }

    // Sample a grid inside the chrome. Protected video may leave only a title bar and a pointer.
    private static void CheckPixels(SoftwareBitmap image)
    {
        using var buffer = image.LockBuffer(BitmapBufferAccessMode.Read);
        using var reference = buffer.CreateReference();
        var plane = buffer.GetPlaneDescription(0);
        reference.As<IMemoryBufferByteAccess>().GetBuffer(out nint data, out uint capacity);
        int width = image.PixelWidth, height = image.PixelHeight;
        if (image.BitmapPixelFormat != BitmapPixelFormat.Bgra8 || plane.Stride < 4 * width ||
            plane.StartIndex < 0 || plane.StartIndex + (long)plane.Stride * height > capacity || data == 0)
            throw new InvalidOperationException(Blocked);
        bool alpha = image.BitmapAlphaMode != BitmapAlphaMode.Ignore;
        int first = -1, visible = 0;
        bool varied = false;
        for (int y = height / 8; y < height * 7 / 8; y += Math.Max(1, height / 96))
            for (int x = width / 16; x < width * 15 / 16; x += Math.Max(1, width / 128))
            {
                int pixel = Marshal.ReadInt32(data, plane.StartIndex + y * plane.Stride + 4 * x);
                if (alpha && (pixel >>> 24) == 0) continue;
                if (first < 0) first = pixel & 0xffffff;
                int red = (pixel >> 16) & 255, green = (pixel >> 8) & 255, blue = pixel & 255;
                if (red > 16 || green > 16 || blue > 16) visible++;
                if (Math.Abs(red - (first >> 16)) >= 12 || Math.Abs(green - ((first >> 8) & 255)) >= 12 ||
                    Math.Abs(blue - (first & 255)) >= 12) varied = true;
                if (varied && visible >= 8) return;
            }
        throw new InvalidOperationException(Blank);
    }

    internal static async Task<byte[]> EncodeAsync(SoftwareBitmap image, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        CheckSize(image.PixelWidth, image.PixelHeight);
        CheckPixels(image);
        foreach (var (edge, quality) in new[] { (LongEdge, .90f), (1920, .78f), (1280, .72f) })
        {
            token.ThrowIfCancellationRequested();
            double scale = Math.Min(1, (double)edge / Math.Max(image.PixelWidth, image.PixelHeight));
            using var memory = new InMemoryRandomAccessStream();
            var options = new BitmapPropertySet { ["ImageQuality"] = new BitmapTypedValue(quality, PropertyType.Single) };
            var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, memory, options).AsTask(token);
            encoder.SetSoftwareBitmap(image);
            encoder.BitmapTransform.ScaledWidth = (uint)Math.Round(scale * image.PixelWidth);
            encoder.BitmapTransform.ScaledHeight = (uint)Math.Round(scale * image.PixelHeight);
            await encoder.FlushAsync().AsTask(token);
            if (memory.Size is 0 or > QuestionImage.MaxBytes) continue;
            memory.Seek(0);
            using var stream = memory.AsStreamForRead();
            byte[] jpeg = new byte[(int)memory.Size];
            try
            {
                await stream.ReadExactlyAsync(jpeg, token);
                return jpeg;
            }
            catch
            {
                CryptographicOperations.ZeroMemory(jpeg);
                throw;
            }
        }
        throw new InvalidOperationException(Blocked);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GuiThreadInfo
    {
        public int Size, Flags;
        public nint Active, Focus, Capture, MenuOwner, MoveSize, Caret;
        public int Left, Top, Right, Bottom;
    }

    [ComImport, Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IGraphicsCaptureItemInterop
    {
        nint CreateForWindow(nint window, in Guid iid);
        nint CreateForMonitor(nint monitor, in Guid iid);
    }

    [StructLayout(LayoutKind.Sequential)] private struct Bounds { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct MonitorInfo { public int Size; public Bounds Monitor, Work; public uint Flags; }
    [DllImport("user32.dll")] private static extern nint MonitorFromWindow(nint window, uint flags);
    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")] private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint window, out Bounds bounds);

    [ComImport, Guid("5B0D3235-4DBA-4D44-865E-8F1D0E4FD04D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMemoryBufferByteAccess { void GetBuffer(out nint buffer, out uint capacity); }

    [DllImport("d3d11.dll")] private static extern int D3D11CreateDevice(nint adapter, int driver, nint software,
        uint flags, nint levels, int count, uint sdk, out nint device, nint level, nint context);
    [DllImport("d3d11.dll")] private static extern int CreateDirect3D11DeviceFromDXGIDevice(nint dxgi, out nint device);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint window, int id, out int value, int size);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out int pid);
    [DllImport("user32.dll")] private static extern bool GetGUIThreadInfo(uint thread, ref GuiThreadInfo info);
    [DllImport("user32.dll")] private static extern bool GetWindowDisplayAffinity(nint window, out uint affinity);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")] private static extern bool IsWindowEnabled(nint window);
    [DllImport("user32.dll")] private static extern nint GetWindow(nint window, int command);
    [DllImport("user32.dll")] private static extern nint GetAncestor(nint window, uint command);
    [DllImport("user32.dll")] private static extern nint GetShellWindow();
    [DllImport("user32.dll")] private static extern nint GetDesktopWindow();
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] private static extern int GetWindowLong(nint window, int field);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(nint window, StringBuilder name, int length);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(nint window, [Out] char[] title, int length);
}
