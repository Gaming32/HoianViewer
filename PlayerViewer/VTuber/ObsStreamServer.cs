using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;

namespace PlayerViewer.VTuber
{
    /// <summary>
    /// Embedded HTTP + WebSocket server for OBS Browser Source (true alpha-transparent
    /// WebGL2 canvas streaming over localhost) AND an optional zero-install browser
    /// MediaPipe webcam face tracker at <c>/tracker</c>.
    /// </summary>
    public sealed class ObsStreamServer : IDisposable
    {
        readonly FaceTrackState _trackState;
        HttpListener _listener;
        CancellationTokenSource _cts;

        readonly ConcurrentDictionary<int, VideoClient> _clients = new();
        int _nextClientId;

        readonly object _frameLock = new();
        byte[] _latestPacket; // [4B width][4B height][bottom-up RGBA8]
        int _latestW, _latestH;
        long _frameSeq;

        readonly Stopwatch _fpsClock = Stopwatch.StartNew();
        int _fpsFrames;
        public float StreamFps { get; private set; }

        public bool IsRunning => _listener != null && _listener.IsListening;
        public int Port { get; private set; }
        public int ClientCount => _clients.Count;
        public int StreamWidth => _latestW;
        public int StreamHeight => _latestH;
        public string ErrorMessage { get; private set; }

        public string ObsUrl => $"http://127.0.0.1:{Port}/obs";
        public string TrackerUrl => $"http://127.0.0.1:{Port}/tracker";

        public ObsStreamServer(FaceTrackState trackState)
        {
            _trackState = trackState;
        }

        public bool Start(int port)
        {
            Stop();
            ErrorMessage = null;
            Port = port;
            try
            {
                var listener = new HttpListener();
                listener.Prefixes.Add($"http://127.0.0.1:{port}/");
                listener.Start();
                _listener = listener;
                _cts = new CancellationTokenSource();
                var ct = _cts.Token;
                Task.Run(() => AcceptLoop(listener, ct), ct);
                Console.WriteLine($"[VTuber] OBS server listening on {ObsUrl} (browser tracker: {TrackerUrl})");
                return true;
            }
            catch (Exception ex)
            {
                ErrorMessage = $"Port {port} failed: {ex.Message}";
                Console.WriteLine($"[VTuber] OBS server failed on port {port}: {ex.Message}");
                Stop();
                return false;
            }
        }

        public void Stop()
        {
            try
            {
                _cts?.Cancel();
            }
            catch { }

            if (_listener != null)
            {
                try
                {
                    _listener.Stop();
                    _listener.Close();
                }
                catch { }
                _listener = null;
            }

            foreach (var kv in _clients)
                kv.Value.Close();
            _clients.Clear();

            _cts?.Dispose();
            _cts = null;
            StreamFps = 0f;
        }

        /// <summary>
        /// Publishes a newly captured bottom-up RGBA8 frame to all connected OBS Browser Source
        /// clients. Drops frames for slow clients so latency stays at ~1 frame.
        /// </summary>
        public void PushFrame(ReadOnlySpan<byte> rgbaBottomUp, int width, int height)
        {
            if (!IsRunning || width <= 0 || height <= 0)
                return;

            int payloadBytes = width * height * 4;
            if (rgbaBottomUp.Length < payloadBytes)
                return;

            // Only allocate/copy when someone is watching or when snapshot cache is empty
            var packet = new byte[8 + payloadBytes];
            BitConverter.TryWriteBytes(packet.AsSpan(0, 4), width);
            BitConverter.TryWriteBytes(packet.AsSpan(4, 4), height);
            rgbaBottomUp.Slice(0, payloadBytes).CopyTo(packet.AsSpan(8));

            long seq;
            lock (_frameLock)
            {
                _latestPacket = packet;
                _latestW = width;
                _latestH = height;
                seq = ++_frameSeq;
            }

            foreach (var client in _clients.Values)
                client.Signal(packet, seq);

            _fpsFrames++;
            if (_fpsClock.ElapsedMilliseconds >= 500)
            {
                StreamFps = _fpsFrames / (float)_fpsClock.Elapsed.TotalSeconds;
                _fpsFrames = 0;
                _fpsClock.Restart();
            }
        }

