using System.Diagnostics;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace PtzCamControl;

/// <summary>
/// Plays an RTSP (or any ffmpeg-readable) video stream into a PictureBox by running
/// ffmpeg as a child process and reading raw BGR frames from its stdout. No extra
/// libraries — just ffmpeg.exe, which we already ship a path to.
/// </summary>
public sealed class RtspVideo : IDisposable
{
    private readonly string _url;
    private readonly PictureBox _view;
    private Process _ff;
    private Thread _reader;
    private volatile bool _run;
    private int _w = 1280, _h = 720;

    public string LastError { get; private set; }
    public bool Running => _run;

    public RtspVideo(string url, PictureBox view)
    {
        _url = url;
        _view = view;
    }

    /// <summary>Locates ffmpeg/ffprobe: the bundled C:\ffmpeg\bin first, then PATH.</summary>
    private static string Tool(string exe)
    {
        var bundled = Path.Combine(@"C:\ffmpeg\bin", exe);
        if (File.Exists(bundled)) return bundled;
        return exe; // rely on PATH
    }

    public static bool FfmpegAvailable()
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo(Tool("ffmpeg.exe"), "-version")
            { UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true });
            p.WaitForExit(2000);
            return true;
        }
        catch { return false; }
    }

    public void Start()
    {
        Stop();
        ProbeSize();
        _run = true;

        var psi = new ProcessStartInfo
        {
            FileName = Tool("ffmpeg.exe"),
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var a in new[]
        {
            "-nostdin", "-loglevel", "error",
            "-rtsp_transport", "tcp",          // TCP is reliable across switches
            "-fflags", "nobuffer", "-flags", "low_delay",
            "-i", _url,
            "-an",                              // no audio
            "-pix_fmt", "bgr24",                // matches Bitmap 24bpp BGR
            "-f", "rawvideo",
            "-vf", $"scale={_w}:{_h}",
            "-r", "15",
            "pipe:1",
        }) psi.ArgumentList.Add(a);

        try { _ff = Process.Start(psi); }
        catch (Exception ex) { LastError = ex.Message; _run = false; return; }

        _ff.ErrorDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) LastError = e.Data; };
        _ff.BeginErrorReadLine();

        _reader = new Thread(ReadLoop) { IsBackground = true, Name = "rtsp-reader" };
        _reader.Start();
    }

    private void ProbeSize()
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = Tool("ffprobe.exe"),
                UseShellExecute = false,
                RedirectStandardOutput = true,
                CreateNoWindow = true,
            };
            foreach (var a in new[] { "-v", "error", "-select_streams", "v:0",
                "-show_entries", "stream=width,height", "-of", "csv=p=0:s=x",
                "-rtsp_transport", "tcp", _url }) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi);
            string line = p.StandardOutput.ReadToEnd().Trim();
            p.WaitForExit(4000);
            var parts = line.Split('x');
            if (parts.Length == 2 && int.TryParse(parts[0], out int w) && int.TryParse(parts[1], out int h) && w > 0 && h > 0)
            {
                _w = w; _h = h;
            }
        }
        catch { /* keep the 1280x720 default */ }
    }

    private void ReadLoop()
    {
        int frameBytes = _w * _h * 3;
        var buf = new byte[frameBytes];
        var stream = _ff.StandardOutput.BaseStream;
        while (_run)
        {
            int got = 0;
            while (got < frameBytes)
            {
                int n;
                try { n = stream.Read(buf, got, frameBytes - got); }
                catch { n = 0; }
                if (n <= 0) { _run = false; break; }
                got += n;
            }
            if (!_run || got < frameBytes) break;
            PushFrame(buf);
        }
    }

    private void PushFrame(byte[] bgr)
    {
        var bmp = new Bitmap(_w, _h, PixelFormat.Format24bppRgb);
        var data = bmp.LockBits(new Rectangle(0, 0, _w, _h), ImageLockMode.WriteOnly, PixelFormat.Format24bppRgb);
        try
        {
            int rowBytes = _w * 3;
            for (int y = 0; y < _h; y++)
                Marshal.Copy(bgr, y * rowBytes, data.Scan0 + y * data.Stride, rowBytes);
        }
        finally { bmp.UnlockBits(data); }

        if (!_view.IsHandleCreated) { bmp.Dispose(); return; }
        try
        {
            _view.BeginInvoke(() =>
            {
                var old = _view.Image;
                _view.Image = bmp;
                old?.Dispose();
            });
        }
        catch { bmp.Dispose(); }
    }

    public void Stop()
    {
        _run = false;
        try { if (_ff != null && !_ff.HasExited) _ff.Kill(true); } catch { }
        try { _reader?.Join(600); } catch { }
        _ff?.Dispose(); _ff = null; _reader = null;
    }

    public void Dispose() => Stop();
}
