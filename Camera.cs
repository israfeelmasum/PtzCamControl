using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;

namespace PtzCamControl;

public sealed record CameraInfo(string Name, string DevicePath, int Index)
{
    public override string ToString() => Name;
}

public sealed record PropRange(int Min, int Max, int Step, int Default);

/// <summary>One opened camera: live preview + UVC Pan/Tilt/Zoom control.</summary>
public sealed class Camera : IDisposable
{
    private const int CameraControlFlagsManual = 0x2;
    private const int WS_CHILD = 0x40000000, WS_CLIPSIBLINGS = 0x04000000, WS_CLIPCHILDREN = 0x02000000;

    private object _filter;
    private IAMCameraControl _control;
    private IGraphBuilder _graph;
    private ICaptureGraphBuilder2 _builder;
    private IMediaControl _media;
    private IVideoWindow _video;

    public CameraInfo Info { get; }
    public bool HasPreview => _video != null;

    // ---------- enumeration ----------

    public static List<CameraInfo> List()
    {
        var result = new List<CameraInfo>();
        int i = 0;
        foreach (var m in EnumMonikers())
        {
            string name = "Camera", path = "";
            try
            {
                Guid bagId = typeof(IPropertyBag).GUID;
                m.BindToStorage(null, null, ref bagId, out object bagObj);
                var bag = (IPropertyBag)bagObj;
                if (bag.Read("FriendlyName", out object fn, IntPtr.Zero) == 0) name = fn as string ?? name;
                if (bag.Read("DevicePath", out object dp, IntPtr.Zero) == 0) path = dp as string ?? "";
                Marshal.ReleaseComObject(bagObj);
            }
            catch { /* keep defaults */ }
            result.Add(new CameraInfo(name, path, i++));
            Marshal.ReleaseComObject(m);
        }
        return result;
    }

    private static IEnumerable<IMoniker> EnumMonikers()
    {
        var devEnum = (ICreateDevEnum)Activator.CreateInstance(Type.GetTypeFromCLSID(DsGuids.CLSID_SystemDeviceEnum)!)!;
        Guid cat = DsGuids.CLSID_VideoInputCategory;
        if (devEnum.CreateClassEnumerator(ref cat, out IEnumMoniker em, 0) != 0 || em == null) yield break;
        var one = new IMoniker[1];
        while (em.Next(1, one, IntPtr.Zero) == 0) yield return one[0];
        Marshal.ReleaseComObject(em);
        Marshal.ReleaseComObject(devEnum);
    }

    // ---------- open / preview ----------

    public Camera(CameraInfo info)
    {
        Info = info;
        int i = 0;
        foreach (var m in EnumMonikers())
        {
            if (i++ == info.Index)
            {
                Guid iid = DsGuids.IID_IBaseFilter;
                m.BindToObject(null, null, ref iid, out _filter);
            }
            Marshal.ReleaseComObject(m);
        }
        if (_filter == null) throw new InvalidOperationException("Camera not found: " + info.Name);
        _control = _filter as IAMCameraControl; // null if the camera has no PTZ/UVC controls
    }

    /// <summary>Starts the live video inside the given control. Returns an error message or null.</summary>
    public string StartPreview(Control host)
    {
        try
        {
            _graph = (IGraphBuilder)Activator.CreateInstance(Type.GetTypeFromCLSID(DsGuids.CLSID_FilterGraph)!)!;
            _builder = (ICaptureGraphBuilder2)Activator.CreateInstance(Type.GetTypeFromCLSID(DsGuids.CLSID_CaptureGraphBuilder2)!)!;
            Check(_builder.SetFiltergraph(_graph), "SetFiltergraph");
            Check(_graph.AddFilter((IBaseFilter)_filter, "Camera"), "AddFilter");

            // 4K cameras default to a huge (often H.264) stream that DirectShow can't render
            // by itself, so pick a light format first: 1280x720 MJPEG, else YUY2.
            FormatInUse = SelectPreviewFormat(1280, 720);

            Guid type = DsGuids.MEDIATYPE_Video;
            Guid cat = DsGuids.PIN_CATEGORY_PREVIEW;
            int hr = _builder.RenderStream(ref cat, ref type, _filter, null, null);
            Diag += $" preview=0x{hr:X8}";
            if (hr < 0)
            {
                cat = DsGuids.PIN_CATEGORY_CAPTURE;
                hr = _builder.RenderStream(ref cat, ref type, _filter, null, null);
                Diag += $" capture=0x{hr:X8}";
                Check(hr, "RenderStream");
            }

            _video = (IVideoWindow)_graph;
            _video.put_Owner(host.Handle);
            _video.put_WindowStyle(WS_CHILD | WS_CLIPSIBLINGS | WS_CLIPCHILDREN);
            _video.put_MessageDrain(host.Handle);
            Resize(host.ClientSize);
            _video.put_Visible(-1);

            _media = (IMediaControl)_graph;
            Check(_media.Run(), "Run");
            return null;
        }
        catch (Exception ex)
        {
            return "Preview unavailable (" + ex.Message + "). Is the camera open in another app?\n" + Diag;
        }
    }