        async Task AcceptLoop(HttpListener listener, CancellationToken ct)
        {
            while (!ct.IsCancellationRequested && listener.IsListening)
            {
                HttpListenerContext ctx;
                try
                {
                    ctx = await listener.GetContextAsync().ConfigureAwait(false);
                }
                catch
                {
                    break;
                }
                _ = Task.Run(() => HandleRequestAsync(ctx, ct), ct);
            }
        }

        async Task HandleRequestAsync(HttpListenerContext ctx, CancellationToken ct)
        {
            try
            {
                string path = (ctx.Request.Url?.AbsolutePath ?? "/").TrimEnd('/');
                if (path.Length == 0)
                    path = "/";

                if (ctx.Request.IsWebSocketRequest)
                {
                    if (path == "/ws/video")
                    {
                        var wsCtx = await ctx.AcceptWebSocketAsync(null).ConfigureAwait(false);
                        await HandleVideoSocketAsync(wsCtx.WebSocket, ct).ConfigureAwait(false);
                        return;
                    }
                    if (path == "/ws/track")
                    {
                        var wsCtx = await ctx.AcceptWebSocketAsync(null).ConfigureAwait(false);
                        await HandleTrackSocketAsync(wsCtx.WebSocket, ct).ConfigureAwait(false);
                        return;
                    }
                    ctx.Response.StatusCode = 404;
                    ctx.Response.Close();
                    return;
                }

                switch (path)
                {
                    case "/":
                    case "/obs":
                        await WriteTextAsync(ctx.Response, "text/html; charset=utf-8", ObsHtml)
                            .ConfigureAwait(false);
                        break;
                    case "/tracker":
                        await WriteTextAsync(ctx.Response, "text/html; charset=utf-8", TrackerHtml)
                            .ConfigureAwait(false);
                        break;
                    case "/frame.png":
                        await WritePngSnapshotAsync(ctx.Response).ConfigureAwait(false);
                        break;
                    case "/status":
                        string json = JsonConvert.SerializeObject(
                            new
                            {
                                running = IsRunning,
                                port = Port,
                                width = _latestW,
                                height = _latestH,
                                clients = _clients.Count,
                                streamFps = MathF.Round(StreamFps, 1),
                                trackingActive = _trackState.HasRecentSignal,
                                trackerSource = _trackState.ActiveSource,
                                faceDetected = _trackState.FaceActive,
                            }
                        );
                        await WriteTextAsync(ctx.Response, "application/json", json)
                            .ConfigureAwait(false);
                        break;
                    default:
                        ctx.Response.StatusCode = 404;
                        ctx.Response.Close();
                        break;
                }
            }
            catch
            {
                try
                {
                    ctx.Response.Abort();
                }
                catch { }
            }
        }

        async Task HandleVideoSocketAsync(WebSocket ws, CancellationToken ct)
        {
            int id = Interlocked.Increment(ref _nextClientId);
            var client = new VideoClient(ws);
            _clients[id] = client;

            // Immediately send the most recent frame if one exists
            lock (_frameLock)
            {
                if (_latestPacket != null)
                    client.Signal(_latestPacket, _frameSeq);
            }

            try
            {
                await client.RunAsync(ct).ConfigureAwait(false);
            }
            finally
            {
                _clients.TryRemove(id, out _);
                client.Close();
            }
        }

