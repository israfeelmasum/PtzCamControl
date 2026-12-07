using System.Diagnostics;
using System.Drawing.Imaging;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace PtzCamControl;

/// <summary>
/// Live video from an EMEET PIXY Wireless over Wi-Fi, without EMEET STUDIO.
///
/// How it works (worked out from EMEET STUDIO's own traffic with this camera):
///  1. TCP to the camera's control port (2023): replay EMEET's recorded session start
///     (pixy-wireless-session.json). The camera then pushes RIST video to this PC's UDP port.
///  2. Keep sending the recorded ~1.1 s heartbeat, or the camera stops after ~20 s.
///  3. Each UDP packet = GRE (4 B) + RIST port header (4 B) + RTP (12 B) + MPEG-TS.
///     The MPEG-TS (H.264 1080p) is piped into ffmpeg, which hands back raw frames for the tile.
/// </summary>
public sealed class PixyWifiVideo : IDisposable
{
    public const string SourceName = "PIXY Wi-Fi (direct)";
    private const int OutW = 1280, OutH = 720;

    private readonly string _ip;
    private readonly PictureBox _view;
    private readonly Session _session;

    private TcpClient _tcp;
    private UdpClient _udp;
    private Process _ff;
    private Stream _ffIn;
    private volatile bool _run;
    private DateTime _lastVideo = DateTime.MinValue;
    private readonly object _ffLock = new();

    public string Status { get; private set; } = "";
    public Action<string> StatusChanged;

    private sealed record Session(int CameraTcpPort, int PcUdpPort, string PcIp, int HeartbeatMs, List<byte[]> Startup, List<byte[]> Heartbeat);

    public PixyWifiVideo(string cameraIp, PictureBox view)
    {
        _ip = cameraIp;
        _view = view;
        _session = LoadSession();
    }

    public static string SessionFile => Path.Combine(AppContext.BaseDirectory, "pixy-wireless-session.json");

