namespace PtzCamControl;

/// <summary>One camera on screen: coloured frame + title bar + live video. Click it to select it.</summary>
public sealed class CamTile : Panel
{
    private static readonly Color SelectedColor = Color.FromArgb(0, 120, 215);
    private static readonly Color IdleColor = Color.FromArgb(70, 70, 70);

    private readonly Label _header = new()
    {
        Dock = DockStyle.Top, Height = 30, ForeColor = Color.White, TextAlign = ContentAlignment.MiddleLeft,
        Padding = new Padding(8, 0, 0, 0), Font = new Font("Segoe UI", 10f, FontStyle.Bold),
    };
    private readonly Panel _video = new() { Dock = DockStyle.Fill, BackColor = Color.Black };
    private readonly PictureBox _lanView = new() { Dock = DockStyle.Fill, BackColor = Color.Black, SizeMode = PictureBoxSizeMode.Zoom, Visible = false };
    private readonly Label _msg = new() { Dock = DockStyle.Fill, ForeColor = Color.Gainsboro, TextAlign = ContentAlignment.MiddleCenter };
    private RtspVideo _rtsp;

    /// <summary>The RTSP URL to show for a LAN camera, if its video stream is reachable.</summary>
    public string RtspUrl;

    public CameraInfo Info { get; }
    public int Number { get; }
    public Camera Cam;
    public PropRange PanR;
    public PropRange TiltR;
    public PropRange ZoomR;
    public int Pan, Tilt, Zoom;
    /// <summary>Set for a LAN (VISCA over IP) camera; such tiles have no USB video.</summary>
    public ViscaCamera Lan;
    public bool LanOnline;
    public bool LanZoom;
    /// <summary>
    /// For a LAN camera: name of a Windows camera to show as its picture
    /// (e.g. "EMEET STUDIO Virtual Camera" for the PIXY Wireless over Wi-Fi).
    /// </summary>
    public string LanVideoDevice;
    /// <summary>For the hidden-EMEET source: which thumbnail (1-based) in EMEET's Camera row to pick.</summary>
    public int EmeetCameraIndex = 2;
    private EmeetBridge _emeet;
    private PixyWifiVideo _pixy;
    public bool IsLan => Lan != null;
    public bool HasPtz => IsLan ? LanOnline : PanR != null || TiltR != null || ZoomR != null;
    /// <summary>True only for cameras that physically turn (pan or tilt).</summary>
    public bool CanMove => IsLan ? LanOnline : PanR != null || TiltR != null;
    /// <summary>True when the camera has a zoom control (asked over VISCA for LAN cameras).</summary>
    public bool CanZoom => IsLan ? LanOnline && LanZoom : ZoomR != null;

    /// <summary>A LAN camera tile, controlled by VISCA over IP.</summary>
    public static CamTile ForLan(string name, string ip, int number) =>
        new(new CameraInfo(name, "lan://" + ip, -1), number) { Lan = new ViscaCamera(ip) };

    public event Action<CamTile> Picked;

    public CamTile(CameraInfo info, int number)
    {
        Info = info;
        Number = number;
        Dock = DockStyle.Fill;
        Margin = new Padding(4);
        Padding = new Padding(4);
        Cursor = Cursors.Hand;

        _video.Controls.Add(_lanView);
        _video.Controls.Add(_msg);
        Controls.Add(_video);
        Controls.Add(_header);

        foreach (Control c in new Control[] { this, _header, _video, _msg, _lanView })
            c.MouseDown += (_, _) => Picked?.Invoke(this);
        _video.Resize += (_, _) => Cam?.Resize(_video.ClientSize);

        SetSelected(false);
    }