        async Task HandleTrackSocketAsync(WebSocket ws, CancellationToken ct)
        {
            var buf = new byte[16 * 1024];
            var ms = new MemoryStream();
            try
            {
                while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
                {
                    ms.SetLength(0);
                    WebSocketReceiveResult res;
                    do
                    {
                        res = await ws.ReceiveAsync(buf, ct).ConfigureAwait(false);
                        if (res.MessageType == WebSocketMessageType.Close)
                        {
                            if (ws.State == WebSocketState.CloseReceived)
                                await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", ct)
                                    .ConfigureAwait(false);
                            return;
                        }
                        ms.Write(buf, 0, res.Count);
                    } while (!res.EndOfMessage);

                    if (res.MessageType != WebSocketMessageType.Text)
                        continue;

                    string text = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
                    try
                    {
                        var jo = JObject.Parse(text);
                        var frame = WebcamFaceTracker.ParseTrackingJson(jo);
                        _trackState.PushFrame(in frame, "Browser");
                    }
                    catch { }
                }
            }
            catch { }
            finally
            {
                try
                {
                    ws.Dispose();
                }
                catch { }
            }
        }

        async Task WritePngSnapshotAsync(HttpListenerResponse resp)
        {
            byte[] packet;
            int w, h;
            lock (_frameLock)
            {
                packet = _latestPacket;
                w = _latestW;
                h = _latestH;
            }
            if (packet == null || w <= 0 || h <= 0)
            {
                resp.StatusCode = 503;
                resp.Close();
                return;
            }
            using var img = Image.LoadPixelData<Rgba32>(packet.AsSpan(8, w * h * 4), w, h);
            img.Mutate(x => x.Flip(FlipMode.Vertical));
            using var ms = new MemoryStream();
            img.SaveAsPng(ms);
            byte[] png = ms.ToArray();
            resp.ContentType = "image/png";
            resp.Headers["Cache-Control"] = "no-store";
            resp.ContentLength64 = png.Length;
            await resp.OutputStream.WriteAsync(png).ConfigureAwait(false);
            resp.Close();
        }

        static async Task WriteTextAsync(HttpListenerResponse resp, string contentType, string body)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(body);
            resp.ContentType = contentType;
            resp.Headers["Cache-Control"] = "no-store";
            resp.ContentLength64 = bytes.Length;
            await resp.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
            resp.Close();
        }

        public void Dispose() => Stop();

        sealed class VideoClient
        {
            readonly WebSocket _ws;
            readonly SemaphoreSlim _wake = new(0, 1);
            byte[] _pending;
            long _pendingSeq;
            long _sentSeq;

            public VideoClient(WebSocket ws) => _ws = ws;

            public void Signal(byte[] packet, long seq)
            {
                Volatile.Write(ref _pending, packet);
                Volatile.Write(ref _pendingSeq, seq);
                if (_wake.CurrentCount == 0)
                {
                    try
                    {
                        _wake.Release();
                    }
                    catch { }
                }
            }

            public async Task RunAsync(CancellationToken ct)
            {
                using var linkCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var lct = linkCts.Token;

                // Drain incoming control/close frames so socket disconnect is detected promptly
                var recvTask = Task.Run(
                    async () =>
                    {
                        var tmp = new byte[256];
                        try
                        {
                            while (!lct.IsCancellationRequested && _ws.State == WebSocketState.Open)
                            {
                                var r = await _ws.ReceiveAsync(tmp, lct).ConfigureAwait(false);
                                if (r.MessageType == WebSocketMessageType.Close)
                                {
                                    if (_ws.State == WebSocketState.CloseReceived)
                                        await _ws.CloseOutputAsync(
                                            WebSocketCloseStatus.NormalClosure,
                                            "",
                                            CancellationToken.None
                                        ).ConfigureAwait(false);
                                    linkCts.Cancel();
                                    break;
                                }
                            }
                        }
                        catch { linkCts.Cancel(); }
                    },
                    lct
                );

                try
                {
                    while (!lct.IsCancellationRequested && _ws.State == WebSocketState.Open)
                    {
                        await _wake.WaitAsync(500, lct).ConfigureAwait(false);
                        long seq = Volatile.Read(ref _pendingSeq);
                        if (seq == _sentSeq)
                            continue;
                        byte[] pkt = Volatile.Read(ref _pending);
                        if (pkt == null)
                            continue;
                        _sentSeq = seq;
                        await _ws.SendAsync(
                            pkt,
                            WebSocketMessageType.Binary,
                            endOfMessage: true,
                            lct
                        ).ConfigureAwait(false);
                    }
                }
                catch { }
                finally
                {
                    linkCts.Cancel();
                    try
                    {
                        await recvTask.ConfigureAwait(false);
                    }
                    catch { }
                }
            }

