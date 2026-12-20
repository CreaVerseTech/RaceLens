using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using RaceLens.Core;
using SIPSorcery.Net;
using SIPSorcery.SIP.App;

namespace RaceLens.WebRTC;

/// <summary>
/// 托管手机端页面的极简 HTTP 服务 + WebRTC 收流。
/// 用裸 TcpListener 而不是 Kestrel：不依赖 ASP.NET Core 运行时，用户机器双击就能跑。
/// 浏览器 getUserMedia → canvas → JPEG → DataChannel 分片 → 这里重组并解码成 BGRA。
/// </summary>
public sealed class WebRtcReceiver : IAsyncDisposable
{
    private readonly FrameBus _bus = new();
    private readonly Channel<byte[]> _decodeQueue = Channel.CreateBounded<byte[]>(
        new BoundedChannelOptions(3)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false,
        });

    private readonly object _peerGate = new();
    private readonly CancellationTokenSource _cts = new();

    private TcpListener? _listener;
    private TcpListener? _httpListener;
    private X509Certificate2? _cert;
    private RTCPeerConnection? _peer;
    private FrameAssembler _assembler = new();
    private Task? _acceptLoop;
    private Task? _httpLoop;
    private Task? _decodeLoop;
    private string _wwwRoot = "";
    private int _port;
    private long _droppedFrames;

    // 视频轨直连用的最小信令：手机推 offer、播放页给 answer，桌面只做中转
    private string? _phoneVideoOffer;
    private string? _watchVideoAnswer;

    public IVideoFrameSource Frames => _bus;
    public int Port => _port;
    public string? LocalAddress { get; private set; }
    /// <summary>本机所有可用的局域网地址，第一个是首选。手机上要输的就是这里面的某个。</summary>
    public IReadOnlyList<string> LocalAddresses { get; private set; } = Array.Empty<string>();
    /// <summary>手机打开页面时触发（参数是请求路径），用来判断"手机到底有没有连过来"。</summary>
    public event Action<string>? PageServed;
    public string? LastError => _bus.LastError;
    public long DroppedFrames => Interlocked.Read(ref _droppedFrames);

    public Task<string> StartAsync(string wwwRoot, int httpsPort = 8443, int httpPort = 8080)
    {
        _wwwRoot = Path.GetFullPath(wwwRoot);
        LocalAddresses = GetLocalIPv4List();
        LocalAddress = LocalAddresses.Count > 0 ? LocalAddresses[0] : "127.0.0.1";
        _cert = LocalCertificate.GetOrCreate(LocalAddresses);

        var https = new TcpListener(IPAddress.Any, httpsPort);
        https.Start(64);
        _listener = https;
        _port = httpsPort;

        try
        {
            var http = new TcpListener(IPAddress.Any, httpPort);
            http.Start(16);
            _httpListener = http;
            _httpLoop = Task.Run(() => AcceptLoopAsync(http, secure: false, _cts.Token));
        }
        catch (SocketException)
        {
            // 8080 被占用不影响使用，用户直接输 https 地址就行
            _httpListener = null;
        }

        _acceptLoop = Task.Run(() => AcceptLoopAsync(https, secure: true, _cts.Token));
        _decodeLoop = Task.Run(DecodeLoopAsync);

        return Task.FromResult($"https://{LocalAddress}:{_port}/");
    }

    // ---------- HTTP ----------

    private async Task AcceptLoopAsync(TcpListener listener, bool secure, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException)
            {
                break;
            }

            _ = Task.Run(() => HandleClientAsync(client, secure, token), CancellationToken.None);
        }
    }

    private async Task HandleClientAsync(TcpClient client, bool secure, CancellationToken token)
    {
        try
        {
            client.NoDelay = true;

            using (client)
            {
                Stream stream = client.GetStream();

                if (secure)
                {
                    var ssl = new SslStream(stream, leaveInnerStreamOpen: false);
                    try
                    {
                        await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                        {
                            ServerCertificate = _cert,
                            ClientCertificateRequired = false,
                            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                            CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                        }, token).ConfigureAwait(false);
                    }
                    catch
                    {
                        // 用户还没接受自签名证书，握手失败属于正常现象
                        ssl.Dispose();
                        return;
                    }

                    stream = ssl;
                }

                await using (stream)
                {
                    await ServeAsync(stream, secure, token).ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine(ex);
        }
    }

    private async Task ServeAsync(Stream stream, bool secure, CancellationToken token)
    {
        {
            {
                var request = await ReadRequestAsync(stream, token).ConfigureAwait(false);
                if (request is null) return;

                var (method, path, host, body) = request.Value;

                if (!secure)
                {
                    // 明文端口只负责把手机引导到 https，浏览器不给非安全上下文开摄像头
                    if (method == "GET")
                    {
                        // 跳到手机访问时用的那个地址，而不是本机首选地址：
                        // 双网卡时两者可能不是同一条路
                        string hostName = host.Split(':')[0];
                        if (string.IsNullOrWhiteSpace(hostName)) hostName = LocalAddress ?? "127.0.0.1";

                        await WriteRedirectAsync(stream, $"https://{hostName}:{_port}{path}", token).ConfigureAwait(false);
                        return;
                    }

                    await WriteResponseAsync(stream, 404, "text/plain; charset=utf-8", Encoding.UTF8.GetBytes("404"), token).ConfigureAwait(false);
                    return;
                }

                if (method == "POST" && path == "/offer")
                {
                    await HandleOfferRequestAsync(stream, body, token).ConfigureAwait(false);
                    return;
                }

                // 视频轨直连的信令中转（手机 <-> 内嵌播放页），只做存取
                if (method == "POST" && path == "/video-offer")
                {
                    _phoneVideoOffer = ReadSdpField(body);
                    await WriteResponseAsync(stream, 200, "application/json", Encoding.UTF8.GetBytes("{\"ok\":true}"), token).ConfigureAwait(false);
                    return;
                }

                if (method == "GET" && path == "/video-offer")
                {
                    string? offer = _phoneVideoOffer;
                    if (offer is null)
                    {
                        await WriteResponseAsync(stream, 204, "text/plain", Array.Empty<byte>(), token).ConfigureAwait(false);
                        return;
                    }

                    string j = JsonSerializer.Serialize(new { sdp = offer });
                    await WriteResponseAsync(stream, 200, "application/json; charset=utf-8", Encoding.UTF8.GetBytes(j), token).ConfigureAwait(false);
                    return;
                }

                if (method == "POST" && path == "/video-answer")
                {
                    _watchVideoAnswer = ReadSdpField(body);
                    await WriteResponseAsync(stream, 200, "application/json", Encoding.UTF8.GetBytes("{\"ok\":true}"), token).ConfigureAwait(false);
                    return;
                }

                if (method == "GET" && path == "/video-answer")
                {
                    string? answer = _watchVideoAnswer;
                    if (answer is null)
                    {
                        await WriteResponseAsync(stream, 204, "text/plain", Array.Empty<byte>(), token).ConfigureAwait(false);
                        return;
                    }

                    string j = JsonSerializer.Serialize(new { sdp = answer });
                    await WriteResponseAsync(stream, 200, "application/json; charset=utf-8", Encoding.UTF8.GetBytes(j), token).ConfigureAwait(false);
                    return;
                }

                if (method == "GET")
                {
                    if (path == "/api/ping")
                    {
                        await WriteResponseAsync(stream, 200, "application/json", Encoding.UTF8.GetBytes("{\"ok\":true}"), token).ConfigureAwait(false);
                        return;
                    }

                    string? file = ResolveStaticFile(path);
                    if (file is not null)
                    {
                        byte[] content = await File.ReadAllBytesAsync(file, token).ConfigureAwait(false);
                        await WriteResponseAsync(stream, 200, MimeOf(file), content, token).ConfigureAwait(false);
                        PageServed?.Invoke(path);
                        return;
                    }
                }

                await WriteResponseAsync(stream, 404, "text/plain; charset=utf-8", Encoding.UTF8.GetBytes("404"), token).ConfigureAwait(false);
            }
        }
    }

    private static string? ReadSdpField(byte[] body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.TryGetProperty("sdp", out var p) ? p.GetString() : null;
        }
        catch
        {
            return null;
        }
    }

    private async Task HandleOfferRequestAsync(Stream stream, byte[] body, CancellationToken token)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            string? sdp = doc.RootElement.TryGetProperty("sdp", out var p) ? p.GetString() : null;

            if (string.IsNullOrWhiteSpace(sdp))
            {
                await WriteResponseAsync(stream, 400, "application/json", Encoding.UTF8.GetBytes("{\"error\":\"缺少 SDP\"}"), token).ConfigureAwait(false);
                return;
            }

            string answer = await CreateAnswerAsync(sdp).ConfigureAwait(false);
            string json = JsonSerializer.Serialize(new { type = "answer", sdp = answer });
            await WriteResponseAsync(stream, 200, "application/json; charset=utf-8", Encoding.UTF8.GetBytes(json), token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _bus.ReportState(VideoSourceState.Error, "握手失败：" + ex.Message);
            string json = JsonSerializer.Serialize(new { error = ex.Message });
            await WriteResponseAsync(stream, 500, "application/json; charset=utf-8", Encoding.UTF8.GetBytes(json), token).ConfigureAwait(false);
        }
    }

    private string? ResolveStaticFile(string rawPath)
    {
        string path = rawPath.Split('?')[0];
        if (path == "/" || path.Length == 0) path = "/index.html";
        if (path.Contains("..", StringComparison.Ordinal)) return null;

        try
        {
            string full = Path.GetFullPath(Path.Combine(_wwwRoot, path.TrimStart('/')));
            if (!full.StartsWith(_wwwRoot, StringComparison.OrdinalIgnoreCase)) return null;
            return File.Exists(full) ? full : null;
        }
        catch
        {
            return null;
        }
    }

    private static string MimeOf(string file) => Path.GetExtension(file).ToLowerInvariant() switch
    {
        ".html" or ".htm" => "text/html; charset=utf-8",
        ".js" => "text/javascript; charset=utf-8",
        ".css" => "text/css; charset=utf-8",
        ".json" => "application/json; charset=utf-8",
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".svg" => "image/svg+xml",
        ".ico" => "image/x-icon",
        _ => "application/octet-stream",
    };

    private static async Task<(string Method, string Path, string Host, byte[] Body)?> ReadRequestAsync(Stream stream, CancellationToken token)
    {
        var accumulator = new MemoryStream();
        var buffer = new byte[8192];
        int headerEnd = -1;

        while (headerEnd < 0)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false);
            if (read <= 0) return null;

            accumulator.Write(buffer, 0, read);
            if (accumulator.Length > 256 * 1024) return null;

            headerEnd = FindHeaderEnd(accumulator.GetBuffer(), (int)accumulator.Length);
        }

        byte[] data = accumulator.GetBuffer();
        string headerText = Encoding.ASCII.GetString(data, 0, headerEnd);

        int contentLength = 0;
        string host = "";
        foreach (string line in headerText.Split("\r\n"))
        {
            int colon = line.IndexOf(':');
            if (colon <= 0) continue;

            string name = line.Substring(0, colon).Trim();
            if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
            {
                if (int.TryParse(line.Substring(colon + 1).Trim(), out int parsed)) contentLength = parsed;
            }
            else if (name.Equals("Host", StringComparison.OrdinalIgnoreCase))
            {
                host = line.Substring(colon + 1).Trim();
            }
        }

        if (contentLength < 0 || contentLength > 16 * 1024 * 1024) return null;

        int bodyStart = headerEnd + 4;
        int available = (int)accumulator.Length - bodyStart;
        var bodyBuffer = new byte[contentLength];
        int copied = Math.Min(available, contentLength);

        if (copied > 0) Array.Copy(data, bodyStart, bodyBuffer, 0, copied);

        while (copied < contentLength)
        {
            int read = await stream.ReadAsync(bodyBuffer.AsMemory(copied), token).ConfigureAwait(false);
            if (read <= 0) break;
            copied += read;
        }

        string requestLine = headerText.Substring(0, headerText.IndexOf("\r\n", StringComparison.Ordinal));
        string[] parts = requestLine.Split(' ');
        if (parts.Length < 2) return null;

        return (parts[0], parts[1], host, bodyBuffer);
    }

    private static int FindHeaderEnd(byte[] data, int length)
    {
        for (int i = 3; i < length; i++)
        {
            if (data[i - 3] == 13 && data[i - 2] == 10 && data[i - 1] == 13 && data[i] == 10)
                return i - 3;
        }

        return -1;
    }

    private static async Task WriteRedirectAsync(Stream stream, string location, CancellationToken token)
    {
        const string crlf = "\u000D\u000A";

        string head =
            "HTTP/1.1 302 Found" + crlf +
            "Location: " + location + crlf +
            "Content-Length: 0" + crlf +
            "Cache-Control: no-store" + crlf +
            "Connection: close" + crlf + crlf;

        await stream.WriteAsync(Encoding.ASCII.GetBytes(head), token).ConfigureAwait(false);
        await stream.FlushAsync(token).ConfigureAwait(false);
    }

    private static async Task WriteResponseAsync(Stream stream, int status, string contentType, byte[] body, CancellationToken token)
    {
        string head =
            "HTTP/1.1 " + status + " " + ReasonPhrase(status) + "\r\n" +
            "Content-Type: " + contentType + "\r\n" +
            "Content-Length: " + body.Length + "\r\n" +
            "Cache-Control: no-store\r\n" +
            "Connection: close\r\n\r\n";

        byte[] headBytes = Encoding.ASCII.GetBytes(head);
        await stream.WriteAsync(headBytes, token).ConfigureAwait(false);
        await stream.WriteAsync(body, token).ConfigureAwait(false);
        await stream.FlushAsync(token).ConfigureAwait(false);
    }

    private static string ReasonPhrase(int status) => status switch
    {
        200 => "OK",
        400 => "Bad Request",
        404 => "Not Found",
        500 => "Internal Server Error",
        _ => "OK",
    };

    // ---------- WebRTC ----------

    private async Task<string> CreateAnswerAsync(string offerSdp)
    {
        var peer = new RTCPeerConnection(new RTCConfiguration
        {
            X_UseRtpFeedbackProfile = true,
        });

        lock (_peerGate)
        {
            try { _peer?.close(); } catch { }
            _peer = peer;
            _assembler = new FrameAssembler();
        }

        peer.ondatachannel += dc => AttachDataChannel(dc);
        peer.onconnectionstatechange += state =>
        {
            if (state is RTCPeerConnectionState.disconnected or RTCPeerConnectionState.failed or RTCPeerConnectionState.closed)
                _bus.ReportState(VideoSourceState.Disconnected, "相机连接断开，请检查手机与电脑是否在同一局域网");
        };

        var offer = SDP.ParseSDPDescription(offerSdp);
        var result = peer.SetRemoteDescription(SdpType.offer, offer);
        if (result != SetDescriptionResultEnum.OK)
            throw new InvalidOperationException("SDP 协商失败：" + result);

        var answerInit = peer.createAnswer(null);
        await peer.setLocalDescription(answerInit).ConfigureAwait(false);

        var deadline = Stopwatch.StartNew();
        while (peer.iceGatheringState != RTCIceGatheringState.complete && deadline.ElapsedMilliseconds < 2000)
            await Task.Delay(30).ConfigureAwait(false);

        _bus.ReportState(VideoSourceState.Connecting);
        return peer.localDescription?.sdp?.ToString() ?? answerInit.sdp ?? string.Empty;
    }

    private void AttachDataChannel(RTCDataChannel dc)
    {
        dc.onopen += () => _bus.ReportState(VideoSourceState.Connecting);
        dc.onclose += () => _bus.ReportState(VideoSourceState.Disconnected, "相机连接断开，请检查手机与电脑是否在同一局域网");
        dc.onmessage += (channel, protocol, data) =>
        {
            if (data is null || data.Length == 0) return;

            byte[]? frame = _assembler.Push(data);
            if (frame is null)
            {
                Interlocked.Exchange(ref _droppedFrames, _assembler.DroppedFrames);
                return;
            }

            if (!_decodeQueue.Writer.TryWrite(frame))
                Interlocked.Increment(ref _droppedFrames);
        };
    }

    private async Task DecodeLoopAsync()
    {
        var reader = _decodeQueue.Reader;

        try
        {
            while (await reader.WaitToReadAsync(_cts.Token).ConfigureAwait(false))
            {
                while (reader.TryRead(out var jpeg))
                {
                    var decoded = await JpegFrameDecoder.DecodeAsync(jpeg).ConfigureAwait(false);
                    if (decoded is null) continue;

                    bool first = _bus.LatestSequence == 0;
                    _bus.Publish(decoded.Bgra, decoded.Width, decoded.Height);

                    if (first) _bus.ReportState(VideoSourceState.Streaming);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _bus.ReportState(VideoSourceState.Error, "解码失败：" + ex.Message);
        }
    }

    public static string GetLocalIPv4() => GetLocalIPv4List().FirstOrDefault() ?? "127.0.0.1";

    /// <summary>
    /// 列出本机所有可以给手机访问的 IPv4。
    /// 一台机器经常同时有有线和无线两张网卡、各自一个 192.168.x 地址，
    /// 手机连的是哪张卡事先不知道，所以全部列出来让用户自己挑。
    /// 无线网卡排在前面——手机几乎都在 Wi-Fi 上。
    /// </summary>
    public static IReadOnlyList<string> GetLocalIPv4List()
    {
        var candidates = new List<(int Rank, string Address)>();

        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;

                bool wireless = nic.NetworkInterfaceType == NetworkInterfaceType.Wireless80211;

                foreach (var ua in nic.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;

                    string ip = ua.Address.ToString();
                    if (ip.StartsWith("169.254.", StringComparison.Ordinal) || IPAddress.IsLoopback(ua.Address)) continue;

                    // 先按网段亲疏、再按无线/有线：192.168.x + 无线 最优先
                    int rank = (ip.StartsWith("192.168.", StringComparison.Ordinal) ? 0
                              : ip.StartsWith("10.", StringComparison.Ordinal) ? 1
                              : 2) * 2 + (wireless ? 0 : 1);

                    candidates.Add((rank, ip));
                }
            }
        }
        catch
        {
            // 拿不到网卡信息时退回回环地址
        }

        return candidates
            .OrderBy(c => c.Rank)
            .Select(c => c.Address)
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _decodeQueue.Writer.TryComplete();

        try { _listener?.Stop(); } catch { }
        _listener = null;

        try { _httpListener?.Stop(); } catch { }
        _httpListener = null;

        lock (_peerGate)
        {
            try { _peer?.close(); } catch { }
            _peer = null;
        }

        foreach (var task in new[] { _acceptLoop, _httpLoop, _decodeLoop })
        {
            if (task is null) continue;
            try { await task.ConfigureAwait(false); } catch { }
        }

        _acceptLoop = null;
        _httpLoop = null;
        _decodeLoop = null;
        _cert?.Dispose();
        _cert = null;
        _cts.Dispose();
    }
}
