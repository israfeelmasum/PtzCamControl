using System.Net;
using System.Net.Sockets;
using System.Text;

namespace PtzCamControl;

/// <summary>
/// A PTZ camera controlled over the LAN with VISCA over IP (Sony format, UDP port 52381).
/// Movement is "drive while held": start moving in a direction, then send Stop.
/// </summary>
public sealed class ViscaCamera : IDisposable
{
    public const int ControlPort = 52381;
    public const int SetupPort = 52380;

    private readonly UdpClient _udp = new();
    private readonly IPEndPoint _target;
    private uint _seq;
    private readonly object _lock = new();

    public string Ip { get; }

    public ViscaCamera(string ip, int port = ControlPort)
    {
        Ip = ip;
        _target = new IPEndPoint(IPAddress.Parse(ip), port);
        _udp.Client.ReceiveTimeout = 500;
    }

    // ---------- low level ----------

    private void Send(ushort payloadType, params byte[] visca)
    {
        lock (_lock)
        {
            _seq++;
            var pkt = new byte[8 + visca.Length];
            pkt[0] = (byte)(payloadType >> 8); pkt[1] = (byte)payloadType;
            pkt[2] = (byte)(visca.Length >> 8); pkt[3] = (byte)visca.Length;
            pkt[4] = (byte)(_seq >> 24); pkt[5] = (byte)(_seq >> 16); pkt[6] = (byte)(_seq >> 8); pkt[7] = (byte)_seq;
            Buffer.BlockCopy(visca, 0, pkt, 8, visca.Length);
            try { _udp.Send(pkt, pkt.Length, _target); } catch { /* network hiccup: next command retries */ }
        }
    }

    private void Command(params byte[] visca) => Send(0x0100, visca);

    /// <summary>
    /// Checks the camera answers VISCA at all. Also resets the sequence counter.
    /// Some cameras (e.g. EMEET PIXY Wireless) refuse the version inquiry with an error
    /// reply, which still proves they are there; the pan/tilt inquiry is tried too.
    /// </summary>
    public bool Ping()
    {
        Send(0x0200, 0x01); // control command: reset sequence number
        Drain();
        return Inquire(0x81, 0x09, 0x00, 0x02, 0xFF) != null      // version
            || Inquire(0x81, 0x09, 0x06, 0x12, 0xFF) != null;     // pan/tilt position
    }

    /// <summary>True if the camera reports a zoom position (90 50 …), i.e. it can zoom.</summary>
    public bool HasZoom()
    {
        Thread.Sleep(150); Drain(); // drop late replies to earlier inquiries
        var r = Inquire(0x81, 0x09, 0x04, 0x47, 0xFF);
        return r != null && r.Length >= 2 && r[1] == 0x50;
    }

