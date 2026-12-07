using System.Text.Json;

namespace PtzCamControl;

public sealed class MainForm : Form
{
    private readonly TableLayoutPanel _grid = new() { Dock = DockStyle.Fill, BackColor = Color.FromArgb(30, 30, 30), Padding = new Padding(4) };
    private readonly Label _gridMsg = new() { Dock = DockStyle.Fill, ForeColor = Color.Gainsboro, TextAlign = ContentAlignment.MiddleCenter };
    private readonly Label _controlling = new()
    {
        AutoSize = true, MaximumSize = new Size(350, 0), ForeColor = Color.FromArgb(0, 120, 215),
        Font = new Font("Segoe UI", 11f, FontStyle.Bold), Margin = new Padding(0, 0, 0, 4),
    };
    private readonly ToolStripStatusLabel _status = new() { Spring = true, TextAlign = ContentAlignment.MiddleLeft };

    private readonly TrackBar _panBar = NewBar(), _tiltBar = NewBar(), _zoomBar = NewBar();
    private readonly Label _panVal = NewValLabel(), _tiltVal = NewValLabel(), _zoomVal = NewValLabel();
    private readonly NumericUpDown _step = new() { Minimum = 1, Maximum = 45, Value = 5, Width = 60 };
    private readonly NumericUpDown _zoomStep = new() { Minimum = 1, Maximum = 50, Value = 5, Width = 60 };
    private readonly CheckBox _invertPan = new() { Text = "Invert pan", AutoSize = true };
    private readonly CheckBox _invertTilt = new() { Text = "Invert tilt", AutoSize = true };
    private readonly System.Windows.Forms.Timer _holdTimer = new() { Interval = 120 };

    private readonly List<CamTile> _tiles = new();
    private readonly List<Control> _moveControls = new();     // need any PTZ control
    private readonly List<Control> _panTiltControls = new();  // need pan or tilt
    private readonly List<Control> _zoomControls = new();     // need zoom
    private CamTile _sel;
    private (int pan, int tilt, int zoom) _holdDir;

    private static readonly string PresetFile = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PtzCamControl", "presets.json");
    private Dictionary<string, int[]> _presets = new();

    public MainForm()
    {
        Text = "PTZ Camera Control";
        ClientSize = new Size(1500, 820);
        MinimumSize = new Size(1000, 600);
        KeyPreview = true;
        Font = new Font("Segoe UI", 9.5f);

        // ---- top bar ----
        var refresh = new Button { Text = "Refresh cameras", AutoSize = true };
        refresh.Click += (_, _) => LoadCameras();
        var addLan = new Button { Text = "Add LAN cameraâ€¦", AutoSize = true };
        addLan.Click += (_, _) => AddLanCamera();
        var top = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 40, Padding = new Padding(8, 6, 8, 0) };
        top.Controls.Add(refresh);
        top.Controls.Add(addLan);
        top.Controls.Add(new Label
        {
            AutoSize = true, Padding = new Padding(10, 7, 0, 0), ForeColor = Color.DimGray,
            Text = "Click a camera picture (or press F1 / F2 â€¦) to choose which camera the controls move.",
        });

        // ---- side panel ----
        var side = new FlowLayoutPanel
        {
            Dock = DockStyle.Right, Width = 390, FlowDirection = FlowDirection.TopDown, WrapContents = false,
            AutoScroll = true, Padding = new Padding(12), BackColor = SystemColors.ControlLight,
        };
        side.Controls.Add(_controlling);
        side.Controls.Add(Header("Move  (hold to keep moving)"));
        var dpad = BuildDpad();
        var speedRow = Row(new Label { Text = "Pan/Tilt stepÂ°", AutoSize = true, Padding = new Padding(0, 4, 0, 0) }, _step,
                           new Label { Text = "Zoom step", AutoSize = true, Padding = new Padding(8, 4, 0, 0) }, _zoomStep);
        var invertRow = Row(_invertPan, _invertTilt);
        var presetRow = BuildPresets();
        _moveControls.AddRange(new Control[] { dpad, speedRow, presetRow });
        _panTiltControls.Add(invertRow);
        _zoomControls.Add(_zoomStep);

