using System.IO;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using IPhoneMirror.App.Interop;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Hosting;

namespace IPhoneMirror.App.Services;

/// <summary>
/// 内置网页共享：把当前会话的最新解码帧（BGRA）直接编码为 JPEG 并通过 HTTP 广播，
/// 浏览器打开即可观看。数据来自 Core 的帧缓冲，不截屏、不依赖窗口可见性。
/// </summary>
internal sealed class WebShareService : IDisposable
{
    private const int DefaultPort = 8765;
    private const int MaxSubscribers = 12;

    private readonly Func<VideoFrame?> _frameProvider;
    private readonly Func<string, double, double, Task>? _inputHandler;
    private readonly Func<string, Task>? _buttonHandler;
    private readonly Func<Task>? _startHandler;
    private readonly object _gate = new();
    private readonly List<Channel<byte[]>> _subscribers = new();
    private CancellationTokenSource _pumpCancellation = new();

    private WebApplication? _application;
    private byte[]? _latestJpeg;
    private long _framesPublished;
    private double _encodeMsEma;
    private double _providerMsEma;
    private long _publishedSinceReport;
    private long _reportStarted = Environment.TickCount64;
    private int _quality = 82;
    private int _fps = 30;
    private int _targetWidth = 0;
    private long _lastTimestamp = -1;
    // 连续取不到帧的次数，用于握手期间退避，避免密集探测原生层。
    private int _misses;

    internal WebShareService(Func<VideoFrame?> frameProvider,
        Func<string, double, double, Task>? inputHandler = null,
        Func<string, Task>? buttonHandler = null,
        Func<Task>? startHandler = null)
    {
        _frameProvider = frameProvider ?? throw new ArgumentNullException(nameof(frameProvider));
        _inputHandler = inputHandler;
        _buttonHandler = buttonHandler;
        _startHandler = startHandler;
    }

    internal int Port { get; private set; }

    internal bool IsRunning => _application is not null;

    /// <summary>当前连着的网页观看端数量。</summary>
    internal int ViewerCount
    {
        get { lock (_gate) return _subscribers.Count; }
    }

    /// <summary>已推送给网页的帧总数（累计）。</summary>
    internal long FramesPublished => Interlocked.Read(ref _framesPublished);

    /// <summary>是否已有可用的最新帧（用于界面显示画面状态）。</summary>
    internal bool HasFrame => _latestJpeg is not null;

    /// <summary>当前画质档位：low / medium / high。</summary>
    internal string QualityLevel { get; private set; } = "medium";

    /// <summary>
    /// 是否允许网页端反控（触摸手势 + 硬件按键）。关掉后网页仍可观看，
    /// 但所有输入请求返回 403，避免把设备控制权暴露给同一局域网内的其他人。
    /// </summary>
    internal bool InputEnabled { get; set; } = true;