            public void Close()
            {
                try
                {
                    _ws.Abort();
                    _ws.Dispose();
                }
                catch { }
                try
                {
                    _wake.Dispose();
                }
                catch { }
            }
        }

        // Transparent fullscreen WebGL2 OBS Browser Source receiver (with Canvas2D fallback).
        const string ObsHtml = """
<!DOCTYPE html>
<html lang="en">
<head>
<meta charset="utf-8" />
<title>HoianViewer OBS Output</title>
<style>
  html, body {
    margin: 0;
    padding: 0;
    width: 100%;
    height: 100%;
    overflow: hidden;
    background: transparent !important;
  }
  canvas {
    display: block;
    width: 100vw;
    height: 100vh;
    object-fit: contain;
    background: transparent !important;
  }
  #hud {
    position: fixed;
    top: 8px;
    left: 8px;
    padding: 4px 8px;
    border-radius: 6px;
    font: 12px/1.4 monospace;
    color: #fff;
    background: rgba(0, 0, 0, 0.55);
    display: none;
    pointer-events: none;
  }
</style>
</head>
<body>
<canvas id="c"></canvas>
<div id="hud">connecting...</div>
<script>
(() => {
  const canvas = document.getElementById('c');
  const hud = document.getElementById('hud');
  const debug = new URLSearchParams(location.search).has('debug');
  if (debug) hud.style.display = 'block';

  let gl = canvas.getContext('webgl2', { alpha: true, premultipliedAlpha: false, antialias: false, preserveDrawingBuffer: false })
        || canvas.getContext('webgl', { alpha: true, premultipliedAlpha: false, antialias: false, preserveDrawingBuffer: false });
  let ctx2d = null;
  let tex = null;
  let texW = 0, texH = 0;

  if (gl) {
    const vs = gl.createShader(gl.VERTEX_SHADER);
    gl.shaderSource(vs, `
      attribute vec2 aPos;
      varying vec2 vUv;
      void main() {
        vUv = aPos * 0.5 + 0.5;
        gl_Position = vec4(aPos, 0.0, 1.0);
      }
    `);
    gl.compileShader(vs);
    const fs = gl.createShader(gl.FRAGMENT_SHADER);
    gl.shaderSource(fs, `
      precision mediump float;
      varying vec2 vUv;
      uniform sampler2D uTex;
      void main() {
        gl_FragColor = texture2D(uTex, vUv);
      }
    `);
    gl.compileShader(fs);
    const prog = gl.createProgram();
    gl.attachShader(prog, vs);
    gl.attachShader(prog, fs);
    gl.linkProgram(prog);
    gl.useProgram(prog);

    const buf = gl.createBuffer();
    gl.bindBuffer(gl.ARRAY_BUFFER, buf);
    gl.bufferData(gl.ARRAY_BUFFER, new Float32Array([-1,-1, 1,-1, -1,1, 1,1]), gl.STATIC_DRAW);
    const loc = gl.getAttribLocation(prog, 'aPos');
    gl.enableVertexAttribArray(loc);
    gl.vertexAttribPointer(loc, 2, gl.FLOAT, false, 0, 0);

    tex = gl.createTexture();
    gl.bindTexture(gl.TEXTURE_2D, tex);
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MIN_FILTER, gl.LINEAR);
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MAG_FILTER, gl.LINEAR);
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_S, gl.CLAMP_TO_EDGE);
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_T, gl.CLAMP_TO_EDGE);
    gl.pixelStorei(gl.UNPACK_FLIP_Y_WEBGL, false);
    gl.clearColor(0, 0, 0, 0);
  } else {
    ctx2d = canvas.getContext('2d');
  }

  let frames = 0, lastT = performance.now();
  let imgData = null;

  function drawFrame(ab) {
    if (ab.byteLength < 8) return;
    const view = new DataView(ab);
    const w = view.getInt32(0, true);
    const h = view.getInt32(4, true);
    if (w <= 0 || h <= 0 || ab.byteLength < 8 + w * h * 4) return;
    const pixels = new Uint8Array(ab, 8, w * h * 4);

    if (canvas.width !== w || canvas.height !== h) {
      canvas.width = w;
      canvas.height = h;
      if (gl) gl.viewport(0, 0, w, h);
    }

    if (gl) {
      gl.bindTexture(gl.TEXTURE_2D, tex);
      if (w !== texW || h !== texH) {
        gl.texImage2D(gl.TEXTURE_2D, 0, gl.RGBA, w, h, 0, gl.RGBA, gl.UNSIGNED_BYTE, pixels);
        texW = w; texH = h;
      } else {
        gl.texSubImage2D(gl.TEXTURE_2D, 0, 0, 0, w, h, gl.RGBA, gl.UNSIGNED_BYTE, pixels);
      }
      gl.clear(gl.COLOR_BUFFER_BIT);
      gl.drawArrays(gl.TRIANGLE_STRIP, 0, 4);
    } else if (ctx2d) {
      if (!imgData || imgData.width !== w || imgData.height !== h)
        imgData = ctx2d.createImageData(w, h);
      const dst = imgData.data;
      const row = w * 4;
      for (let y = 0; y < h; y++) {
        const srcOff = (h - 1 - y) * row;
        dst.set(pixels.subarray(srcOff, srcOff + row), y * row);
      }
      ctx2d.putImageData(imgData, 0, 0);
    }

    if (debug) {
      frames++;
      const now = performance.now();
      if (now - lastT >= 500) {
        const fps = (frames * 1000 / (now - lastT)).toFixed(1);
        hud.textContent = `${w}x${h} @ ${fps} fps (${gl ? 'WebGL' : '2D'})`;
        frames = 0;
        lastT = now;
      }
    }
  }

  function connect() {
    const proto = location.protocol === 'https:' ? 'wss:' : 'ws:';
    const ws = new WebSocket(`${proto}//${location.host}/ws/video`);
    ws.binaryType = 'arraybuffer';
    ws.onopen = () => { if (debug) hud.textContent = 'connected'; };
    ws.onmessage = (e) => { if (e.data instanceof ArrayBuffer) drawFrame(e.data); };
    ws.onclose = () => {
      if (debug) hud.textContent = 'reconnecting...';
      setTimeout(connect, 1000);
    };
    ws.onerror = () => { try { ws.close(); } catch {} };
  }
  connect();
})();
</script>
</body>
</html>
""";