        side.Controls.Add(dpad);
        side.Controls.Add(Header("Speed"));
        side.Controls.Add(speedRow);
        side.Controls.Add(invertRow);
        side.Controls.Add(Header("Position"));
        side.Controls.Add(SliderRow("Pan", _panBar, _panVal));
        side.Controls.Add(SliderRow("Tilt", _tiltBar, _tiltVal));
        side.Controls.Add(SliderRow("Zoom", _zoomBar, _zoomVal));
        side.Controls.Add(Header("Presets  (click = go, right-click = save)"));
        side.Controls.Add(presetRow);
        side.Controls.Add(new Label
        {
            AutoSize = true, MaximumSize = new Size(350, 0), ForeColor = Color.DimGray, Padding = new Padding(0, 10, 0, 0),
            Text = "Keyboard: F1/F2â€¦ choose camera Â· Tab = next camera Â· â† â†’ â†‘ â†“ move Â· + / âˆ’ zoom Â· Home = center Â· 1-4 = presets",
        });

        _panBar.Scroll += (_, _) => { if (_sel != null) { _sel.Pan = _panBar.Value; Apply(CamProp.Pan, _sel.Pan); } };
        _tiltBar.Scroll += (_, _) => { if (_sel != null) { _sel.Tilt = _tiltBar.Value; Apply(CamProp.Tilt, _sel.Tilt); } };
        _zoomBar.Scroll += (_, _) => { if (_sel != null) { _sel.Zoom = _zoomBar.Value; Apply(CamProp.Zoom, _sel.Zoom); } };
        _holdTimer.Tick += (_, _) => Nudge(_holdDir.pan, _holdDir.tilt, _holdDir.zoom);

        var statusStrip = new StatusStrip();
        statusStrip.Items.Add(_status);

        Controls.Add(_grid);
        Controls.Add(side);
        Controls.Add(top);
        Controls.Add(statusStrip);