    private static Session LoadSession()
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(SessionFile));
        var r = doc.RootElement;
        List<byte[]> Hex(string name) => r.GetProperty(name).EnumerateArray().Select(e => Convert.FromHexString(e.GetString()!)).ToList();
        return new Session(r.GetProperty("cameraTcpPort").GetInt32(), r.GetProperty("pcUdpPort").GetInt32(),
                           r.GetProperty("pcIp").GetString(), r.GetProperty("heartbeatMs").GetInt32(),
                           Hex("startup"), Hex("heartbeat"));
    }

    public void Start()
    {
        _run = true;
        new Thread(SupervisorLoop) { IsBackground = true, Name = "pixy-wifi" }.Start();
    }

    private void SetStatus(string s)
    {
        Status = s;
        StatusChanged?.Invoke(s);
    }

    /// <summary>Starts a session, and restarts it whenever video stops for a while.</summary>
    private void SupervisorLoop()
    {
        if (!string.IsNullOrEmpty(_session.PcIp) && !LocalIps().Contains(_session.PcIp))
            SetStatus($"Note: the camera was set up to send video to {_session.PcIp}, but this PC's address changed.");

        while (_run)
        {
            try
            {
                StartSession();
                // Watch: no video for 8 s â†’ start over.
                var started = DateTime.UtcNow;
                while (_run)
                {
                    Thread.Sleep(1000);
                    var since = _lastVideo == DateTime.MinValue ? DateTime.UtcNow - started : DateTime.UtcNow - _lastVideo;
                    if (since > TimeSpan.FromSeconds(_lastVideo == DateTime.MinValue ? 15 : 8)) break;
                }
                if (_run) SetStatus("Video stopped â€” reconnectingâ€¦");
            }
            catch (Exception ex) { SetStatus("Wi-Fi video: " + ex.Message); }
            StopSession();
            for (int i = 0; i < 30 && _run; i++) Thread.Sleep(100);
        }
    }

    private void StartSession()
    {
        _lastVideo = DateTime.MinValue;
        SetStatus("Connecting to camera over Wi-Fiâ€¦");

        try { _udp = new UdpClient(new IPEndPoint(IPAddress.Any, _session.PcUdpPort)); }
        catch (SocketException)
        {
            throw new Exception($"UDP port {_session.PcUdpPort} is in use. Close EMEET STUDIO (it uses the same port).");
        }
        _udp.Client.ReceiveBufferSize = 4 << 20;
        _udp.Client.ReceiveTimeout = 500;

        StartFfmpeg();

        _tcp = new TcpClient { NoDelay = true };
        _tcp.Connect(_ip, _session.CameraTcpPort);
        var ns = _tcp.GetStream();
        new Thread(() => DrainTcp(ns)) { IsBackground = true }.Start();
        for (int i = 0; i < _session.Startup.Count; i++)
        {
            ns.Write(_session.Startup[i]);
            Thread.Sleep(i == 0 ? 600 : 80);
        }
        new Thread(() => HeartbeatLoop(ns)) { IsBackground = true }.Start();
        new Thread(ReceiveLoop) { IsBackground = true, Name = "pixy-udp" }.Start();
        SetStatus("Waiting for videoâ€¦");
    }

    private void DrainTcp(NetworkStream ns)
    {
        var buf = new byte[65536];
        try { while (_run && ns.Read(buf, 0, buf.Length) > 0) { } } catch { }
    }

    private void HeartbeatLoop(NetworkStream ns)
    {
        int i = 0;
        var tcp = _tcp;
        while (_run && tcp == _tcp)
        {
            Thread.Sleep(_session.HeartbeatMs);
            try { ns.Write(_session.Heartbeat[i++ % _session.Heartbeat.Count]); } catch { break; }
        }
    }

    // ---------- UDP â†’ MPEG-TS (with a small reorder buffer) ----------

    private void ReceiveLoop()
    {
        var udp = _udp;
        var pending = new SortedDictionary<int, byte[]>();
        int expected = -1;
        var ep = new IPEndPoint(IPAddress.Any, 0);
        while (_run && udp == _udp)
        {
            byte[] d;
            try { d = udp.Receive(ref ep); }
            catch (SocketException) { continue; }
            catch (ObjectDisposedException) { break; }

            if (!TryGetTs(d, out int seq, out int off)) continue;
            var payload = d.AsSpan(off).ToArray();

            if (expected < 0) expected = seq;
            int dist = (seq - expected) & 0xFFFF;
            if (dist > 0x8000) continue;                 // late duplicate: already written
            pending[dist == 0 ? -1 : seq] = payload;     // -1 = write right away

            if (pending.Remove(-1, out var now)) { Write(now); expected = (expected + 1) & 0xFFFF; }
            while (pending.Remove(expected, out var next)) { Write(next); expected = (expected + 1) & 0xFFFF; }
            if (pending.Count > 64)                       // a packet is lost for good: skip past it
            {
                int skipTo = pending.Keys.OrderBy(k => (k - expected) & 0xFFFF).First();
                expected = skipTo;
                while (pending.Remove(expected, out var p2)) { Write(p2); expected = (expected + 1) & 0xFFFF; }
            }
        }
    }

    /// <summary>Finds the MPEG-TS inside GRE + RIST + RTP. Returns false for RTCP / keep-alives.</summary>
    private static bool TryGetTs(byte[] d, out int seq, out int offset)
    {
        seq = 0; offset = 0;
        if (d.Length < 4 + 4 + 12 + 188 || d[2] != 0x88 || d[3] != 0xB6) return false;
        int gre = 4;
        if ((d[0] & 0x80) != 0) gre += 4;   // checksum present
        if ((d[0] & 0x20) != 0) gre += 4;   // key present
        if ((d[0] & 0x10) != 0) gre += 4;   // sequence present
        int rtp = gre + 4;                  // RIST reduced-overhead port header
        if (d.Length < rtp + 12 || (d[rtp] & 0xC0) != 0x80) return false;
        int pt = d[rtp + 1] & 0x7F;
        if (pt != 33) return false;         // 33 = MPEG-TS; RTCP packets have other types
        seq = (d[rtp + 2] << 8) | d[rtp + 3];
        int hl = 12 + 4 * (d[rtp] & 0x0F);
        if ((d[rtp] & 0x10) != 0) hl += 4 + 4 * ((d[rtp + hl + 2] << 8) | d[rtp + hl + 3]);
        offset = rtp + hl;
        return offset < d.Length && d[offset] == 0x47;
    }

    private void Write(byte[] ts)
    {
        _lastVideo = DateTime.UtcNow;
        lock (_ffLock)
        {
            try { _ffIn?.Write(ts, 0, ts.Length); } catch { }
        }
    }

    // ---------- ffmpeg: MPEG-TS in, raw frames out ----------

    private void StartFfmpeg()
    {
        string exe = File.Exists(@"C:\ffmpeg\bin\ffmpeg.exe") ? @"C:\ffmpeg\bin\ffmpeg.exe" : "ffmpeg.exe";
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (var a in new[] { "-hide_banner", "-loglevel", "error", "-fflags", "nobuffer+discardcorrupt", "-flags", "low_delay",
                                  "-probesize", "500000", "-analyzeduration", "1000000", "-f", "mpegts", "-i", "pipe:0",
                                  "-an", "-vf", $"scale={OutW}:{OutH},fps=30", "-pix_fmt", "bgr24", "-f", "rawvideo", "pipe:1" })
            psi.ArgumentList.Add(a);
        _ff = Process.Start(psi);
        _ff.ErrorDataReceived += (_, _) => { };
        _ff.BeginErrorReadLine();
        lock (_ffLock) _ffIn = _ff.StandardInput.BaseStream;
        var ff = _ff;
        new Thread(() => FrameLoop(ff)) { IsBackground = true, Name = "pixy-frames" }.Start();
    }

    private void FrameLoop(Process ff)
    {
        int frameBytes = OutW * OutH * 3;
        var buf = new byte[frameBytes];
        var stream = ff.StandardOutput.BaseStream;
        bool first = true;
        while (_run && ff == _ff)
        {
            int got = 0;
            while (got < frameBytes)
            {
                int n;
                try { n = stream.Read(buf, got, frameBytes - got); } catch { n = 0; }
                if (n <= 0) return;
                got += n;
            }
            if (first) { first = false; SetStatus(""); }
            PushFrame(buf);
        }
    }

    private void PushFrame(byte[] bgr)
    {
        var bmp = new Bitmap(OutW, OutH, PixelFormat.Format24bppRgb);
        var data = bmp.LockBits(new Rectangle(0, 0, OutW, OutH), ImageLockMode.WriteOnly, PixelFormat.Format24bppRgb);
        try
        {
            for (int y = 0; y < OutH; y++)
                Marshal.Copy(bgr, y * OutW * 3, data.Scan0 + y * data.Stride, OutW * 3);
        }
        finally { bmp.UnlockBits(data); }
        if (!_view.IsHandleCreated) { bmp.Dispose(); return; }
        try
        {
            _view.BeginInvoke(() => { var old = _view.Image; _view.Image = bmp; old?.Dispose(); });
        }
        catch { bmp.Dispose(); }
    }

    // ---------- teardown ----------

    private void StopSession()
    {
        try { _tcp?.Close(); } catch { }
        try { _udp?.Close(); } catch { }
        lock (_ffLock) { try { _ffIn?.Close(); } catch { } _ffIn = null; }
        try { if (_ff != null && !_ff.HasExited) _ff.Kill(true); } catch { }
        _ff?.Dispose(); _ff = null; _tcp = null; _udp = null;
    }

    public void Dispose()
    {
        _run = false;
        StopSession();
    }

    private static HashSet<string> LocalIps() =>
        System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
            .SelectMany(n => n.GetIPProperties().UnicastAddresses)
            .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork)
            .Select(a => a.Address.ToString()).ToHashSet();
}