        // Built-in zero-install browser webcam face tracker using MediaPipe Tasks Vision (WASM/WebGL).
        const string TrackerHtml = """
<!DOCTYPE html>
<html lang="en">
<head>
<meta charset="utf-8" />
<title>HoianViewer Browser Face Tracker</title>
<style>
  body {
    margin: 0;
    padding: 20px;
    background: #14151a;
    color: #eef;
    font: 14px/1.5 system-ui, sans-serif;
    display: flex;
    flex-direction: column;
    align-items: center;
    gap: 12px;
  }
  .row { display: flex; gap: 10px; align-items: center; flex-wrap: wrap; }
  select, button {
    background: #232631;
    color: #eef;
    border: 1px solid #3c4257;
    border-radius: 8px;
    padding: 8px 14px;
    font-size: 14px;
    cursor: pointer;
  }
  button.primary { background: #e8b84b; color: #14151a; font-weight: 600; border-color: #e8b84b; }
  video {
    width: 480px;
    max-width: 92vw;
    border-radius: 12px;
    transform: scaleX(-1);
    background: #000;
    border: 1px solid #2e3344;
  }
  #status { color: #9aa4bf; font-family: monospace; }
</style>
</head>
<body>
  <h2 style="margin:0">HoianViewer Browser Face Tracker (MediaPipe RGB)</h2>
  <div class="row">
    <select id="cam"></select>
    <button id="toggle" class="primary">Start Camera</button>
  </div>
  <div id="status">Ready. Click Start Camera to stream face tracking to HoianViewer.</div>
  <video id="vid" autoplay playsinline muted></video>

<script type="module">
  import vision from "https://cdn.jsdelivr.net/npm/@mediapipe/tasks-vision@0.10.18";
  const { FaceLandmarker, FilesetResolver } = vision;

  const camSel = document.getElementById('cam');
  const toggleBtn = document.getElementById('toggle');
  const statusEl = document.getElementById('status');
  const video = document.getElementById('vid');

  let landmarker = null;
  let stream = null;
  let ws = null;
  let running = false;
  let lastVideoTime = -1;
  let frames = 0, fpsT = performance.now(), fps = 30;

  async function refreshCameras() {
    const devices = await navigator.mediaDevices.enumerateDevices();
    const cams = devices.filter(d => d.kind === 'videoinput');
    camSel.innerHTML = '';
    cams.forEach((c, i) => {
      const opt = document.createElement('option');
      opt.value = c.deviceId;
      opt.textContent = c.label || `Camera ${i + 1}`;
      camSel.appendChild(opt);
    });
  }

  function connectWs() {
    const proto = location.protocol === 'https:' ? 'wss:' : 'ws:';
    ws = new WebSocket(`${proto}//${location.host}/ws/track`);
    ws.onclose = () => { if (running) setTimeout(connectWs, 1000); };
    ws.onerror = () => { try { ws.close(); } catch {} };
  }

  async function initLandmarker() {
    if (landmarker) return;
    statusEl.textContent = 'Loading MediaPipe FaceLandmarker...';
    const fileset = await FilesetResolver.forVisionTasks(
      "https://cdn.jsdelivr.net/npm/@mediapipe/tasks-vision@0.10.18/wasm"
    );
    landmarker = await FaceLandmarker.createFromOptions(fileset, {
      baseOptions: {
        modelAssetPath: "https://storage.googleapis.com/mediapipe-models/face_landmarker/face_landmarker/float16/1/face_landmarker.task",
        delegate: "GPU"
      },
      runningMode: "VIDEO",
      numFaces: 1,
      outputFaceBlendshapes: true,
      outputFacialTransformationMatrixes: true
    });
  }

  function extractPose(m) {
    // Column-major 4x4 matrix from MediaPipe Web
    const r01 = m[4], r11 = m[5];
    const r02 = m[8], r12 = m[9], r22 = m[10];
    const tx = m[12], ty = m[13], tz = m[14];
    const yaw = -Math.atan2(r02, r22) * 180 / Math.PI;
    const pitch = Math.atan2(r12, Math.hypot(r02, r22)) * 180 / Math.PI;
    const roll = -Math.atan2(r01, r11) * 180 / Math.PI;
    return { yaw, pitch, roll, hx: -tx / 25, hy: ty / 25, hz: tz / 25 };
  }

  function loop() {
    if (!running) return;
    const now = performance.now();
    if (video.readyState >= 2 && video.currentTime !== lastVideoTime) {
      lastVideoTime = video.currentTime;
      const res = landmarker.detectForVideo(video, now);
      frames++;
      if (now - fpsT >= 500) {
        fps = frames * 1000 / (now - fpsT);
        frames = 0; fpsT = now;
      }
      const pkt = { ok: false, fps: +fps.toFixed(1) };
      if (res.faceBlendshapes?.length && res.facialTransformationMatrixes?.length) {
        const bs = {};
        for (const c of res.faceBlendshapes[0].categories) bs[c.categoryName] = c.score;
        const p = extractPose(res.facialTransformationMatrixes[0].data);
        const gx = 0.5 * (((bs.eyeLookOutRight||0) + (bs.eyeLookInLeft||0)) - ((bs.eyeLookOutLeft||0) + (bs.eyeLookInRight||0)));
        const gy = 0.5 * (((bs.eyeLookUpLeft||0) + (bs.eyeLookUpRight||0)) - ((bs.eyeLookDownLeft||0) + (bs.eyeLookDownRight||0)));
        Object.assign(pkt, {
          ok: true, ...p, gx, gy,
          bl: bs.eyeBlinkLeft||0, br: bs.eyeBlinkRight||0,
          sql: bs.eyeSquintLeft||0, sqr: bs.eyeSquintRight||0,
          wl: bs.eyeWideLeft||0, wr: bs.eyeWideRight||0,
          jaw: bs.jawOpen||0,
          sml: bs.mouthSmileLeft||0, smr: bs.mouthSmileRight||0,
          frl: bs.mouthFrownLeft||0, frr: bs.mouthFrownRight||0,
          fnl: bs.mouthFunnel||0, pck: bs.mouthPucker||0, mcl: bs.mouthClose||0,
          mul: bs.mouthUpperUpLeft||0, mur: bs.mouthUpperUpRight||0,
          mdl: bs.mouthLowerDownLeft||0, mdr: bs.mouthLowerDownRight||0,
          msl: bs.mouthStretchLeft||0, msr: bs.mouthStretchRight||0,
          mpl: bs.mouthPressLeft||0, mpr: bs.mouthPressRight||0,
          mshl: bs.mouthShrugLower||0, mshu: bs.mouthShrugUpper||0,
          ml: bs.mouthLeft||0, mr: bs.mouthRight||0,
          cp: bs.cheekPuff||0, csl: bs.cheekSquintLeft||0, csr: bs.cheekSquintRight||0,
          biu: bs.browInnerUp||0, bdl: bs.browDownLeft||0, bdr: bs.browDownRight||0,
          bol: bs.browOuterUpLeft||0, bor: bs.browOuterUpRight||0
        });
        statusEl.textContent = `Tracking @ ${fps.toFixed(0)} FPS | yaw=${p.yaw.toFixed(1)} pitch=${p.pitch.toFixed(1)} jaw=${(pkt.jaw*100).toFixed(0)}%`;
      } else {
        statusEl.textContent = `Camera active (${fps.toFixed(0)} FPS) — no face detected`;
      }
      if (ws && ws.readyState === WebSocket.OPEN) ws.send(JSON.stringify(pkt));
    }
    requestAnimationFrame(loop);
  }

  toggleBtn.onclick = async () => {
    if (running) {
      running = false;
      stream?.getTracks().forEach(t => t.stop());
      stream = null;
      try { ws?.close(); } catch {}
      toggleBtn.textContent = 'Start Camera';
      statusEl.textContent = 'Stopped.';
      return;
    }
    try {
      await initLandmarker();
      const constraints = {
        video: camSel.value ? { deviceId: { exact: camSel.value }, width: 640, height: 480 } : { width: 640, height: 480 },
        audio: false
      };
      stream = await navigator.mediaDevices.getUserMedia(constraints);
      video.srcObject = stream;
      await video.play();
      await refreshCameras();
      running = true;
      toggleBtn.textContent = 'Stop Camera';
      connectWs();
      requestAnimationFrame(loop);
    } catch (e) {
      statusEl.textContent = 'Error: ' + e.message;
    }
  };

  navigator.mediaDevices.enumerateDevices().then(refreshCameras).catch(() => {});
</script>
</body>
</html>
""";
    }
}
