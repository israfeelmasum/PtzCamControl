using System.Diagnostics;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace PtzCamControl;

/// <summary>
/// Gets the PIXY Wireless picture without anyone touching EMEET STUDIO:
/// the PIXY Wireless only sends Wi-Fi video to EMEET STUDIO (private protocol), so we
///   1. start EMEET STUDIO if needed, restore it and park its window off-screen,
///   2. click its N-th camera thumbnail to select the wireless camera,
///   3. copy its live preview area into our PictureBox ~15 times a second (PrintWindow).
/// </summary>
public sealed class EmeetBridge : IDisposable
{
    public const string SourceName = "EMEET STUDIO (hidden)";
    private const string ExePath = @"C:\Program Files\EMEET STUDIO\bin\64bit\EMEET STUDIO.exe";

    // EMEET STUDIO layout at the fixed window size we give it.
    private const int WinW = 1818, WinH = 997;
    // EMEET's preview is (760,65) 1038x585; its control bar covers the bottom ~70 px, so take the
    // area above the bar and trim the sides equally to keep 16:9.
    private static readonly Rectangle PreviewRect = new(830, 65, 898, 505);
    private const int ThumbX0 = 319, ThumbDx = 119, ThumbY = 165;

    private readonly PictureBox _view;
    private readonly int _cameraIndex;
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 66 };
    private IntPtr _hwnd;
    private bool _startedByUs;
    private DateTime _windowFound;
    private int _selectsDone;
    private static readonly TimeSpan[] SelectAt = { TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(22) };
    private Bitmap _full;

    public string Status { get; private set; } = "";

    /// <param name="cameraIndex">1-based position of the wireless camera in EMEET's Camera row.</param>
    public EmeetBridge(PictureBox view, int cameraIndex = 2)
    {
        _view = view;
        _cameraIndex = Math.Max(1, cameraIndex);
        _timer.Tick += (_, _) => Tick();
    }

    public static bool Installed => File.Exists(ExePath);

    public void Start()
    {
        _timer.Start();
        Tick();
    }

    private void Tick()
    {
        try
        {
            if (_hwnd == IntPtr.Zero || !IsWindow(_hwnd))
            {
                _hwnd = FindEmeetWindow();
                if (_hwnd == IntPtr.Zero)
                {
                    if (!Process.GetProcesses().Any(p => p.ProcessName.Contains("EMEET", StringComparison.OrdinalIgnoreCase)))
                    {
                        // Not minimized: EMEET STUDIO has a bug where minimizing can make it quit.
                        Process.Start(new ProcessStartInfo(ExePath) { UseShellExecute = true });
                        _startedByUs = true;
                        Status = "Starting EMEET STUDIO…";
                    }
                    else Status = "Waiting for EMEET STUDIO…";
                    return;
                }
                _windowFound = DateTime.UtcNow; // new window: select the camera again
                _selectsDone = 0;
            }

            // PrintWindow cannot draw a minimized window: restore it (without stealing focus) and park it off-screen.
            if (IsIconic(_hwnd)) ShowWindow(_hwnd, SW_SHOWNOACTIVATE);
            GetWindowRect(_hwnd, out var r);
            if (r.Left > -3000 || r.Right - r.Left != WinW || r.Bottom - r.Top != WinH)
                SetWindowPos(_hwnd, IntPtr.Zero, -4000, 100, WinW, WinH, SWP_NOZORDER | SWP_NOACTIVATE);

            // Select the wireless camera a few times while EMEET finishes loading its camera list.
            if (_selectsDone < SelectAt.Length && DateTime.UtcNow - _windowFound >= SelectAt[_selectsDone])
            {
                Click(ThumbX0 + (_cameraIndex - 1) * ThumbDx, ThumbY);
                MouseAway();
                _selectsDone++;
            }

            CaptureFrame();
            Status = "";
        }
        catch (Exception ex) { Status = ex.Message; }
    }

    private void CaptureFrame()
    {
        _full ??= new Bitmap(WinW, WinH, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(_full))
        {
            IntPtr dc = g.GetHdc();
            try { PrintWindow(_hwnd, dc, PW_RENDERFULLCONTENT); }
            finally { g.ReleaseHdc(dc); }
        }
        var frame = _full.Clone(PreviewRect, PixelFormat.Format24bppRgb);
        var old = _view.Image;
        _view.Image = frame;
        old?.Dispose();
    }

    private void Click(int x, int y)
    {
        var lp = (IntPtr)((y << 16) | (x & 0xFFFF));
        PostMessage(_hwnd, WM_MOUSEMOVE, IntPtr.Zero, lp);
        PostMessage(_hwnd, WM_LBUTTONDOWN, (IntPtr)1, lp);
        PostMessage(_hwnd, WM_LBUTTONUP, IntPtr.Zero, lp);
    }

    // Park the (virtual) mouse over the left menu so EMEET hides its hover controls on the preview.
    private void MouseAway() => PostMessage(_hwnd, WM_MOUSEMOVE, IntPtr.Zero, (IntPtr)((950 << 16) | 60));

    private static IntPtr FindEmeetWindow()
    {
        foreach (var p in Process.GetProcesses())
        {
            if (!p.ProcessName.Contains("EMEET", StringComparison.OrdinalIgnoreCase)) continue;
            p.Refresh();
            if (p.MainWindowHandle != IntPtr.Zero) return p.MainWindowHandle;
        }
        return IntPtr.Zero;
    }

    public void Dispose()
    {
        _timer.Stop();
        _timer.Dispose();
        // Close EMEET STUDIO only if we started it; otherwise put its window back on screen.
        if (_hwnd != IntPtr.Zero && IsWindow(_hwnd))
        {
            if (_startedByUs) PostMessage(_hwnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
            else SetWindowPos(_hwnd, IntPtr.Zero, 100, 100, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
        }
        _full?.Dispose();
    }

    // ---------- Win32 ----------
    private const uint WM_MOUSEMOVE = 0x0200, WM_LBUTTONDOWN = 0x0201, WM_LBUTTONUP = 0x0202, WM_CLOSE = 0x0010;
    private const uint SWP_NOSIZE = 0x0001, SWP_NOZORDER = 0x0004, SWP_NOACTIVATE = 0x0010;
    private const int SW_SHOWNOACTIVATE = 4;
    private const uint PW_RENDERFULLCONTENT = 2;

    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] private static extern bool PrintWindow(IntPtr h, IntPtr hdc, uint flags);
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr h, uint msg, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr h, int cmd);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr h);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr h);
}