    internal void Start()
    {
        if (IsRunning) return;
        if (_pumpCancellation.IsCancellationRequested)
        {
            _pumpCancellation.Dispose();
            _pumpCancellation = new CancellationTokenSource();
        }
        _misses = 0;
        _lastTimestamp = -1;
        _latestJpeg = null;
        var port = ResolvePort();
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            ApplicationName = typeof(WebShareService).Assembly.GetName().Name,
            ContentRootPath = AppContext.BaseDirectory,
        });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.AddServerHeader = false;
            options.ListenAnyIP(port);
        });

        var application = builder.Build();
        application.MapGet("/", ServePage);
        application.MapGet("/stream.mjpg", ServeStream);
        application.MapGet("/snapshot.jpg", ServeSnapshot);
        application.MapGet("/status", ServeStatus);
        application.MapPost("/input", ServeInput);
        application.MapPost("/gesture", ServeGesture);
        application.MapPost("/button", ServeButton);
        application.MapPost("/control/start", ServeStartCapture);
        application.MapPost("/quality", ServeQuality);
        application.StartAsync().GetAwaiter().GetResult();
        _application = application;
        Port = port;
        _ = Task.Run(PumpFramesAsync);
    }

    private static int ResolvePort()
    {
        var configured = Environment.GetEnvironmentVariable("IPHONEMIRROR_WEB_PORT");
        return int.TryParse(configured, out var value) && value is > 0 and < 65536
            ? value
            : DefaultPort;
    }

    // ---------------- 帧泵

    private async Task PumpFramesAsync()
    {
        var token = _pumpCancellation.Token;
        var interval = TimeSpan.FromMilliseconds(Math.Max(20, 1000 / Math.Max(1, _fps)));
        while (!token.IsCancellationRequested)
        {
            var iterationStarted = Environment.TickCount64;
            try
            {
                var providerStarted = Environment.TickCount64;
                var frame = _frameProvider();
                var providerMs = Environment.TickCount64 - providerStarted;
                _providerMsEma = _providerMsEma == 0 ? providerMs : _providerMsEma * 0.9 + providerMs * 0.1;
                if (frame is not null)
                {
                    _misses = 0;
                    if (frame.Timestamp100Ns == _lastTimestamp)
                    {
                        await Task.Delay(4, token).ConfigureAwait(false);
                        continue;
                    }
                    _lastTimestamp = frame.Timestamp100Ns;
                    byte[]? jpeg = null;
                    var startedTicks = Environment.TickCount64;
                    double elapsedMs = 0;
                    try
                    {
                        jpeg = EncodeJpeg(frame, _quality);
                        elapsedMs = Environment.TickCount64 - startedTicks;
                    }
                    catch (Exception)
                    {
                        // 帧在编码期间被下一次采集覆盖属于正常竞争，跳过即可。
                    }
                    if (jpeg is not null)
                    {
                        _encodeMsEma = _encodeMsEma == 0 ? elapsedMs : _encodeMsEma * 0.9 + elapsedMs * 0.1;
                        Publish(jpeg);
                        _publishedSinceReport++;
                        var window = Environment.TickCount64 - _reportStarted;
                        if (window >= 5000)
                        {
                            DiagnosticLogger.Info("web_share", "stats",
                                ("fps", Math.Round(_publishedSinceReport * 1000.0 / window, 1)),
                                ("encode_ms", Math.Round(_encodeMsEma, 1)),
                                ("provider_ms", Math.Round(_providerMsEma, 1)),
                                ("kb", jpeg.Length / 1024),
                                ("viewers", ViewerCount));
                            _publishedSinceReport = 0;
                            _reportStarted = Environment.TickCount64;
                        }
                    }
                }
                else
                {
                    _misses++;
                }
            }
            catch (Exception)
            {
                // 会话切换、设备拔出期间取帧会失败，保持泵继续运行。
                _misses++;
            }
            // 按节拍补偿: 处理耗时算进周期, 否则实际帧率会被延时叠加拉低。
            var spent = Environment.TickCount64 - iterationStarted;
            var wait = (long)interval.TotalMilliseconds - spent;
            if (_misses > 0)
            {
                // 握手/无帧期间不要密集探测 Core：每次探测都会进入原生层，
                // 和采集握手线程争 USB，反而拖死 QuickTime 握手（实测 -2104/-2105）。
                wait += Math.Min(_misses * 120L, 900L);
            }
            if (wait < 1) wait = 1;
            try
            {
                await Task.Delay((int)wait, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private byte[] EncodeJpeg(VideoFrame frame, int quality)
    {
        var srcStride = checked((int)frame.Stride);
        var srcWidth = checked((int)frame.Width);
        var srcHeight = checked((int)frame.Height);
        var required = (ulong)frame.Stride * frame.Height;
        if (srcWidth == 0 || srcHeight == 0 || required > int.MaxValue ||
            (ulong)frame.Pixels.Length < required)
        {
            throw new InvalidDataException("invalid frame");
        }

        var pixels = frame.Pixels;
        int dstWidth = srcWidth, dstHeight = srcHeight, dstStride = srcStride;
        byte[] buffer;

        if (_targetWidth > 0 && srcWidth > _targetWidth)
        {
            // 双线性降采样。最近邻在缩小时会直接丢像素, 细字笔画会断成锯齿,
            // 这正是网页上字迹发糊的原因。
            var scale = (double)_targetWidth / srcWidth;
            dstWidth = _targetWidth;
            dstHeight = Math.Max(2, (int)Math.Round(srcHeight * scale));
            dstStride = dstWidth * 4;
            buffer = new byte[dstStride * dstHeight];
            var xRatio = (double)srcWidth / dstWidth;
            var yRatio = (double)srcHeight / dstHeight;
            for (var y = 0; y < dstHeight; y++)
            {
                var srcY = Math.Min(srcHeight - 1, (y + 0.5) * yRatio - 0.5);
                var y0 = (int)Math.Floor(srcY);
                var y1 = Math.Min(srcHeight - 1, y0 + 1);
                if (y0 < 0) y0 = 0;
                var wy = srcY - y0;
                var row0 = y0 * srcStride;
                var row1 = y1 * srcStride;
                var dstRow = y * dstStride;
                for (var x = 0; x < dstWidth; x++)
                {
                    var srcX = Math.Min(srcWidth - 1, (x + 0.5) * xRatio - 0.5);
                    var x0 = (int)Math.Floor(srcX);
                    var x1 = Math.Min(srcWidth - 1, x0 + 1);
                    if (x0 < 0) x0 = 0;
                    var wx = srcX - x0;

                    var p00 = row0 + x0 * 4;
                    var p01 = row0 + x1 * 4;
                    var p10 = row1 + x0 * 4;
                    var p11 = row1 + x1 * 4;
                    var dp = dstRow + x * 4;

                    for (var channel = 0; channel < 3; channel++)
                    {
                        var top = pixels[p00 + channel] * (1 - wx) + pixels[p01 + channel] * wx;
                        var bottom = pixels[p10 + channel] * (1 - wx) + pixels[p11 + channel] * wx;
                        buffer[dp + channel] = (byte)(top * (1 - wy) + bottom * wy + 0.5);
                    }
                    buffer[dp + 3] = 255;
                }
            }
        }
        else
        {
            buffer = pixels.AsSpan(0, (int)required).ToArray();
        }

        var bitmap = BitmapSource.Create(dstWidth, dstHeight, 96, 96,
            PixelFormats.Bgra32, null, buffer, dstStride);
        bitmap.Freeze();

        using var stream = new MemoryStream(48 * 1024);
        var encoder = new JpegBitmapEncoder { QualityLevel = quality };
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        encoder.Save(stream);
        return stream.ToArray();
    }

    private void Publish(byte[] jpeg)
    {
        Channel<byte[]>[] targets;
        lock (_gate)
        {
            _latestJpeg = jpeg;
            _framesPublished++;
            targets = _subscribers.ToArray();
        }
        foreach (var channel in targets)
        {
            channel.Writer.TryWrite(jpeg);
        }
    }

    // ---------------- 请求处理

    private async Task ServePage(HttpContext context)
    {
        context.Response.ContentType = "text/html; charset=utf-8";
        context.Response.Headers.CacheControl = "no-store";
        await context.Response.WriteAsync(PageHtml, context.RequestAborted).ConfigureAwait(false);
    }

    private async Task ServeSnapshot(HttpContext context)
    {
        var frame = _latestJpeg;
        if (frame is null)
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }
        context.Response.ContentType = "image/jpeg";
        context.Response.Headers.CacheControl = "no-store";
        await context.Response.Body.WriteAsync(frame, context.RequestAborted).ConfigureAwait(false);
    }

    private async Task ServeStatus(HttpContext context)
    {
        var payload = JsonSerializer.Serialize(new
        {
            running = IsRunning,
            port = Port,
            frames = Interlocked.Read(ref _framesPublished),
            viewers = ViewerCount,
            hasFrame = _latestJpeg is not null,
        });
        context.Response.ContentType = "application/json";
        await context.Response.WriteAsync(payload, context.RequestAborted).ConfigureAwait(false);
    }

    /// <summary>
    /// 网页反控入口。坐标是相对画面的归一化值(0..1), 直接交给 App 的触控通道。
    /// </summary>
    private async Task ServeInput(HttpContext context)
    {
        if (!InputEnabled)
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }
        if (_inputHandler is null)
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }
        string action;
        double x, y;
        try
        {
            using var document = await JsonDocument.ParseAsync(context.Request.Body,
                cancellationToken: context.RequestAborted).ConfigureAwait(false);
            var root = document.RootElement;
            action = root.GetProperty("action").GetString() ?? "down";
            x = root.GetProperty("x").GetDouble();
            y = root.GetProperty("y").GetDouble();
        }
        catch (Exception)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }
        if (action is not ("down" or "move" or "up") || x is < 0 or > 1 || y is < 0 or > 1)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }
        try
        {
            await _inputHandler(action, x, y).ConfigureAwait(false);
        }
        catch (Exception)
        {
            context.Response.StatusCode = StatusCodes.Status500InternalServerError;
            return;
        }
        context.Response.StatusCode = StatusCodes.Status204NoContent;
    }

    /// <summary>
    /// 批量手势：整条轨迹一次提交，由 App 内部按时间重放。
    /// 逐点 HTTP 往返会让 iOS 把手势判成多段抖动，滑动/长按必须走这里。
    /// </summary>
    private async Task ServeGesture(HttpContext context)
    {
        if (!InputEnabled)
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }
        if (_inputHandler is null)
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }
        var points = new List<(double X, double Y)>();
        var durationMs = 240;
        try
        {
            using var document = await JsonDocument.ParseAsync(context.Request.Body,
                cancellationToken: context.RequestAborted).ConfigureAwait(false);
            var root = document.RootElement;
            if (root.TryGetProperty("durationMs", out var duration) && duration.TryGetInt32(out var ms))
            {
                durationMs = Math.Clamp(ms, 40, 3000);
            }
            foreach (var point in root.GetProperty("points").EnumerateArray())
            {
                points.Add((point.GetProperty("x").GetDouble(), point.GetProperty("y").GetDouble()));
            }
        }
        catch (Exception)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }
        if (points.Count == 0 || points.Any(p => p.X is < 0 or > 1 || p.Y is < 0 or > 1))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }
        try
        {
            var stepMs = points.Count > 1 ? Math.Max(4, durationMs / (points.Count - 1)) : 0;
            await _inputHandler("down", points[0].X, points[0].Y).ConfigureAwait(false);
            for (var index = 1; index < points.Count; index++)
            {
                if (stepMs > 0) await Task.Delay(stepMs, context.RequestAborted).ConfigureAwait(false);
                var isLast = index == points.Count - 1;
                await _inputHandler(isLast ? "up" : "move", points[index].X, points[index].Y)
                    .ConfigureAwait(false);
            }
            if (points.Count == 1)
            {
                await _inputHandler("up", points[0].X, points[0].Y).ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
            context.Response.StatusCode = StatusCodes.Status500InternalServerError;
            return;
        }
        context.Response.StatusCode = StatusCodes.Status204NoContent;
    }

    /// <summary>
    /// 硬件按键：home / lock / siri / volumeup / volumedown / controlcenter /
    /// notificationcenter / dock / appswitcher。走 Indigo 按键表面，比合成
    /// 底部上滑可靠得多（手势会被 Dock 和应用自身手势吞掉）。
    /// </summary>
    private async Task ServeButton(HttpContext context)
    {
        if (!InputEnabled)
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }
        if (_buttonHandler is null)
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }
        string name;
        try
        {
            using var document = await JsonDocument.ParseAsync(context.Request.Body,
                cancellationToken: context.RequestAborted).ConfigureAwait(false);
            name = (document.RootElement.GetProperty("name").GetString() ?? string.Empty)
                .Trim().ToLowerInvariant();
        }
        catch (Exception)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }
        if (name is not ("home" or "lock" or "siri" or "volumeup" or "volumedown" or
            "controlcenter" or "notificationcenter" or "dock" or "appswitcher"))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }
        try
        {
            await _buttonHandler(name).ConfigureAwait(false);
        }
        catch (Exception)
        {
            context.Response.StatusCode = StatusCodes.Status500InternalServerError;
            return;
        }
        context.Response.StatusCode = StatusCodes.Status204NoContent;
    }

    /// <summary>
    /// 触发一次投屏启动。限制为回环地址：服务本身监听 AnyIP，
    /// 局域网内其他机器不应能远程操纵本机的设备会话。
    /// </summary>
    private async Task ServeStartCapture(HttpContext context)
    {
        var remote = context.Connection.RemoteIpAddress;
        if (remote is null || !IPAddress.IsLoopback(remote))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }
        if (_startHandler is null)
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }
        try
        {
            await _startHandler().ConfigureAwait(false);
        }
        catch (Exception)
        {
            context.Response.StatusCode = StatusCodes.Status500InternalServerError;
            return;
        }
        context.Response.StatusCode = StatusCodes.Status204NoContent;
    }

    /// <summary>
    /// 画质档位：low / medium / high。影响 JPEG 质量与帧率上限，
    /// 分辨率由原生侧 IPHONEMIRROR_WEB_WIDTH 决定（默认 900）。
    /// </summary>
    private async Task ServeQuality(HttpContext context)
    {
        string level;
        try
        {
            using var document = await JsonDocument.ParseAsync(context.Request.Body,
                cancellationToken: context.RequestAborted).ConfigureAwait(false);
            level = (document.RootElement.GetProperty("level").GetString() ?? string.Empty)
                .Trim().ToLowerInvariant();
        }
        catch (Exception)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }
        if (!SetQualityLevel(level))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }
        context.Response.StatusCode = StatusCodes.Status204NoContent;
    }

    /// <summary>
    /// 切换画质档位。网页端和桌面端共用同一实现，保证两边显示一致。
    /// </summary>
    internal bool SetQualityLevel(string? level)
    {
        var normalized = (level ?? string.Empty).Trim().ToLowerInvariant();
        switch (normalized)
        {
            case "low":
                _quality = 58;
                _fps = 24;
                break;
            case "medium":
                _quality = 74;
                _fps = 30;
                break;
            case "high":
                _quality = 90;
                _fps = 30;
                break;
            default:
                return false;
        }
        QualityLevel = normalized;
        return true;
    }

    /// <summary>停止 HTTP 服务，保留实例以便再次 Start()。</summary>
    internal void Stop()
    {
        _pumpCancellation.Cancel();
        if (_application is not { } application)
        {
            return;
        }
        _application = null;
        try
        {
            application.StopAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
        }
        catch (Exception)
        {
        }
        try
        {
            ((IAsyncDisposable)application).DisposeAsync().AsTask().Wait(1000);
        }
        catch (Exception)
        {
        }
        lock (_gate)
        {
            foreach (var subscriber in _subscribers)
            {
                subscriber.Writer.TryComplete();
            }
            _subscribers.Clear();
        }
        _latestJpeg = null;
    }

    private async Task ServeStream(HttpContext context)
    {
        var channel = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(1)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false,
        });

        lock (_gate)
        {
            if (_subscribers.Count >= MaxSubscribers)
            {
                context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                return;
            }
            _subscribers.Add(channel);
            if (_latestJpeg is { } current) channel.Writer.TryWrite(current);
        }

        context.Response.ContentType = "multipart/x-mixed-replace; boundary=frame";
        context.Response.Headers.CacheControl = "no-store";

        var boundary = Encoding.ASCII.GetBytes("--frame\r\nContent-Type: image/jpeg\r\nContent-Length: ");
        try
        {
            await using var body = context.Response.Body;
            await foreach (var frame in channel.Reader.ReadAllAsync(context.RequestAborted))
            {
                await body.WriteAsync(boundary, context.RequestAborted).ConfigureAwait(false);
                await body.WriteAsync(Encoding.ASCII.GetBytes(frame.Length + "\r\n\r\n"),
                    context.RequestAborted).ConfigureAwait(false);
                await body.WriteAsync(frame, context.RequestAborted).ConfigureAwait(false);
                await body.WriteAsync(CrLf, context.RequestAborted).ConfigureAwait(false);
                await body.FlushAsync(context.RequestAborted).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (IOException)
        {
        }
        finally
        {
            lock (_gate) _subscribers.Remove(channel);
            channel.Writer.TryComplete();
        }
    }

    private static readonly byte[] CrLf = "\r\n"u8.ToArray();

    // ---------------- 页面

    private const string PageHtml = """
<!doctype html>
<html lang="zh-CN"><head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width,initial-scale=1,maximum-scale=1">
<title>iPhoneMirror 网页共享</title>
<style>
  :root{color-scheme:dark}
  *{box-sizing:border-box}
  body{margin:0;min-height:100vh;background:#0b0d12;color:#e6e9ef;
       font-family:"Segoe UI","PingFang SC","Microsoft YaHei",sans-serif;
       display:flex;flex-direction:column;align-items:center;justify-content:center;gap:12px;padding:16px}
  .bar{display:flex;align-items:center;gap:12px;font-size:13px;color:#8f98a8}
  .dot{width:8px;height:8px;border-radius:50%;background:#31c48d;box-shadow:0 0 10px #31c48d;animation:p 1.8s infinite}
  @keyframes p{50%{opacity:.35}}
  .stage{position:relative;border-radius:24px;overflow:hidden;background:#000;touch-action:none;
         box-shadow:0 24px 70px rgba(0,0,0,.65),0 0 0 1px rgba(255,255,255,.07)}
  .stage img{display:block;height:min(86vh,1200px);width:auto;max-width:100vw;
             image-rendering:auto;pointer-events:none}
  .tip{font-size:12px;color:#5f6875;max-width:640px;text-align:center;line-height:1.6}
  button{background:#181c25;color:#cbd3e0;border:1px solid #2a3040;border-radius:9px;
         padding:7px 13px;font-size:12px;cursor:pointer}
  button:hover{background:#212736;color:#fff}
  button.on{background:#1f6feb;border-color:#3b82f6;color:#fff}
  .keys{display:flex;flex-wrap:wrap;justify-content:center;gap:8px;max-width:min(92vw,560px)}
  .keys button{min-width:64px}
</style></head>
<body>
<div class="bar"><span class="dot"></span><span>实时画面</span><span id="stat">连接中…</span>
  <button id="ctl">控制：关</button>
  <button id="q" onclick="cycleQuality()">画质：高</button>
  <button onclick="fs()">全屏</button></div>
<div class="stage" id="stage"><img id="v" src="/stream.mjpg" alt="iPhone 画面"></div>
<div class="keys">
  <button onclick="key('home')">主屏幕</button>
  <button onclick="key('appswitcher')">多任务</button>
  <button onclick="key('controlcenter')">控制中心</button>
  <button onclick="key('notificationcenter')">通知中心</button>
  <button onclick="key('dock')">程序坞</button>
  <button onclick="key('siri')">Siri</button>
  <button onclick="key('volumeup')">音量+</button>
  <button onclick="key('volumedown')">音量−</button>
  <button onclick="key('lock')">锁屏</button>
</div>
<div class="tip">由 iPhoneMirror 直接输出的解码帧 · 开启「控制」后可在画面上点按/拖动操作手机 · 底部按键走硬件按键通道（需在 App 内已开启有线控制）</div>
<script>
  const img=document.getElementById('v'), stat=document.getElementById('stat');
  const stage=document.getElementById('stage'), ctl=document.getElementById('ctl');
  let control=false, path=[], started=0, lastPush=0;
  img.onload=()=>{stat.textContent='已连接';};
  img.onerror=()=>{stat.textContent='等待画面…';setTimeout(()=>{img.src='/stream.mjpg?t='+Date.now();},2000);};
  ctl.onclick=()=>{control=!control;ctl.textContent='控制：'+(control?'开':'关');ctl.classList.toggle('on',control);};
  function norm(ev){
    const r=img.getBoundingClientRect();
    const x=(ev.clientX-r.left)/r.width, y=(ev.clientY-r.top)/r.height;
    return (x<0||x>1||y<0||y>1) ? null : {x:x,y:y};
  }
  stage.addEventListener('pointerdown',ev=>{
    if(!control) return;
    const p=norm(ev); if(!p) return;
    ev.preventDefault(); stage.setPointerCapture(ev.pointerId);
    path=[p]; started=performance.now(); lastPush=started;
  });
  stage.addEventListener('pointermove',ev=>{
    if(!control||path.length===0) return;
    const now=performance.now(); if(now-lastPush<8) return; lastPush=now;
    const p=norm(ev); if(p) path.push(p);
  });
  function finish(ev){
    if(!control||path.length===0) return;
    const p=norm(ev); if(p) path.push(p);
    const durationMs=Math.max(30, Math.round(performance.now()-started));
    const points=path.slice(-60);
    path=[];
    fetch('/gesture',{method:'POST',headers:{'Content-Type':'application/json'},
      body:JSON.stringify({points:points,durationMs:durationMs})}).catch(()=>{});
  }
  stage.addEventListener('pointerup',finish);
  stage.addEventListener('pointercancel',finish);
  stage.addEventListener('contextmenu',ev=>{ if(control) ev.preventDefault(); });
  function fs(){const e=stage;(e.requestFullscreen||e.webkitRequestFullscreen).call(e);}
  const QLEVELS=['high','medium','low'], QNAMES={'high':'高','medium':'中','low':'低'};
  let qi=0;
  function cycleQuality(){
    qi=(qi+1)%QLEVELS.length;
    fetch('/quality',{method:'POST',headers:{'Content-Type':'application/json'},
      body:JSON.stringify({level:QLEVELS[qi]})}).catch(()=>{});
    document.getElementById('q').textContent='画质：'+QNAMES[QLEVELS[qi]];
  }
  function key(name){
    fetch('/button',{method:'POST',headers:{'Content-Type':'application/json'},
      body:JSON.stringify({name:name})}).catch(()=>{});
  }
</script>
</body></html>
""";

    public void Dispose()
    {
        Stop();
        _pumpCancellation.Dispose();
    }
}
