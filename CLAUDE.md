# PtzCamControl — project context (handover)

A Windows desktop app (WinForms, .NET 9, C#) to view and control several cameras
side-by-side: USB UVC cameras, a 4K camera over LAN, and an EMEET PIXY Wireless over Wi-Fi.
Click a tile to select a camera; arrow keys / on-screen buttons pan/tilt/zoom the selected one.

This file is the context for continuing the project on another machine. Read it first.

---

## How to build & run

```powershell
cd PtzCamControl
dotnet run
```

- Target: `net9.0-windows`, `UseWindowsForms`. Needs the **.NET 9 SDK** installed.
- **ffmpeg is required for video** from the LAN 4K camera (RTSP) and the PIXY Wireless (Wi-Fi).
  The code looks for `C:\ffmpeg\bin\ffmpeg.exe` first, then `ffmpeg.exe` on PATH.
  Install ffmpeg to `C:\ffmpeg\bin` (ffmpeg.exe + ffprobe.exe) on the new machine.
- `pixy-wireless-session.json` must sit next to the built exe — the csproj copies it to the
  output dir (`CopyToOutputDirectory=PreserveNewest`). Without it the PIXY Wi-Fi video can't start.
- Firewall: inbound UDP must be allowed for the app so the camera's video reaches it
  (UDP 59380 for PIXY; the RTSP path is outbound). If video never arrives, check Windows Firewall.

---

## Camera inventory (as last configured)

Runtime config lives at `%APPDATA%\PtzCamControl\lan-cameras.json` (NOT shipped in the app;
a copy is included here as `lan-cameras.sample.json` — copy it to that path on the new machine
and set the camera IPs for YOUR network). The IPs below are placeholders — replace them:

```json
[
  { "Name": "LAN PTZ", "Ip": "192.168.1.240" },
  { "Name": "PIXY Wireless (Wi-Fi)", "Ip": "192.168.1.90", "Video": "PIXY Wi-Fi (direct)" }
]
```

- **USB UVC cameras** — auto-enumerated via DirectShow. PTZ through `IAMCameraControl`.
- **4K camera (LAN)** — control via VISCA-over-IP; video via RTSP+ffmpeg.
  Give it a router IP reservation so its address stays fixed.
- **EMEET PIXY Wireless (Wi-Fi)** — control via VISCA-over-IP; video via the direct Wi-Fi
  method below (no EMEET software needed). Join the camera to your Wi-Fi first (via EMEET once).

Camera IPs depend on your LAN. On a different network they will differ — rediscover
(the app broadcasts a VISCA-IP discovery) or set them in the json.

---

## Source files

- **Program.cs** — entry point.
- **MainForm.cs** — grid of `CamTile`s, camera loading + LAN discovery, keyboard handling
  (arrow keys = pan/tilt, +/- = zoom), the per-tile video-source menu, save/load of `lan-cameras.json`.
- **CamTile.cs** — one camera on screen (`Panel` subclass). `Open()` picks the video source:
  `PixyWifiVideo` / `EmeetBridge` / a Windows camera (DirectShow) / RTSP. Note: camera/range
  fields are public **fields** not properties (WinForms designer rejects settable props → WFO1000).
- **Camera.cs** — USB camera via DirectShow: enumerate, read PTZ ranges, get/set, start preview,
  pick a 1280x720 MJPEG/YUY2 format (avoids heavy 4K/H264 black-preview).
- **Native.cs** — DirectShow COM interop. The PIN_CATEGORY GUIDs must end `...0000C0CC16BA`
  (wrong GUID = `RenderStream 0x80070057`).
- **ViscaCamera.cs** — VISCA over IP (UDP 52381, Sony 8-byte header). Drive/Zoom/Stop/Home,
  presets, `Ping()`, `HasZoom()`, `Discover()` (UDP 52380 broadcast). **VISCA is an open standard**
  and works independently of any vendor software — this is why control always works.
- **RtspVideo.cs** — ffmpeg subprocess, RTSP → raw bgr24 frames → PictureBox (the 4K LAN camera).
- **PixyWifiVideo.cs** — THE key file. Live PIXY Wireless video over Wi-Fi without EMEET (see below).
- **EmeetBridge.cs** — fallback only: runs EMEET STUDIO hidden off-screen and screen-scrapes its
  preview via PrintWindow. Superseded by PixyWifiVideo; keep as a backup path.
- **pixy-wireless-session.json** — recorded EMEET↔camera session (startup + heartbeat), hex-encoded.
  This is what makes the direct Wi-Fi video possible. Ships next to the exe.

---

## How PIXY Wireless video works WITHOUT EMEET software (the core achievement)

The camera will not stream video until it receives a correct "start" message on its control port.
EMEET's control protocol (TCP **2023**) is **encrypted/proprietary** — we did NOT decrypt it.
Instead:

1. We captured EMEET STUDIO's real traffic to this camera (Windows `pktmon` → pcapng → parsed).
2. We saved EMEET's exact startup exchange and its ~1.1s heartbeat into `pixy-wireless-session.json`.
3. `PixyWifiVideo` **replays** that recorded startup to TCP 2023, then keeps replaying the heartbeat
   every 1.1s (the camera stops after ~20s of silence). The camera can't tell it isn't EMEET, so it
   starts pushing video. (Lock-and-key analogy: we photocopied EMEET's key rather than learning to cut one.)
4. The camera pushes **RIST** video to this PC on UDP **59380**. Each packet is
   GRE(4B) + RIST port header(4B) + RTP(12B) + MPEG-TS. `TryGetTs()` strips those layers
   (checks `d[2]==0x88 && d[3]==0xB6`, RTP payload type 33) and feeds the MPEG-TS to ffmpeg.
5. The TS payload (**H.264 1080p**) is **not encrypted** — only the control channel is — so ffmpeg
   decodes it straight to raw frames shown in the tile. A small reorder buffer handles UDP reordering.
6. `SupervisorLoop` reconnects if video stalls (>8s, or >15s before first frame).

Important: the camera streams video to whatever PC IP it was paired with (learned during EMEET
setup, stored in the camera — not in this json). The `pcIp` field here is only a display hint and
has been blanked. On a new machine/network, if video never comes, re-pair the camera once with
EMEET so it learns the new destination (or re-record the session). Also check: EMEET STUDIO must be
CLOSED (it grabs UDP 59380), and the firewall must allow inbound UDP on port 59380.

### Re-recording the session (only if needed on a new network/PC)
If the replayed session no longer triggers video (camera re-paired, firmware change, different PC IP):
install EMEET STUDIO, run it with the camera live, capture the TCP-2023 traffic with `pktmon`, and
rebuild `pixy-wireless-session.json` (startup messages + one heartbeat cycle, hex-encoded, with the
new `pcIp`/`pcUdpPort`). The scripts used for this were throwaway probes in the scratch folder.

---

## Known state / next steps

- PIXY Wireless: video + control both working from this app with EMEET uninstalled (verified).
- 4K LAN camera: set a router IP reservation for the LAN and Wi-Fi cameras so their addresses
  don't change between sessions.
- No git repo yet. Consider `git init` on the new machine.
- The scratch workspace this was built in is temporary; this zip is the durable copy.