    /// <summary>Sends an inquiry and returns the first VISCA reply payload (starting 0x90), or null.</summary>
    private byte[] Inquire(params byte[] visca)
    {
        Send(0x0110, visca);
        var deadline = DateTime.UtcNow.AddMilliseconds(700);
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                var ep = new IPEndPoint(IPAddress.Any, 0);
                var r = _udp.Receive(ref ep);
                if (r.Length >= 10 && r[8] == 0x90) return r[8..];
            }
            catch (SocketException) { return null; }
        }
        return null;
    }

    private void Drain()
    {
        try { while (_udp.Available > 0) { var ep = new IPEndPoint(IPAddress.Any, 0); _udp.Receive(ref ep); } }
        catch (SocketException) { }
    }

    // ---------- movement ----------

    /// <summary>dPan: -1 left, +1 right. dTilt: +1 up, -1 down. Speeds: pan 1-24, tilt 1-20.</summary>
    public void Drive(int dPan, int dTilt, int speed)
    {
        byte vv = (byte)Math.Clamp(speed, 1, 0x18), ww = (byte)Math.Clamp(speed, 1, 0x14);
        byte x = dPan < 0 ? (byte)1 : dPan > 0 ? (byte)2 : (byte)3;
        byte y = dTilt > 0 ? (byte)1 : dTilt < 0 ? (byte)2 : (byte)3;
        Command(0x81, 0x01, 0x06, 0x01, vv, ww, x, y, 0xFF);
    }

    /// <summary>dir: +1 zoom in (tele), -1 zoom out (wide). speed 0-7.</summary>
    public void Zoom(int dir, int speed)
    {
        byte p = (byte)Math.Clamp(speed, 0, 7);
        Command(0x81, 0x01, 0x04, 0x07, (byte)((dir > 0 ? 0x20 : 0x30) | p), 0xFF);
    }

    /// <summary>Stops pan/tilt and zoom. Sent twice because UDP can drop a packet.</summary>
    public void Stop()
    {
        for (int i = 0; i < 2; i++)
        {
            Command(0x81, 0x01, 0x06, 0x01, 0x08, 0x08, 0x03, 0x03, 0xFF);
            Command(0x81, 0x01, 0x04, 0x07, 0x00, 0xFF);
        }
    }

    public void Home() => Command(0x81, 0x01, 0x06, 0x04, 0xFF);

    /// <summary>Presets live in the camera's own memory (slot 0-based on the wire).</summary>
    public void SavePreset(int slot) => Command(0x81, 0x01, 0x04, 0x3F, 0x01, (byte)slot, 0xFF);
    public void RecallPreset(int slot) => Command(0x81, 0x01, 0x04, 0x3F, 0x02, (byte)slot, 0xFF);

    public void Dispose() => _udp.Dispose();

    // ---------- discovery ----------

    public sealed record Found(string Ip, string Mac, string Model, string Name, string Mask);

    /// <summary>
    /// Broadcasts the VISCA-over-IP network search (UDP 52380) and collects replies.
    /// Cameras answer even when their IP is on another subnet, so the caller can tell the user.
    /// </summary>
    public static List<Found> Discover(int waitMs = 1200)
    {
        var found = new List<Found>();
        using var u = new UdpClient();
        try { u.Client.Bind(new IPEndPoint(IPAddress.Any, SetupPort)); } catch { /* port busy: replies may still arrive unicast */ }
        u.EnableBroadcast = true;
        u.Client.ReceiveTimeout = 200;

        var probe = new List<byte> { 0x02 };
        probe.AddRange(Encoding.ASCII.GetBytes("ENQ:network"));
        probe.Add(0xFF); probe.Add(0x03);
        var bytes = probe.ToArray();
        try { u.Send(bytes, bytes.Length, new IPEndPoint(IPAddress.Broadcast, SetupPort)); } catch { return found; }

        var deadline = DateTime.UtcNow.AddMilliseconds(waitMs);
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                var ep = new IPEndPoint(IPAddress.Any, 0);
                var data = u.Receive(ref ep);
                var fields = Encoding.Latin1.GetString(data).Split('ÿ', '\u0002', '\u0003')
                    .Select(f => f.Split(':', 2)).Where(p => p.Length == 2)
                    .GroupBy(p => p[0]).ToDictionary(g => g.Key, g => g.First()[1]);
                if (!fields.TryGetValue("IPADR", out var ip)) continue; // our own probe echo, or not a camera
                if (found.Any(f => f.Ip == ip)) continue;
                found.Add(new Found(ip, fields.GetValueOrDefault("MAC", ""), fields.GetValueOrDefault("MODEL", ""),
                                    fields.GetValueOrDefault("NAME", ""), fields.GetValueOrDefault("MASK", "255.255.255.0")));
            }
            catch (SocketException) { }
        }
        return found;
    }

    /// <summary>True when ip is on the same subnet as one of this PC's IPv4 addresses.</summary>
    public static bool IsReachableSubnet(string ip)
    {
        if (!IPAddress.TryParse(ip, out var target)) return false;
        var t = target.GetAddressBytes();
        foreach (var ni in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
            foreach (var ua in ni.GetIPProperties().UnicastAddresses)
            {
                if (ua.Address.AddressFamily != AddressFamily.InterNetwork || ua.IPv4Mask == null) continue;
                var a = ua.Address.GetAddressBytes(); var m = ua.IPv4Mask.GetAddressBytes();
                bool same = true;
                for (int i = 0; i < 4; i++) if ((a[i] & m[i]) != (t[i] & m[i])) same = false;
                if (same) return true;
            }
        }
        return false;
    }
}
