using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LibOrbisPkg.PKG;

namespace PkgManager.Android;

internal sealed record DirectInstallerProgress(string Message, long BytesServed = 0, long TotalBytes = 0);

/// <summary>
/// Native Android port of the GoldHEN BinLoader path used by DirectPackageInstaller.
/// It never calls the Remote Package Installer API. The PS4 payload is downloaded
/// from the upstream GPL-3.0 project on first use and verified against its Git blob SHA.
/// </summary>
internal sealed class DirectPackageInstallerService : IAsyncDisposable
{
    private const int HttpPort = 9898;
    private const string PayloadUrl =
        "https://raw.githubusercontent.com/marcussacana/DirectPackageInstaller/ca7bade66737fede3b0e7bad73b665e0a4d4ff39/DirectPackageInstaller/DirectPackageInstaller/payload";
    private const string ExpectedPayloadGitBlobSha = "990e14b152b0a6edb0bfa8db9dd947b5ac6e375f";
    private const long MaxSinglePieceBytes = 4_294_967_296L;

    private readonly string cacheDirectory;
    private readonly CancellationTokenSource lifetime = new();
    private readonly object progressLock = new();
    private readonly ConcurrentDictionary<int, Task> clientTasks = new();

    private TcpListener? httpListener;
    private TcpListener? callbackListener;
    private TcpClient? callbackClient;
    private NetworkStream? callbackStream;
    private Task? httpLoop;
    private IProgress<DirectInstallerProgress>? progress;
    private string? packagePath;
    private string? accessToken;
    private string? manifestJson;
    private long packageSize;
    private long bytesServed;
    private int clientTaskId;
    private bool started;

    public DirectPackageInstallerService(string cacheDirectory)
    {
        this.cacheDirectory = cacheDirectory;
    }

    public async Task StartAsync(
        string pkgPath,
        string ps4Ip,
        IProgress<DirectInstallerProgress>? progressReporter,
        CancellationToken cancellationToken = default)
    {
        if (started)
            throw new InvalidOperationException("A Direct Installer session is already running.");

        if (!File.Exists(pkgPath))
            throw new FileNotFoundException("The selected PKG file could not be found.", pkgPath);

        if (!IPAddress.TryParse(ps4Ip, out var ps4Address) ||
            ps4Address.AddressFamily != AddressFamily.InterNetwork ||
            IPAddress.IsLoopback(ps4Address))
            throw new ArgumentException("Enter the PS4's IPv4 address, for example 192.168.1.25.", nameof(ps4Ip));

        this.progress = progressReporter;
        packagePath = Path.GetFullPath(pkgPath);
        packageSize = new FileInfo(packagePath).Length;
        if (packageSize <= 0)
            throw new InvalidDataException("The selected PKG file is empty.");

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, cancellationToken);
        var ct = linked.Token;

        Report("Reading PKG metadata…");
        var metadata = await Task.Run(() => ReadPackageInfo(packagePath), ct).ConfigureAwait(false);

        Report("Finding this device's LAN address…");
        var localAddress = await Task.Run(() => FindLocalAddress(ps4Address), ct).ConfigureAwait(false);
        if (IPAddress.IsLoopback(localAddress))
            throw new IOException("Android did not return a usable LAN IPv4 address. Connect the phone and PS4 to the same network.");

        accessToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(12)).ToLowerInvariant();
        manifestJson = BuildManifest(localAddress, accessToken, packageSize, metadata.Digest);

        // The local HTTP server must be ready before the payload is sent to the console.
        httpListener = new TcpListener(localAddress, HttpPort);
        httpListener.Start(8);
        httpLoop = RunHttpServerAsync(lifetime.Token);
        started = true;

        Report($"Local PKG server ready at {localAddress}:{HttpPort}. Loading the GoldHEN payload…");

        var payloadBytes = await GetVerifiedPayloadAsync(ct).ConfigureAwait(false);

        callbackListener = new TcpListener(localAddress, 0);
        callbackListener.Start(1);
        var callbackPort = ((IPEndPoint)callbackListener.LocalEndpoint).Port;
        if (callbackPort is <= 0 or > ushort.MaxValue)
            throw new IOException("Could not reserve a callback port.");

        var callbackTask = callbackListener.AcceptTcpClientAsync(ct).AsTask();

        Report("Connecting to the PS4 BinLoader…");
        var connectedPort = await InjectPayloadAsync(
            ps4Address, localAddress, callbackPort, payloadBytes, ct).ConfigureAwait(false);

        Report($"Payload delivered through port {connectedPort}. Waiting for the PS4 callback…");

        TcpClient callbackClient;
        try
        {
            callbackClient = await callbackTask.WaitAsync(TimeSpan.FromSeconds(25), ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            throw new TimeoutException(
                "The payload was sent, but the PS4 did not connect back. Check that GoldHEN BinLoader is enabled and that the phone and PS4 can reach each other on the LAN.");
        }

        try { callbackListener.Stop(); } catch { }
        callbackListener = null;

        this.callbackClient = callbackClient;
        callbackStream = callbackClient.GetStream();

        var manifestUrl = $"http://{localAddress}:{HttpPort}/json/{accessToken}.json";
        var infoPacket = BuildPackageInfoPacket(
            manifestUrl, metadata.Title, metadata.ContentId, metadata.ContentType,
            packageSize, metadata.IconData);
        await callbackStream.WriteAsync(infoPacket, ct).ConfigureAwait(false);
        await callbackStream.FlushAsync(ct).ConfigureAwait(false);

        Report("Install request sent. Keep this app open while the PS4 downloads the PKG from this device.");
    }

    private static PackageInfo ReadPackageInfo(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var pkg = new PkgReader(stream).ReadPkg();

        var sfo = pkg.ParamSfo?.ParamSfo;
        string ReadSfo(string key)
        {
            try
            {
                return sfo?.GetValueByName(key)?.ToString()?.TrimEnd('\0').Trim()
                    ?? string.Empty;
            }
            catch
            {
                return string.Empty;
            }
        }

        var title = ReadSfo("TITLE");
        if (string.IsNullOrWhiteSpace(title))
            title = Path.GetFileNameWithoutExtension(path);

        var contentId = ReadSfo("CONTENT_ID");
        if (string.IsNullOrWhiteSpace(contentId))
            contentId = pkg.Header.content_id ?? string.Empty;
        if (string.IsNullOrWhiteSpace(contentId))
            throw new InvalidDataException("The PKG does not contain a CONTENT_ID.");

        var category = ReadSfo("CATEGORY");
        if (string.IsNullOrWhiteSpace(category))
            throw new InvalidDataException("The PKG does not contain a CATEGORY field in PARAM.SFO.");

        if (pkg.HeaderDigest is null || pkg.HeaderDigest.Length != 32)
            throw new InvalidDataException("The PKG header digest is missing or invalid.");

        byte[] iconData = Array.Empty<byte>();
        var icon = pkg.Metas?.Metas?.FirstOrDefault(entry => entry.id == EntryId.ICON0_PNG);
        if (icon is not null && icon.DataSize > 0 && icon.DataSize <= 4 * 1024 * 1024 &&
            (long)icon.DataOffset + icon.DataSize <= stream.Length)
        {
            iconData = new byte[checked((int)icon.DataSize)];
            stream.Position = icon.DataOffset;
            var readTotal = 0;
            while (readTotal < iconData.Length)
            {
                var read = stream.Read(iconData, readTotal, iconData.Length - readTotal);
                if (read <= 0) break;
                readTotal += read;
            }
            if (readTotal != iconData.Length)
                iconData = Array.Empty<byte>();
        }

        return new PackageInfo(
            title,
            contentId,
            "PS4" + category.ToUpperInvariant(),
            Convert.ToHexString(pkg.HeaderDigest),
            iconData);
    }

    private static IPAddress FindLocalAddress(IPAddress destination)
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.Connect(new IPEndPoint(destination, 9));
        return ((IPEndPoint)(socket.LocalEndPoint
            ?? throw new IOException("Unable to determine the local network address."))).Address;
    }

    private async Task<byte[]> GetVerifiedPayloadAsync(CancellationToken ct)
    {
        Directory.CreateDirectory(cacheDirectory);
        var cachedPath = Path.Combine(cacheDirectory, "dpi-goldhen-payload.bin");

        if (File.Exists(cachedPath))
        {
            var cached = await File.ReadAllBytesAsync(cachedPath, ct).ConfigureAwait(false);
            if (MatchesExpectedGitBlob(cached))
                return cached;
            try { File.Delete(cachedPath); } catch { }
        }

        Report("Downloading the official GoldHEN-compatible payload (first use only)…");
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(45) };
        using var response = await client.GetAsync(PayloadUrl, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var bytes = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);

        if (!MatchesExpectedGitBlob(bytes))
            throw new InvalidDataException("The downloaded payload did not match the pinned upstream Git blob SHA. It was rejected.");

        var temporaryPath = cachedPath + ".tmp";
        await File.WriteAllBytesAsync(temporaryPath, bytes, ct).ConfigureAwait(false);
        File.Move(temporaryPath, cachedPath, overwrite: true);
        return bytes;
    }

    private static bool MatchesExpectedGitBlob(byte[] bytes)
    {
        var prefix = Encoding.ASCII.GetBytes($"blob {bytes.Length}\0");
        var combined = new byte[prefix.Length + bytes.Length];
        Buffer.BlockCopy(prefix, 0, combined, 0, prefix.Length);
        Buffer.BlockCopy(bytes, 0, combined, prefix.Length, bytes.Length);
        var gitSha = Convert.ToHexString(SHA1.HashData(combined)).ToLowerInvariant();
        return string.Equals(gitSha, ExpectedPayloadGitBlobSha, StringComparison.Ordinal);
    }

    private static async Task<int> InjectPayloadAsync(
        IPAddress ps4Address,
        IPAddress localAddress,
        int callbackPort,
        byte[] originalPayload,
        CancellationToken ct)
    {
        var payload = (byte[])originalPayload.Clone();
        var marker = new byte[] { 0xB4, 0xB4, 0xB4, 0xB4, 0xB4, 0xB4 };
        var markerOffset = IndexOf(payload, marker);
        if (markerOffset < 0 || markerOffset + 6 > payload.Length)
            throw new InvalidDataException("The upstream payload does not contain its callback-address marker.");

        var ipBytes = localAddress.GetAddressBytes();
        Buffer.BlockCopy(ipBytes, 0, payload, markerOffset, ipBytes.Length);
        BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(markerOffset + 4, 2), checked((ushort)callbackPort));

        Exception? lastError = null;
        foreach (var port in new[] { 9090, 9021, 9020 })
        {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
            {
                NoDelay = true,
                SendTimeout = 5000
            };

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(4));

            try
            {
                await socket.ConnectAsync(new IPEndPoint(ps4Address, port), timeout.Token).ConfigureAwait(false);
                using var stream = new NetworkStream(socket, ownsSocket: false);
                await stream.WriteAsync(payload, ct).ConfigureAwait(false);
                await stream.FlushAsync(ct).ConfigureAwait(false);
                return port;
            }
            catch (Exception ex) when (ex is SocketException or OperationCanceledException or IOException)
            {
                lastError = ex;
            }
        }

        throw new IOException(
            "Could not connect to the PS4 GoldHEN/Mira payload ports (9090, 9021, 9020). Enable GoldHEN BinLoader and verify the PS4 IP.",
            lastError);
    }

    private static int IndexOf(byte[] source, byte[] pattern)
    {
        for (var i = 0; i <= source.Length - pattern.Length; i++)
        {
            var matched = true;
            for (var j = 0; j < pattern.Length; j++)
            {
                if (source[i + j] == pattern[j]) continue;
                matched = false;
                break;
            }
            if (matched) return i;
        }
        return -1;
    }

    private static byte[] BuildPackageInfoPacket(
        string manifestUrl,
        string title,
        string contentId,
        string contentType,
        long size,
        byte[] iconData)
    {
        using var buffer = new MemoryStream();
        WriteUInt32(buffer, 1);
        WriteString(buffer, manifestUrl);
        WriteString(buffer, title);
        WriteString(buffer, contentId);
        WriteString(buffer, contentType);
        WriteInt64(buffer, size);
        WriteBytes(buffer, iconData);
        return buffer.ToArray();
    }

    private static void WriteString(Stream stream, string value) =>
        WriteBytes(stream, Encoding.UTF8.GetBytes(value));

    private static void WriteBytes(Stream stream, byte[] value)
    {
        WriteInt32(stream, value.Length);
        stream.Write(value, 0, value.Length);
    }

    private static void WriteUInt32(Stream stream, uint value)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, value);
        stream.Write(bytes);
    }

    private static void WriteInt32(Stream stream, int value)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, value);
        stream.Write(bytes);
    }

    private static void WriteInt64(Stream stream, long value)
    {
        Span<byte> bytes = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(bytes, value);
        stream.Write(bytes);
    }

    private static string BuildManifest(IPAddress localAddress, string token, long size, string digest)
    {
        const long maxPiece = MaxSinglePieceBytes;
        var pieces = new List<object>();
        long offset = 0;

        while (offset < size)
        {
            var length = Math.Min(maxPiece, size - offset);
            var url = length == size
                ? $"http://{localAddress}:{HttpPort}/file/{token}"
                : $"http://{localAddress}:{HttpPort}/split/{token}?offset={offset}&size={length}";

            pieces.Add(new
            {
                fileSize = length,
                fileOffset = offset,
                url,
                hashValue = "0000000000000000000000000000000000000000"
            });

            offset += length;
        }

        var manifest = new
        {
            originalFileSize = size,
            packageDigest = digest,
            numberOfSplitFiles = pieces.Count,
            pieces
        };

        return JsonSerializer.Serialize(manifest);
    }

    private async Task RunHttpServerAsync(CancellationToken ct)
    {
        var listener = httpListener;
        if (listener is null) return;

        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException) when (ct.IsCancellationRequested) { break; }

            var id = Interlocked.Increment(ref clientTaskId);
            var task = HandleHttpClientAsync(client, ct);
            clientTasks[id] = task;
            _ = task.ContinueWith(
                completed =>
                {
                    clientTasks.TryRemove(id, out var ignored);
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }

    private async Task HandleHttpClientAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            try
            {
                client.NoDelay = true;
                await using var network = client.GetStream();
                using var reader = new StreamReader(network, Encoding.ASCII, false, 8192, leaveOpen: true);

                var requestLine = await reader.ReadLineAsync().ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(requestLine))
                    return;

                var requestParts = requestLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (requestParts.Length < 2)
                {
                    await WriteErrorAsync(network, 400, "Bad Request", ct).ConfigureAwait(false);
                    return;
                }

                var method = requestParts[0].ToUpperInvariant();
                var target = requestParts[1];
                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                while (true)
                {
                    var line = await reader.ReadLineAsync().ConfigureAwait(false);
                    if (line is null || line.Length == 0) break;
                    var colon = line.IndexOf(':');
                    if (colon > 0)
                        headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
                }

                var queryStart = target.IndexOf('?');
                var path = queryStart >= 0 ? target[..queryStart] : target;
                var query = queryStart >= 0 ? target[(queryStart + 1)..] : string.Empty;

                if (method is not ("GET" or "HEAD"))
                {
                    await WriteErrorAsync(network, 405, "Method Not Allowed", ct).ConfigureAwait(false);
                    return;
                }

                if (accessToken is null || packagePath is null)
                {
                    await WriteErrorAsync(network, 503, "Service Unavailable", ct).ConfigureAwait(false);
                    return;
                }

                if (path.Equals($"/json/{accessToken}.json", StringComparison.Ordinal))
                {
                    var json = Encoding.UTF8.GetBytes(manifestJson ?? "{}");
                    await WriteBufferResponseAsync(network, 200, "OK", "application/json", json, method == "HEAD", ct)
                        .ConfigureAwait(false);
                    return;
                }

                if (path.Equals($"/file/{accessToken}", StringComparison.Ordinal))
                {
                    await ServePackageAsync(network, method, headers, 0, packageSize, ct).ConfigureAwait(false);
                    return;
                }

                if (path.Equals($"/split/{accessToken}", StringComparison.Ordinal))
                {
                    var args = ParseQuery(query);
                    if (!long.TryParse(args.GetValueOrDefault("offset"), out var offset) ||
                        !long.TryParse(args.GetValueOrDefault("size"), out var length) ||
                        offset < 0 || length <= 0 || offset > packageSize || length > packageSize - offset)
                    {
                        await WriteErrorAsync(network, 400, "Bad Request", ct).ConfigureAwait(false);
                        return;
                    }
                    await ServePackageAsync(network, method, headers, offset, length, ct).ConfigureAwait(false);
                    return;
                }

                await WriteErrorAsync(network, 404, "Not Found", ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (IOException) { }
            catch (SocketException) { }
            catch { }
        }
    }

    private async Task ServePackageAsync(
        NetworkStream network,
        string method,
        IReadOnlyDictionary<string, string> headers,
        long baseOffset,
        long pieceLength,
        CancellationToken ct)
    {
        var start = 0L;
        var length = pieceLength;
        var partial = false;

        if (headers.TryGetValue("Range", out var rangeHeader) &&
            TryParseRange(rangeHeader, pieceLength, out var rangeStart, out var rangeLength))
        {
            partial = true;
            start = rangeStart;
            length = rangeLength;
        }
        else if (headers.ContainsKey("Range"))
        {
            var header = $"HTTP/1.1 416 Range Not Satisfiable\r\nContent-Range: bytes */{pieceLength}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
            await network.WriteAsync(Encoding.ASCII.GetBytes(header), ct).ConfigureAwait(false);
            return;
        }

        var end = start + length - 1;
        var statusCode = partial ? 206 : 200;
        var statusText = partial ? "Partial Content" : "OK";
        var contentRange = partial ? $"Content-Range: bytes {start}-{end}/{pieceLength}\r\n" : string.Empty;
        var fileName = Path.GetFileName(packagePath!);
        var safeFileName = new string(fileName.Where(ch => ch >= 0x20 && ch != 0x7f && ch != '\"').ToArray());
        var responseHeader =
            $"HTTP/1.1 {statusCode} {statusText}\r\n" +
            $"Content-Type: application/octet-stream\r\n" +
            $"Content-Disposition: attachment; filename=\"{safeFileName}\"\r\n" +
            $"Accept-Ranges: bytes\r\n" +
            $"{contentRange}" +
            $"Content-Length: {length}\r\n" +
            "Connection: close\r\n\r\n";

        await network.WriteAsync(Encoding.ASCII.GetBytes(responseHeader), ct).ConfigureAwait(false);
        if (method == "HEAD")
            return;

        await using var file = new FileStream(packagePath!, FileMode.Open, FileAccess.Read, FileShare.Read,
            256 * 1024, FileOptions.Asynchronous | FileOptions.RandomAccess);
        file.Position = checked(baseOffset + start);

        var remaining = length;
        var buffer = new byte[256 * 1024];
        while (remaining > 0)
        {
            ct.ThrowIfCancellationRequested();
            var read = await file.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)), ct)
                .ConfigureAwait(false);
            if (read <= 0)
                throw new EndOfStreamException("The selected PKG file changed while the PS4 was downloading it.");
            await network.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            remaining -= read;

            var sent = Interlocked.Add(ref bytesServed, read);
            Report($"PS4 is downloading the PKG… {FormatBytes(Math.Min(sent, packageSize))} / {FormatBytes(packageSize)}",
                Math.Min(sent, packageSize), packageSize);
        }
    }

    private static bool TryParseRange(string header, long totalLength, out long start, out long length)
    {
        start = 0;
        length = 0;
        if (totalLength <= 0 || !header.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
            return false;

        var value = header["bytes=".Length..].Split(',')[0].Trim();
        var dash = value.IndexOf('-');
        if (dash < 0) return false;

        var left = value[..dash].Trim();
        var right = value[(dash + 1)..].Trim();

        if (left.Length == 0)
        {
            if (!long.TryParse(right, out var suffix) || suffix <= 0) return false;
            length = Math.Min(suffix, totalLength);
            start = totalLength - length;
            return true;
        }

        if (!long.TryParse(left, out start) || start < 0 || start >= totalLength)
            return false;

        long end;
        if (right.Length == 0)
            end = totalLength - 1;
        else if (!long.TryParse(right, out end) || end < start)
            return false;

        end = Math.Min(end, totalLength - 1);
        length = end - start + 1;
        return length > 0;
    }

    private static Dictionary<string, string> ParseQuery(string query)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var equal = part.IndexOf('=');
            var key = equal >= 0 ? part[..equal] : part;
            var value = equal >= 0 ? part[(equal + 1)..] : string.Empty;
            result[Uri.UnescapeDataString(key.Replace("+", "%20"))] =
                Uri.UnescapeDataString(value.Replace("+", "%20"));
        }
        return result;
    }

    private static async Task WriteBufferResponseAsync(
        NetworkStream network,
        int statusCode,
        string reason,
        string contentType,
        byte[] body,
        bool headOnly,
        CancellationToken ct)
    {
        var header = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {statusCode} {reason}\r\nContent-Type: {contentType}\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
        await network.WriteAsync(header, ct).ConfigureAwait(false);
        if (!headOnly)
            await network.WriteAsync(body, ct).ConfigureAwait(false);
    }

    private static Task WriteErrorAsync(NetworkStream network, int status, string reason, CancellationToken ct)
    {
        var header = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {status} {reason}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
        return network.WriteAsync(header, ct).AsTask();
    }

    private void Report(string message, long sent = 0, long total = 0)
    {
        lock (progressLock)
            progress?.Report(new DirectInstallerProgress(message, sent, total));
    }

    private static string FormatBytes(long count)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = count;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return $"{value:0.0} {units[unit]}";
    }

    public async Task StopAsync()
    {
        if (callbackStream is not null)
        {
            try
            {
                // The upstream payload uses a zero-valued 32-bit command to stop its service loop.
                await callbackStream.WriteAsync(new byte[4]).ConfigureAwait(false);
                await callbackStream.FlushAsync().ConfigureAwait(false);
            }
            catch { }
        }

        try { callbackStream?.Dispose(); } catch { }
        try { callbackClient?.Close(); } catch { }
        callbackStream = null;
        callbackClient = null;

        if (!lifetime.IsCancellationRequested)
            lifetime.Cancel();

        try { httpListener?.Stop(); } catch { }
        try { callbackListener?.Stop(); } catch { }

        if (httpLoop is not null)
        {
            try { await httpLoop.ConfigureAwait(false); } catch { }
        }

        var tasks = clientTasks.Values.ToArray();
        if (tasks.Length > 0)
        {
            try { await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
            catch { }
        }

        httpListener = null;
        callbackListener = null;
        callbackClient = null;
        callbackStream = null;
        started = false;
        Report("Direct Installer server stopped.");
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        lifetime.Dispose();
    }

    private sealed record PackageInfo(
        string Title,
        string ContentId,
        string ContentType,
        string Digest,
        byte[] IconData);
}