        LoadPresets();
        LoadLanCams();
        KeyUp += (_, e) => { if (e.KeyCode is Keys.Left or Keys.Right or Keys.Up or Keys.Down or Keys.Add or Keys.Oemplus or Keys.Subtract or Keys.OemMinus) LanKeyRelease(); };
        _lanKeySafety.Tick += (_, _) => LanKeyRelease();
        Shown += (_, _) => LoadCameras();
        FormClosing += (_, _) => { _holdTimer.Stop(); ClearTiles(); };
    }

    // ================= cameras =================

    private void LoadCameras()
    {
        Cursor = Cursors.WaitCursor;
        _holdTimer.Stop();
        ClearTiles();

        // Show every real (hardware) camera â€” moving PTZ ones first, fixed ones after.
        // Virtual cameras (e.g. OBS Virtual Camera) have no device path and are skipped.
        var all = Camera.List();
        _knownCameras = Signature(all);
        // Hardware cameras only (virtual cameras such as OBS / EMEET STUDIO Virtual Camera get no tile).
        var real = all.Where(c => c.DevicePath.StartsWith(@"\\?\")).ToList();
        if (real.Count == 0) real = all;
        var usb = real.OrderBy(c => IsPtz(c) ? 0 : 1).ToList();

        // LAN cameras: the saved list plus any that answer the VISCA-over-IP network search.
        string lanNote = "";
        foreach (var f in ViscaCamera.Discover())
        {
            if (!ViscaCamera.IsReachableSubnet(f.Ip))
            {
                lanNote = $"LAN camera found at {f.Ip}, but it is on a different network than this PC â€” set its IP to your network first.  ";
                continue;
            }
            if (!_lanCams.Any(c => c.Ip == f.Ip)) { _lanCams.Add(new LanCam($"LAN PTZ {f.Ip}", f.Ip)); SaveLanCams(); }
        }

        // Moving cameras first (LAN PTZ, then USB PTZ), fixed USB cameras last.
        var factories = new List<Func<int, CamTile>>();
        foreach (var lc in _lanCams)
        {
            var cam = lc;
            factories.Add(n =>
            {
                var t = CamTile.ForLan(cam.Name, cam.Ip, n);
                t.LanVideoDevice = cam.Video;
                if (cam.Video == null)
                    t.RtspUrl = cam.Rtsp ?? (PortOpen(cam.Ip, 554) ? $"rtsp://{cam.Ip}:554/1" : null);
                return t;
            });
        }
        // A Windows camera already used as a LAN camera's picture gets no tile of its own.
        var usedAsLanVideo = _lanCams.Where(c => c.Video != null).Select(c => c.Video).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var info in usb.Where(u => !usedAsLanVideo.Contains(u.Name))) factories.Add(n => new CamTile(info, n));

        if (factories.Count == 0)
        {
            _grid.Controls.Add(_gridMsg);
            _gridMsg.Text = "No camera found. Plug one in (or use â€œAdd LAN cameraâ€¦â€) and press â€œRefresh camerasâ€.";
            SelectCamera(null);
            Cursor = Cursors.Default;
            return;
        }
        var show = factories;

        // Side by side for 2, a 2x2 grid for 3-4, 3 columns beyond that.
        int cols = show.Count switch { 1 => 1, 2 => 2, <= 4 => 2, _ => 3 };
        int rows = (show.Count + cols - 1) / cols;
        _grid.ColumnCount = cols;
        _grid.RowCount = rows;
        for (int c = 0; c < cols; c++) _grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f / cols));
        for (int r = 0; r < rows; r++) _grid.RowStyles.Add(new RowStyle(SizeType.Percent, 100f / rows));

        for (int i = 0; i < show.Count; i++)
        {
            var tile = show[i](i + 1);
            tile.Picked += SelectCamera;
            if (tile.IsLan)
            {
                var menu = new ContextMenuStrip();
                var videoMenu = new ToolStripMenuItem("Video source");
                videoMenu.DropDownOpening += (_, _) => FillVideoMenu(videoMenu, tile);
                videoMenu.DropDownItems.Add("â€¦"); // placeholder so the arrow shows
                menu.Items.Add(videoMenu);
                menu.Items.Add("Set video (RTSP) URLâ€¦", null, (_, _) => SetRtspUrl(tile));
                menu.Items.Add("Remove this LAN cameraâ€¦", null, (_, _) => ForgetLanCamera(tile));
                tile.ContextMenuStrip = menu;
                foreach (Control c in tile.Controls) { c.ContextMenuStrip = menu; foreach (Control cc in c.Controls) cc.ContextMenuStrip = menu; }
            }
            _tiles.Add(tile);
            _grid.Controls.Add(tile, i % cols, i / cols);
        }
        _grid.PerformLayout();
        foreach (var t in _tiles) t.Open();

        SelectCamera(_tiles.FirstOrDefault(t => t.CanMove) ?? _tiles[0]);
        if (lanNote != "") _status.Text = lanNote + _status.Text;
        Cursor = Cursors.Default;
    }

    // ---- saved LAN cameras ----

    /// <summary>A saved LAN camera. Video comes from Rtsp, or from the Windows camera named Video.</summary>
    private sealed record LanCam(string Name, string Ip, string Rtsp = null, string Video = null);

    private static bool PortOpen(string ip, int port, int timeoutMs = 600)
    {
        try
        {
            using var c = new System.Net.Sockets.TcpClient();
            return c.ConnectAsync(ip, port).Wait(timeoutMs) && c.Connected;
        }
        catch { return false; }
    }

    private static readonly string LanFile = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PtzCamControl", "lan-cameras.json");
    private List<LanCam> _lanCams = new();

    private void LoadLanCams()
    {
        try { if (File.Exists(LanFile)) _lanCams = JsonSerializer.Deserialize<List<LanCam>>(File.ReadAllText(LanFile)) ?? new(); }
        catch { _lanCams = new(); }
    }

    private void SaveLanCams()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(LanFile)!);
            File.WriteAllText(LanFile, JsonSerializer.Serialize(_lanCams, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex) { _status.Text = "Could not save LAN cameras: " + ex.Message; }
    }

    private void AddLanCamera()
    {
        string ip = Prompt("Add LAN camera", "IP address of the PTZ camera (VISCA over IP, UDP port 52381):", "192.168.1.");
        if (ip == null) return;
        ip = ip.Trim();
        if (!System.Net.IPAddress.TryParse(ip, out _)) { MessageBox.Show(this, $"â€œ{ip}â€ is not a valid IP address.", Text); return; }
        if (_lanCams.Any(c => c.Ip == ip)) { _status.Text = $"{ip} is already in the list."; return; }
        _lanCams.Add(new LanCam($"LAN PTZ {ip}", ip));
        SaveLanCams();
        LoadCameras();
    }

    /// <summary>Lists Windows cameras the LAN camera can use as its picture, plus RTSP/none.</summary>
    private void FillVideoMenu(ToolStripMenuItem menu, CamTile tile)
    {
        menu.DropDownItems.Clear();
        var cur = _lanCams.FirstOrDefault(c => c.Ip == tile.Lan?.Ip);
        var direct = new ToolStripMenuItem(PixyWifiVideo.SourceName + "  â€” EMEET PIXY Wireless, no EMEET STUDIO")
        { Checked = cur?.Video == PixyWifiVideo.SourceName };
        direct.Click += (_, _) => SetLanVideo(tile, PixyWifiVideo.SourceName, null);
        menu.DropDownItems.Add(direct);
        var hidden = new ToolStripMenuItem(EmeetBridge.SourceName + "  â€” for EMEET PIXY Wireless")
        { Checked = cur?.Video == EmeetBridge.SourceName };
        hidden.Click += (_, _) => SetLanVideo(tile, EmeetBridge.SourceName, null);
        menu.DropDownItems.Add(hidden);
        menu.DropDownItems.Add(new ToolStripSeparator());
        foreach (var dev in Camera.List())
        {
            string name = dev.Name;
            var item = new ToolStripMenuItem(name) { Checked = string.Equals(cur?.Video, name, StringComparison.OrdinalIgnoreCase) };
            item.Click += (_, _) => SetLanVideo(tile, name, null);
            menu.DropDownItems.Add(item);
        }
        menu.DropDownItems.Add(new ToolStripSeparator());
        var rtsp = new ToolStripMenuItem("Network stream (RTSP)") { Checked = cur?.Video == null };
        rtsp.Click += (_, _) => SetLanVideo(tile, null, cur?.Rtsp);
        menu.DropDownItems.Add(rtsp);
    }

    private void SetLanVideo(CamTile tile, string device, string rtsp)
    {
        int i = _lanCams.FindIndex(c => c.Ip == tile.Lan?.Ip);
        if (i < 0) return;
        _lanCams[i] = _lanCams[i] with { Video = device, Rtsp = rtsp };
        SaveLanCams();
        LoadCameras();
    }

    private void SetRtspUrl(CamTile tile)
    {
        if (tile?.Lan == null) return;
        var cur = _lanCams.FirstOrDefault(c => c.Ip == tile.Lan.Ip);
        string url = Prompt("Video (RTSP) URL",
            "RTSP stream URL for this camera (blank = auto-detect on port 554):",
            cur?.Rtsp ?? tile.RtspUrl ?? $"rtsp://{tile.Lan.Ip}:554/1");
        if (url == null) return;
        url = url.Trim();
        int i = _lanCams.FindIndex(c => c.Ip == tile.Lan.Ip);
        if (i >= 0) _lanCams[i] = _lanCams[i] with { Rtsp = url == "" ? null : url };
        SaveLanCams();
        LoadCameras();
    }

    private void ForgetLanCamera(CamTile tile)
    {
        if (tile?.Lan == null) return;
        string ip = tile.Lan.Ip;
        if (MessageBox.Show(this, $"Remove the LAN camera {ip} from this app?", Text, MessageBoxButtons.YesNo) != DialogResult.Yes) return;
        _lanCams.RemoveAll(c => c.Ip == ip);
        SaveLanCams();
        LoadCameras();
    }

    private string Prompt(string title, string text, string initial)
    {
        using var f = new Form
        {
            Text = title, FormBorderStyle = FormBorderStyle.FixedDialog, StartPosition = FormStartPosition.CenterParent,
            MinimizeBox = false, MaximizeBox = false, ClientSize = new Size(420, 130), Font = Font,
        };
        var lbl = new Label { Text = text, Left = 12, Top = 12, Width = 396, Height = 36 };
        var box = new TextBox { Text = initial, Left = 12, Top = 52, Width = 396 };
        var ok = new Button { Text = "Add", DialogResult = DialogResult.OK, Left = 232, Top = 88, Width = 84 };
        var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, Left = 324, Top = 88, Width = 84 };
        f.Controls.AddRange(new Control[] { lbl, box, ok, cancel });
        f.AcceptButton = ok; f.CancelButton = cancel;
        f.Shown += (_, _) => { box.Focus(); box.SelectionStart = box.Text.Length; };
        return f.ShowDialog(this) == DialogResult.OK ? box.Text : null;
    }

    /// <summary>Moving (pan/tilt) cameras are listed first.</summary>
    private static bool IsPtz(CameraInfo c)
    {
        try
        {
            using var probe = new Camera(c);
            return probe.GetRange(CamProp.Pan) != null || probe.GetRange(CamProp.Tilt) != null;
        }
        catch { return false; }
    }

    private static string Signature(List<CameraInfo> cams) =>
        string.Join("|", cams.Select(c => c.Name + "@" + c.DevicePath).OrderBy(s => s));

    // ---- notice cameras being plugged in / unplugged, and refresh automatically ----

    private const int WM_DEVICECHANGE = 0x0219, DBT_DEVNODES_CHANGED = 0x0007;
    private string _knownCameras = "";
    private System.Windows.Forms.Timer _deviceTimer;

    protected override void WndProc(ref Message m)
    {
        base.WndProc(ref m);
        if (m.Msg == WM_DEVICECHANGE && (int)m.WParam == DBT_DEVNODES_CHANGED)
        {
            // Windows sends a burst of these while a device installs; wait until it settles.
            _deviceTimer ??= CreateDeviceTimer();
            _deviceTimer.Stop();
            _deviceTimer.Start();
        }
    }

    private System.Windows.Forms.Timer CreateDeviceTimer()
    {
        var t = new System.Windows.Forms.Timer { Interval = 2000 };
        t.Tick += (_, _) =>
        {
            t.Stop();
            if (Signature(Camera.List()) == _knownCameras) return; // a mouse/USB stick etc., not a camera
            string before = _sel?.Info.Name;
            LoadCameras();
            var again = _tiles.FirstOrDefault(x => x.Info.Name == before);
            if (again != null) SelectCamera(again);
            _status.Text = "Camera list changed â€” refreshed automatically.  " + _status.Text;
        };
        return t;
    }

    private void ClearTiles()
    {
        foreach (var t in _tiles) t.Dispose();
        _tiles.Clear();
        _grid.Controls.Clear();
        _grid.ColumnStyles.Clear();
        _grid.RowStyles.Clear();
        _sel = null;
    }

    private void SelectCamera(CamTile tile)
    {
        StopHold(); // stop the previously selected camera before switching
        _sel = tile;
        foreach (var t in _tiles) t.SetSelected(t == tile);

        if (tile == null)
        {
            _controlling.Text = "No camera selected";
            SetupBar(_panBar, null, 0); SetupBar(_tiltBar, null, 0); SetupBar(_zoomBar, null, 0);
            RefreshLabels();
            return;
        }

        _controlling.Text = tile.CanMove ? $"Controlling: {tile.Number}. {tile.Info.Name}"
            : tile.HasPtz ? $"Controlling: {tile.Number}. {tile.Info.Name}\nFixed camera â€” it cannot turn, only zoom."
            : $"Viewing: {tile.Number}. {tile.Info.Name}\nFixed camera â€” it cannot move, so the controls are off.";
        _controlling.ForeColor = tile.CanMove ? Color.FromArgb(0, 120, 215) : Color.FromArgb(150, 90, 0);
        foreach (var c in _moveControls) c.Enabled = tile.HasPtz;
        foreach (var c in _panTiltControls) c.Enabled = tile.CanMove;
        foreach (var c in _zoomControls) c.Enabled = tile.CanZoom;
        SetupBar(_panBar, tile.PanR, tile.Pan);
        SetupBar(_tiltBar, tile.TiltR, tile.Tilt);
        SetupBar(_zoomBar, tile.ZoomR, tile.Zoom);
        RefreshLabels();

        if (tile.IsLan)
        {
            if (!tile.LanOnline)
            {
                _controlling.Text = $"{tile.Number}. {tile.Info.Name}\nNot responding on the network.";
                _status.Text = $"{tile.Info.Name}: no answer from {tile.Lan.Ip} (UDP 52381). Check its cable/power, then Refresh cameras.";
            }
            else
            {
                string vid = tile.LanVideoDevice != null ? $"video from â€œ{tile.LanVideoDevice}â€"
                    : tile.RtspUrl != null ? "live network video (RTSP)" : "control only, no network video";
                if (!tile.CanZoom) vid += " Â· no zoom";
                _status.Text = $"{tile.Info.Name} â€” VISCA over IP (UDP 52381) Â· hold an arrow to move, release to stop Â· {vid}";
                _panVal.Text = _tiltVal.Text = _zoomVal.Text = "hold";
            }
            return;
        }

        var caps = new List<string>();
        if (tile.PanR != null) caps.Add($"Pan {tile.PanR.Min}..{tile.PanR.Max}");
        if (tile.TiltR != null) caps.Add($"Tilt {tile.TiltR.Min}..{tile.TiltR.Max}");
        if (tile.ZoomR != null) caps.Add($"Zoom {tile.ZoomR.Min}..{tile.ZoomR.Max}");
        string fmt = tile.Cam?.FormatInUse != null ? $"  Â·  video {tile.Cam.FormatInUse}" : "";
        _status.Text = caps.Count > 0
            ? $"{tile.Info.Name} â€” PTZ: {string.Join(", ", caps)}{fmt}"
            : $"{tile.Info.Name} â€” fixed camera (no pan/tilt/zoom), view only{fmt}";
    }

    private void SelectIndex(int i)
    {
        if (i >= 0 && i < _tiles.Count) SelectCamera(_tiles[i]);
    }

    // ================= movement (always on the selected camera) =================

    private void Nudge(int dPan, int dTilt, int dZoom)
    {
        var t = _sel;
        if (t?.Cam == null) return;
        int step = (int)_step.Value;
        if (dPan != 0 && t.PanR != null)
        {
            if (_invertPan.Checked) dPan = -dPan;
            t.Pan = Clamp(t.Pan + dPan * step, t.PanR);
            Apply(CamProp.Pan, t.Pan);
        }
        if (dTilt != 0 && t.TiltR != null)
        {
            if (_invertTilt.Checked) dTilt = -dTilt;
            t.Tilt = Clamp(t.Tilt + dTilt * step, t.TiltR);
            Apply(CamProp.Tilt, t.Tilt);
        }
        if (dZoom != 0 && t.ZoomR != null)
        {
            t.Zoom = Clamp(t.Zoom + dZoom * (int)_zoomStep.Value, t.ZoomR);
            Apply(CamProp.Zoom, t.Zoom);
        }
        SyncBars();
    }

    private void GoTo(int pan, int tilt, int zoom)
    {
        var t = _sel;
        if (t?.Cam == null) return;
        if (t.PanR != null) { t.Pan = Clamp(pan, t.PanR); Apply(CamProp.Pan, t.Pan); }
        if (t.TiltR != null) { t.Tilt = Clamp(tilt, t.TiltR); Apply(CamProp.Tilt, t.Tilt); }
        if (t.ZoomR != null) { t.Zoom = Clamp(zoom, t.ZoomR); Apply(CamProp.Zoom, t.Zoom); }
        SyncBars();
    }

    private void Home()
    {
        if (_sel == null) return;
        if (_sel.IsLan) { if (_sel.LanOnline) { LanStopIfMoving(); _sel.Lan.Home(); _status.Text = $"{_sel.Info.Name}: going home"; } return; }
        GoTo(_sel.PanR?.Default ?? 0, _sel.TiltR?.Default ?? 0, _sel.ZoomR?.Min ?? 0);
    }

    private void Apply(CamProp p, int value)
    {
        if (_sel?.Cam == null) return;
        if (!_sel.Cam.Set(p, value)) _status.Text = $"{_sel.Info.Name} rejected {p} = {value}";
        RefreshLabels();
    }

    private void StartHold(int dPan, int dTilt, int dZoom)
    {
        if (_sel?.IsLan == true) { LanStart(dPan, dTilt, dZoom); return; }
        _holdDir = (dPan, dTilt, dZoom);
        Nudge(dPan, dTilt, dZoom);
        _holdTimer.Start();
    }

    private void StopHold()
    {
        _holdTimer.Stop();
        LanStopIfMoving();
    }

    // ---- LAN (VISCA over IP) cameras: move while held, stop on release ----

    private (int pan, int tilt, int zoom)? _lanMoving;
    private readonly System.Windows.Forms.Timer _lanKeySafety = new() { Interval = 1100 };

    private void LanStart(int dPan, int dTilt, int dZoom)
    {
        var lan = _sel?.Lan;
        if (lan == null || !_sel.LanOnline) return;
        if (_lanMoving == (dPan, dTilt, dZoom)) return; // already moving that way
        _lanMoving = (dPan, dTilt, dZoom);
        int camPan = _invertPan.Checked ? -dPan : dPan, camTilt = _invertTilt.Checked ? -dTilt : dTilt;
        if (dZoom != 0) lan.Zoom(dZoom, Math.Clamp(((int)_zoomStep.Value + 1) / 2, 1, 7));
        else lan.Drive(camPan, camTilt, Math.Clamp((int)_step.Value + 3, 1, 24));
        _panVal.Text = dPan < 0 ? "â—€ moving" : dPan > 0 ? "moving â–¶" : "â€”";
        _tiltVal.Text = dTilt > 0 ? "â–² moving" : dTilt < 0 ? "â–¼ moving" : "â€”";
        _zoomVal.Text = dZoom != 0 ? (dZoom > 0 ? "+ zooming" : "âˆ’ zooming") : "â€”";
    }

    private void LanStopIfMoving()
    {
        if (_lanMoving == null) return;
        _sel?.Lan?.Stop();
        _lanMoving = null;
        RefreshLabels();
    }

    /// <summary>Keyboard: every key repeat keeps it moving; KeyUp (or the safety timer) stops it.</summary>
    private void LanKeyPress(int dPan, int dTilt, int dZoom)
    {
        if (_lanMoving != null && _lanMoving != (dPan, dTilt, dZoom)) LanStopIfMoving();
        LanStart(dPan, dTilt, dZoom);
        _lanKeySafety.Stop();
        _lanKeySafety.Start();
    }

    private void LanKeyRelease()
    {
        _lanKeySafety.Stop();
        LanStopIfMoving();
    }

    protected override void OnDeactivate(EventArgs e)
    {
        base.OnDeactivate(e);
        StopHold(); // never leave a LAN camera spinning when the window loses focus
    }

    private void MoveSelected(int dPan, int dTilt, int dZoom)
    {
        if (_sel?.IsLan == true) LanKeyPress(dPan, dTilt, dZoom);
        else Nudge(dPan, dTilt, dZoom);
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        switch (keyData)
        {
            case Keys.Left: MoveSelected(-1, 0, 0); return true;
            case Keys.Right: MoveSelected(1, 0, 0); return true;
            case Keys.Up: MoveSelected(0, 1, 0); return true;
            case Keys.Down: MoveSelected(0, -1, 0); return true;
            case Keys.Add: case Keys.Oemplus: MoveSelected(0, 0, 1); return true;
            case Keys.Subtract: case Keys.OemMinus: MoveSelected(0, 0, -1); return true;
            case Keys.Home: Home(); return true;
            case Keys.Tab:
                if (_tiles.Count > 0) SelectIndex((_tiles.IndexOf(_sel) + 1) % _tiles.Count);
                return true;
            case >= Keys.F1 and <= Keys.F9: SelectIndex(keyData - Keys.F1); return true;
            case >= Keys.D1 and <= Keys.D4: RecallPreset((int)(keyData - Keys.D0)); return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    // ================= presets (stored per camera) =================

    private Control BuildPresets()
    {
        var row = new FlowLayoutPanel { AutoSize = true, Margin = new Padding(0, 4, 0, 0) };
        for (int n = 1; n <= 4; n++)
        {
            int slot = n;
            var b = new Button { Text = slot.ToString(), Width = 58, Height = 36 };
            b.MouseUp += (_, e) =>
            {
                if (e.Button == MouseButtons.Right) SavePreset(slot);
                else if (e.Button == MouseButtons.Left) RecallPreset(slot);
            };
            row.Controls.Add(b);
        }
        return row;
    }

    private void SavePreset(int slot)
    {
        var t = _sel;
        if (t?.IsLan == true)
        {
            if (!t.LanOnline) return;
            t.Lan.SavePreset(slot);
            _status.Text = $"{t.Info.Name}: saved preset {slot} in the camera's memory";
            return;
        }
        if (t?.Cam == null) return;
        _presets[$"{t.Info.Name}#{slot}"] = new[] { t.Pan, t.Tilt, t.Zoom };
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(PresetFile)!);
            File.WriteAllText(PresetFile, JsonSerializer.Serialize(_presets));
            _status.Text = $"{t.Info.Name}: saved preset {slot} (pan {t.Pan}, tilt {t.Tilt}, zoom {t.Zoom})";
        }
        catch (Exception ex) { _status.Text = "Could not save presets: " + ex.Message; }
    }

    private void RecallPreset(int slot)
    {
        var t = _sel;
        if (t?.IsLan == true)
        {
            if (!t.LanOnline) return;
            LanStopIfMoving();
            t.Lan.RecallPreset(slot);
            _status.Text = $"{t.Info.Name}: going to preset {slot} (if nothing happens, right-click {slot} to save it first)";
            return;
        }
        if (t?.Cam == null) return;
        if (_presets.TryGetValue($"{t.Info.Name}#{slot}", out var p) && p.Length == 3)
        {
            GoTo(p[0], p[1], p[2]);
            _status.Text = $"{t.Info.Name}: preset {slot}";
        }
        else _status.Text = $"{t.Info.Name}: preset {slot} is empty â€” right-click it to save the current position.";
    }

    private void LoadPresets()
    {
        try
        {
            if (File.Exists(PresetFile))
                _presets = JsonSerializer.Deserialize<Dictionary<string, int[]>>(File.ReadAllText(PresetFile)) ?? new();
        }
        catch { _presets = new(); }
    }

    // ================= UI helpers =================

    private Control BuildDpad()
    {
        var grid = new TableLayoutPanel { ColumnCount = 3, RowCount = 4, AutoSize = true, Margin = new Padding(20, 4, 0, 4) };
        for (int i = 0; i < 3; i++) grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 72));
        for (int i = 0; i < 4; i++) grid.RowStyles.Add(new RowStyle(SizeType.Absolute, 60));

        grid.Controls.Add(PanTilt(HoldButton("â–²", 0, 1, 0)), 1, 0);
        grid.Controls.Add(PanTilt(HoldButton("â—€", -1, 0, 0)), 0, 1);
        var home = PadButton("âŒ‚");
        home.Click += (_, _) => Home();
        grid.Controls.Add(home, 1, 1);
        grid.Controls.Add(PanTilt(HoldButton("â–¶", 1, 0, 0)), 2, 1);
        grid.Controls.Add(PanTilt(HoldButton("â–¼", 0, -1, 0)), 1, 2);
        grid.Controls.Add(ZoomCtl(HoldButton("Zoom âˆ’", 0, 0, -1)), 0, 3);
        grid.Controls.Add(ZoomCtl(HoldButton("Zoom +", 0, 0, 1)), 2, 3);
        return grid;
    }

    private Button PanTilt(Button b) { _panTiltControls.Add(b); return b; }
    private Button ZoomCtl(Button b) { _zoomControls.Add(b); return b; }

    private Button HoldButton(string text, int dPan, int dTilt, int dZoom)
    {
        var b = PadButton(text);
        b.MouseDown += (_, e) => { if (e.Button == MouseButtons.Left) StartHold(dPan, dTilt, dZoom); };
        b.MouseUp += (_, _) => StopHold();
        b.MouseLeave += (_, _) => StopHold();
        return b;
    }

    private static Button PadButton(string text) => new()
    {
        Text = text, Dock = DockStyle.Fill, Margin = new Padding(3),
        Font = new Font("Segoe UI", text.Length == 1 ? 16f : 9.5f, FontStyle.Bold),
    };

    private static Label Header(string text) => new()
    {
        Text = text, AutoSize = true, Font = new Font("Segoe UI", 9.5f, FontStyle.Bold), Margin = new Padding(0, 12, 0, 2),
    };

    private static FlowLayoutPanel Row(params Control[] controls)
    {
        var p = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0) };
        p.Controls.AddRange(controls);
        return p;
    }

    private static Control SliderRow(string name, TrackBar bar, Label val) =>
        Row(new Label { Text = name, Width = 52, Padding = new Padding(0, 6, 0, 0) }, bar, val);

    private static TrackBar NewBar() => new() { Width = 170, TickStyle = TickStyle.None, Enabled = false };
    private static Label NewValLabel() => new() { Width = 50, Padding = new Padding(0, 6, 0, 0) };

    private static void SetupBar(TrackBar bar, PropRange r, int value)
    {
        bar.Enabled = r != null;
        if (r == null) return;
        // Widen first so setting Min/Max never throws because of the old range.
        bar.Minimum = Math.Min(bar.Minimum, r.Min);
        bar.Maximum = Math.Max(bar.Maximum, r.Max);
        bar.Value = Math.Clamp(value, r.Min, r.Max);
        bar.Minimum = r.Min;
        bar.Maximum = r.Max;
        bar.SmallChange = r.Step;
        bar.LargeChange = Math.Max(r.Step, (r.Max - r.Min) / 10);
    }

    private void SyncBars()
    {
        if (_sel == null) return;
        if (_sel.PanR != null) _panBar.Value = _sel.Pan;
        if (_sel.TiltR != null) _tiltBar.Value = _sel.Tilt;
        if (_sel.ZoomR != null) _zoomBar.Value = _sel.Zoom;
        RefreshLabels();
    }

    private void RefreshLabels()
    {
        _panVal.Text = _sel?.PanR != null ? $"{_sel.Pan}Â°" : "â€”";
        _tiltVal.Text = _sel?.TiltR != null ? $"{_sel.Tilt}Â°" : "â€”";
        _zoomVal.Text = _sel?.ZoomR != null ? $"{_sel.Zoom}" : "â€”";
    }

    private static int Clamp(int v, PropRange r) => Math.Clamp(v, r.Min, r.Max);
}