    public string FormatInUse { get; private set; }
    public string Diag { get; private set; } = "";

    private string SelectPreviewFormat(int wantW, int wantH)
    {
        Guid cat = DsGuids.PIN_CATEGORY_CAPTURE, type = DsGuids.MEDIATYPE_Video, iid = DsGuids.IID_IAMStreamConfig;
        int fhr = _builder.FindInterface(ref cat, ref type, (IBaseFilter)_filter, ref iid, out object o);
        Diag += $"find=0x{fhr:X8}";
        if (fhr < 0 || o is not IAMStreamConfig cfg) return null;

        int chr = cfg.GetNumberOfCapabilities(out int count, out int size);
        Diag += $" caps=0x{chr:X8} n={count} sz={size}";
        if (chr < 0) return null;
        IntPtr caps = Marshal.AllocCoTaskMem(Math.Max(size, 256));
        IntPtr best = IntPtr.Zero;
        int bestScore = int.MaxValue;
        string bestName = null;
        try
        {
            for (int i = 0; i < count; i++)
            {
                if (cfg.GetStreamCaps(i, out IntPtr pmt, caps) < 0 || pmt == IntPtr.Zero) continue;
                var mt = Marshal.PtrToStructure<AMMediaType>(pmt);
                int score = int.MaxValue;
                string name = null;
                if (mt.formatType == DsGuids.FORMAT_VideoInfo && mt.pbFormat != IntPtr.Zero && mt.cbFormat >= 88)
                {
                    int w = Marshal.ReadInt32(mt.pbFormat, 52), h = Math.Abs(Marshal.ReadInt32(mt.pbFormat, 56));
                    int sizePenalty = Math.Abs(w - wantW) + Math.Abs(h - wantH);
                    if (mt.subType == DsGuids.MEDIASUBTYPE_MJPG) { score = sizePenalty; name = $"{w}x{h} MJPEG"; }
                    else if (mt.subType == DsGuids.MEDIASUBTYPE_YUY2) { score = sizePenalty + 100000; name = $"{w}x{h} YUY2"; }
                    if (score < bestScore) { _videoW = w; _videoH = h; }
                }
                if (score < bestScore) { FreeMediaType(best); best = pmt; bestScore = score; bestName = name; }
                else FreeMediaType(pmt);
            }
            int shr = best != IntPtr.Zero ? cfg.SetFormat(best) : -1;
            Diag += $" best={bestName} set=0x{shr:X8}";
            return shr >= 0 ? bestName : null;
        }
        finally
        {
            FreeMediaType(best);
            Marshal.FreeCoTaskMem(caps);
            Marshal.ReleaseComObject(cfg);
        }
    }

    private static void FreeMediaType(IntPtr pmt)
    {
        if (pmt == IntPtr.Zero) return;
        var mt = Marshal.PtrToStructure<AMMediaType>(pmt);
        if (mt.pbFormat != IntPtr.Zero) Marshal.FreeCoTaskMem(mt.pbFormat);
        if (mt.unk != IntPtr.Zero) Marshal.Release(mt.unk);
        Marshal.FreeCoTaskMem(pmt);
    }

    private int _videoW = 16, _videoH = 9;

    /// <summary>Fits the video into the host area keeping its aspect ratio (black bars around it).</summary>
    public void Resize(Size size)
    {
        if (_video == null) return;
        int w = Math.Max(1, size.Width), h = Math.Max(1, size.Height);
        int fitW = w, fitH = (int)((long)w * _videoH / _videoW);
        if (fitH > h) { fitH = h; fitW = (int)((long)h * _videoW / _videoH); }
        _video.SetWindowPosition((w - fitW) / 2, (h - fitH) / 2, Math.Max(1, fitW), Math.Max(1, fitH));
    }

    // ---------- PTZ ----------

    public PropRange GetRange(CamProp p)
    {
        if (_control == null) return null;
        return _control.GetRange(p, out int min, out int max, out int step, out int def, out _) == 0
            ? new PropRange(min, max, Math.Max(1, step), def)
            : null;
    }

    public int? Get(CamProp p) =>
        _control != null && _control.Get(p, out int v, out _) == 0 ? v : null;

    public bool Set(CamProp p, int value) =>
        _control != null && _control.Set(p, value, CameraControlFlagsManual) == 0;

    private static void Check(int hr, string what)
    {
        if (hr < 0) throw new COMException($"{what} failed, 0x{hr:X8}", hr);
    }

    public void Dispose()
    {
        try { _media?.Stop(); } catch { }
        try { if (_video != null) { _video.put_Visible(0); _video.put_Owner(IntPtr.Zero); } } catch { }
        foreach (var o in new object[] { _builder, _graph, _filter })
            if (o != null && Marshal.IsComObject(o)) Marshal.ReleaseComObject(o);
        _media = null; _video = null; _graph = null; _builder = null; _filter = null; _control = null;
    }
}
