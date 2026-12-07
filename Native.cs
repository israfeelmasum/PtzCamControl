// Minimal DirectShow COM interop: just what is needed to list cameras,
// show a live preview, and drive UVC Pan / Tilt / Zoom (IAMCameraControl).
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;

namespace PtzCamControl;

internal static class DsGuids
{
    public static readonly Guid CLSID_SystemDeviceEnum      = new("62BE5D10-60EB-11d0-BD3B-00A0C911CE86");
    public static readonly Guid CLSID_VideoInputCategory    = new("860BB310-5D01-11d0-BD3B-00A0C911CE86");
    public static readonly Guid CLSID_FilterGraph           = new("E436EBB3-524F-11CE-9F53-0020AF0BA770");
    public static readonly Guid CLSID_CaptureGraphBuilder2  = new("BF87B6E1-8C27-11D0-B3F0-00AA003761C5");
    public static readonly Guid IID_IBaseFilter             = new("56A86895-0AD4-11CE-B03A-0020AF0BA770");
    public static readonly Guid PIN_CATEGORY_PREVIEW        = new("FB6C4282-0353-11D1-905F-0000C0CC16BA");
    public static readonly Guid PIN_CATEGORY_CAPTURE        = new("FB6C4281-0353-11D1-905F-0000C0CC16BA");
    public static readonly Guid MEDIATYPE_Video             = new("73646976-0000-0010-8000-00AA00389B71");
    public static readonly Guid MEDIASUBTYPE_MJPG           = new("47504A4D-0000-0010-8000-00AA00389B71");
    public static readonly Guid MEDIASUBTYPE_YUY2           = new("32595559-0000-0010-8000-00AA00389B71");
    public static readonly Guid FORMAT_VideoInfo            = new("05589F80-C356-11CE-BF01-00AA0055595A");
    public static readonly Guid IID_IAMStreamConfig         = new("C6E13340-30AC-11d0-A18C-00A0C9118956");
}

/// <summary>UVC camera-control properties (KS / DirectShow numbering).</summary>
public enum CamProp { Pan = 0, Tilt = 1, Roll = 2, Zoom = 3, Exposure = 4, Iris = 5, Focus = 6 }