    /// <summary>Opens the camera, reads its PTZ ranges and starts the live video.</summary>
    public void Open()
    {
        if (IsLan)
        {
            LanOnline = Lan.Ping();
            _msg.Font = new Font("Segoe UI", 11f);
            if (!LanOnline)
            {
                ShowMessage($"LAN camera  ·  {Lan.Ip}\n\nNOT RESPONDING.\nCheck its network cable and power, then press “Refresh cameras”.");
                return;
            }
            LanZoom = Lan.HasZoom();

            if (LanVideoDevice == PixyWifiVideo.SourceName)
            {
                // Video straight from the camera over Wi-Fi (no EMEET STUDIO); control over VISCA.
                if (!File.Exists(PixyWifiVideo.SessionFile))
                {
                    ShowMessage($"LAN camera  ·  {Lan.Ip}\n\nControls work. Video needs pixy-wireless-session.json\nnext to the app.");
                    return;
                }
                _pixy = new PixyWifiVideo(Lan.Ip, _lanView);
                _pixy.StatusChanged = s => { if (IsHandleCreated) BeginInvoke(() => ShowStatusOverlay(s)); };
                ShowStatusOverlay("Connecting to camera over Wi-Fi…");
                _pixy.Start();
                return;
            }

            if (LanVideoDevice == EmeetBridge.SourceName)
            {
                // Picture copied from EMEET STUDIO running hidden off-screen; control over VISCA.
                if (!EmeetBridge.Installed)
                {
                    ShowMessage($"LAN camera  ·  {Lan.Ip}\n\nControls work. For video, EMEET STUDIO\nmust be installed.");
                    return;
                }
                _emeet = new EmeetBridge(_lanView, EmeetCameraIndex);
                _lanView.Visible = true;
                _msg.Visible = false;
                _emeet.Start();
                return;
            }

            if (LanVideoDevice != null)
            {
                // Picture from a Windows camera (DirectShow), control over VISCA.
                var dev = Camera.List().FirstOrDefault(c => string.Equals(c.Name, LanVideoDevice, StringComparison.OrdinalIgnoreCase));
                if (dev == null)
                {
                    ShowMessage($"LAN camera  ·  {Lan.Ip}\n\nControls work, but the video source\n“{LanVideoDevice}” was not found.\n(Is EMEET STUDIO open with Virtual Camera on?)");
                    return;
                }
                try
                {
                    Cam = new Camera(dev);
                    string videoErr = Cam.StartPreview(_video);
                    if (videoErr != null) ShowMessage(videoErr); else _msg.Visible = false;
                }
                catch (Exception ex) { ShowMessage(ex.Message); }
                return;
            }

            if (RtspUrl != null && RtspVideo.FfmpegAvailable())
            {
                ShowMessage($"LAN camera  ·  {Lan.Ip}\n\nConnecting to video…");
                _rtsp = new RtspVideo(RtspUrl, _lanView);
                _rtsp.Start();
                _lanView.Visible = true;
                _msg.Visible = false;
            }
            else
            {
                ShowMessage($"LAN camera  ·  {Lan.Ip}\n\nConnected — control only.\n" +
                    (RtspUrl == null ? "No network video stream was found on this camera." : "Video needs ffmpeg (C:\\ffmpeg\\bin).") +
                    "\nControls still work.");
            }
            return;
        }

        try { Cam = new Camera(Info); }
        catch (Exception ex) { ShowMessage(ex.Message); return; }

        PanR = Cam.GetRange(CamProp.Pan);
        TiltR = Cam.GetRange(CamProp.Tilt);
        ZoomR = Cam.GetRange(CamProp.Zoom);
        Pan = Cam.Get(CamProp.Pan) ?? PanR?.Default ?? 0;
        Tilt = Cam.Get(CamProp.Tilt) ?? TiltR?.Default ?? 0;
        Zoom = Cam.Get(CamProp.Zoom) ?? ZoomR?.Default ?? 0;

        string err = Cam.StartPreview(_video);
        if (err != null) ShowMessage(err); else _msg.Visible = false;
    }

    public void SetSelected(bool selected)
    {
        BackColor = selected ? SelectedColor : IdleColor;
        _header.BackColor = BackColor;
        string kind = IsLan ? (LanOnline ? null : "offline")
            : Cam == null || CanMove ? null : ZoomR != null ? "fixed, zoom only" : "fixed, view only";
        string state = kind != null
            ? (selected ? $"   —  SELECTED  ({kind})" : $"   ({kind})")
            : (selected ? "   —  CONTROLLING" : "   (click to control)");
        _header.Text = (selected ? "●  " : "") + $"{Number}.  {Info.Name}" + state;
    }

    /// <summary>Shows text over a black tile until video arrives; empty text = show the video.</summary>
    private void ShowStatusOverlay(string text)
    {
        if (string.IsNullOrEmpty(text)) { _msg.Visible = false; _lanView.Visible = true; return; }
        if (_lanView.Image == null) { _lanView.Visible = false; ShowMessage($"LAN camera  ·  {Lan?.Ip}\n\n{text}"); }
    }

    private void ShowMessage(string text)
    {
        _msg.Text = text;
        _msg.Visible = true;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _rtsp?.Dispose(); _rtsp = null;
            _emeet?.Dispose(); _emeet = null;
            _pixy?.Dispose(); _pixy = null;
            _lanView.Image?.Dispose();
            Cam?.Dispose(); Cam = null;
            if (Lan != null && LanOnline) Lan.Stop();
            Lan?.Dispose(); Lan = null;
        }
        base.Dispose(disposing);
    }
}