[ComImport, Guid("29840822-5B84-11D0-BD3B-00A0C911CE86"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface ICreateDevEnum
{
    [PreserveSig] int CreateClassEnumerator([In] ref Guid category, out IEnumMoniker enumMoniker, int flags);
}

[ComImport, Guid("55272A00-42CB-11CE-8135-00AA004BB851"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IPropertyBag
{
    [PreserveSig] int Read([MarshalAs(UnmanagedType.LPWStr)] string name, out object value, IntPtr errorLog);
    [PreserveSig] int Write([MarshalAs(UnmanagedType.LPWStr)] string name, ref object value);
}

// Methods are never called on this one; it only exists so the marshaller QIs for IBaseFilter.
[ComImport, Guid("56A86895-0AD4-11CE-B03A-0020AF0BA770"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IBaseFilter { }

[ComImport, Guid("C6E13370-30AC-11d0-A18C-00A0C9118956"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAMCameraControl
{
    [PreserveSig] int GetRange(CamProp prop, out int min, out int max, out int step, out int def, out int flags);
    [PreserveSig] int Set(CamProp prop, int value, int flags);
    [PreserveSig] int Get(CamProp prop, out int value, out int flags);
}

// IGraphBuilder : IFilterGraph — only the first slot (AddFilter) is used.
[ComImport, Guid("56A868A9-0AD4-11CE-B03A-0020AF0BA770"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IGraphBuilder
{
    [PreserveSig] int AddFilter([MarshalAs(UnmanagedType.Interface)] IBaseFilter filter, [MarshalAs(UnmanagedType.LPWStr)] string name);
}

[ComImport, Guid("93E5A4E0-2D50-11d2-ABFA-00A0C9C6E38D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface ICaptureGraphBuilder2
{
    [PreserveSig] int SetFiltergraph([MarshalAs(UnmanagedType.Interface)] IGraphBuilder graph);
    [PreserveSig] int GetFiltergraph(out IntPtr graph);
    [PreserveSig] int SetOutputFileName(IntPtr a, IntPtr b, IntPtr c, IntPtr d);
    [PreserveSig] int FindInterface(
        [In] ref Guid category, [In] ref Guid mediaType,
        [MarshalAs(UnmanagedType.Interface)] IBaseFilter filter,
        [In] ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object result);
    [PreserveSig] int RenderStream(
        [In] ref Guid category, [In] ref Guid mediaType,
        [MarshalAs(UnmanagedType.IUnknown)] object source,
        [MarshalAs(UnmanagedType.Interface)] IBaseFilter compressor,
        [MarshalAs(UnmanagedType.Interface)] IBaseFilter renderer);
}

[StructLayout(LayoutKind.Sequential)]
internal struct AMMediaType
{
    public Guid majorType, subType;
    public int fixedSizeSamples, temporalCompression, sampleSize;
    public Guid formatType;
    public IntPtr unk;
    public int cbFormat;
    public IntPtr pbFormat;
}

[ComImport, Guid("C6E13340-30AC-11d0-A18C-00A0C9118956"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAMStreamConfig
{
    [PreserveSig] int SetFormat(IntPtr mediaType);
    [PreserveSig] int GetFormat(out IntPtr mediaType);
    [PreserveSig] int GetNumberOfCapabilities(out int count, out int size);
    [PreserveSig] int GetStreamCaps(int index, out IntPtr mediaType, IntPtr caps);
}

[ComImport, Guid("56A868B1-0AD4-11CE-B03A-0020AF0BA770"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
internal interface IMediaControl
{
    [PreserveSig] int Run();
    [PreserveSig] int Pause();
    [PreserveSig] int Stop();
}

[ComImport, Guid("56A868B4-0AD4-11CE-B03A-0020AF0BA770"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
internal interface IVideoWindow
{
    [PreserveSig] int put_Caption([MarshalAs(UnmanagedType.BStr)] string v);
    [PreserveSig] int get_Caption([MarshalAs(UnmanagedType.BStr)] out string v);
    [PreserveSig] int put_WindowStyle(int v);
    [PreserveSig] int get_WindowStyle(out int v);
    [PreserveSig] int put_WindowStyleEx(int v);
    [PreserveSig] int get_WindowStyleEx(out int v);
    [PreserveSig] int put_AutoShow(int v);
    [PreserveSig] int get_AutoShow(out int v);
    [PreserveSig] int put_WindowState(int v);
    [PreserveSig] int get_WindowState(out int v);
    [PreserveSig] int put_BackgroundPalette(int v);
    [PreserveSig] int get_BackgroundPalette(out int v);
    [PreserveSig] int put_Visible(int v);
    [PreserveSig] int get_Visible(out int v);
    [PreserveSig] int put_Left(int v);
    [PreserveSig] int get_Left(out int v);
    [PreserveSig] int put_Width(int v);
    [PreserveSig] int get_Width(out int v);
    [PreserveSig] int put_Top(int v);
    [PreserveSig] int get_Top(out int v);
    [PreserveSig] int put_Height(int v);
    [PreserveSig] int get_Height(out int v);
    [PreserveSig] int put_Owner(IntPtr hwnd);
    [PreserveSig] int get_Owner(out IntPtr hwnd);
    [PreserveSig] int put_MessageDrain(IntPtr hwnd);
    [PreserveSig] int get_MessageDrain(out IntPtr hwnd);
    [PreserveSig] int get_BorderColor(out int v);
    [PreserveSig] int put_BorderColor(int v);
    [PreserveSig] int get_FullScreenMode(out int v);
    [PreserveSig] int put_FullScreenMode(int v);
    [PreserveSig] int SetWindowForeground(int focus);
    [PreserveSig] int NotifyOwnerMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam);
    [PreserveSig] int SetWindowPosition(int left, int top, int width, int height);
}
