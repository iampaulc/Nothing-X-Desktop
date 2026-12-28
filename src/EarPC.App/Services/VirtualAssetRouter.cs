using System.Collections.Concurrent;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Reflection;
using System.Text;
using EarPC.Bluetooth;

namespace EarPC.App.Services;

public sealed record VirtualAssetResponse(
    int StatusCode,
    string ReasonPhrase,
    string ContentType,
    byte[] Body);

/// <summary>
/// Serves embedded ear-web assets and desktop UI overrides under https://ear.local/.
/// </summary>
public sealed class VirtualAssetRouter : IDisposable
{
    private const string EarWebPrefix = "ear-web/";
    private const string EarWebArchiveName = "ear-web.zip";
    private const string DesktopUiPrefix = "desktop-ui/";
    public const string DefaultRemoteAssetBaseUrl =
        "https://raw.githubusercontent.com/radiance-project/ear-web/108c85457722f10475873f84425964cc0414bd1f/res/";

    private static readonly byte[] ServiceWorkerNoOpBytes = Encoding.UTF8.GetBytes(
        """
        self.addEventListener("install", () => self.skipWaiting());
        self.addEventListener("activate", (event) => event.waitUntil(self.clients.claim()));
        """);

    private static readonly Dictionary<string, string> MimeTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        [".html"] = "text/html; charset=utf-8",
        [".htm"] = "text/html; charset=utf-8",
        [".js"] = "application/javascript; charset=utf-8",
        [".mjs"] = "application/javascript; charset=utf-8",
        [".css"] = "text/css; charset=utf-8",
        [".json"] = "application/json; charset=utf-8",
        [".svg"] = "image/svg+xml",
        [".webp"] = "image/webp",
        [".png"] = "image/png",
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".ico"] = "image/x-icon",
        [".otf"] = "font/otf",
        [".ttf"] = "font/ttf",
        [".woff"] = "font/woff",
        [".woff2"] = "font/woff2"
    };

    private readonly Assembly _assembly;
    private readonly Dictionary<string, string> _resourceMap;
    private readonly Dictionary<string, ZipArchiveEntry> _archiveMap;
    private readonly HashSet<string> _indexedPaths;
    private readonly object _zipLock = new();
    private readonly ZipArchive? _archive;
    private readonly string? _remoteCacheDirectory;
    private readonly string _remoteBaseUrl;
    private readonly HttpClient _httpClient;
    private readonly ConcurrentDictionary<string, Task<byte[]?>> _inflightDownloads = new(StringComparer.OrdinalIgnoreCase);
    private bool _disposed;

    public VirtualAssetRouter(
        Assembly? resourceAssembly = null,
        string? remoteCacheDirectory = null,
        string? remoteBaseUrl = null,
        HttpMessageHandler? httpHandler = null)
    {
        _assembly = resourceAssembly ?? typeof(VirtualAssetRouter).Assembly;
        _remoteCacheDirectory = string.IsNullOrWhiteSpace(remoteCacheDirectory)
            ? null
            : Path.GetFullPath(remoteCacheDirectory);
        _remoteBaseUrl = string.IsNullOrWhiteSpace(remoteBaseUrl)
            ? DefaultRemoteAssetBaseUrl
            : remoteBaseUrl.TrimEnd('/') + "/";
        _httpClient = httpHandler is null
            ? new HttpClient { Timeout = TimeSpan.FromSeconds(15) }
            : new HttpClient(httpHandler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(15) };
        (_resourceMap, _archive, _archiveMap, _indexedPaths) = BuildResourceIndex(_assembly);
    }

    public void Dispose()
    {
        lock (_zipLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _archive?.Dispose();
        }

        _httpClient.Dispose();
    }

    public IReadOnlyCollection<string> IndexedPaths => _indexedPaths;

    public bool TryResolve(string requestUri, out VirtualAssetResponse response)
    {
        response = default!;
        if (!Uri.TryCreate(requestUri, UriKind.Absolute, out var uri))
        {
            return false;
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(uri.Host, BluetoothProtocolConstants.VirtualHost, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string? normalizedPath = NormalizeRelativePath(uri.AbsolutePath);
        if (normalizedPath is null)
        {
            response = new VirtualAssetResponse(400, "Bad Request", "text/plain; charset=utf-8", "Invalid path"u8.ToArray());
            return true;
        }

        if (string.Equals(normalizedPath, "sw.js", StringComparison.OrdinalIgnoreCase))
        {
            response = new VirtualAssetResponse(200, "OK", "application/javascript; charset=utf-8", ServiceWorkerNoOpBytes);
            return true;
        }

        string mappedPath = MapRouteToAssetPath(normalizedPath);
        byte[]? bytes = ReadAssetBytes(mappedPath);
        if (bytes is null && IsRemoteAssetPath(mappedPath))
        {
            bytes = TryReadCachedAsset(mappedPath);
        }

        if (bytes is null)
        {
            if (!_indexedPaths.Contains(mappedPath))
            {
                response = new VirtualAssetResponse(404, "Not Found", "text/plain; charset=utf-8", Encoding.UTF8.GetBytes($"Not found: /{mappedPath}"));
            }
            else
            {
                response = new VirtualAssetResponse(500, "Internal Server Error", "text/plain; charset=utf-8", "Missing embedded resource stream"u8.ToArray());
            }
            return true;
        }

        if (ShouldEnhanceDevicePageHtml(mappedPath))
        {
            bytes = InjectDesktopLayerIntoMainControlHtml(bytes);
        }

        string contentType = GetContentType(mappedPath);
        response = new VirtualAssetResponse(200, "OK", contentType, bytes);
        return true;
    }

    public bool IsRemoteAssetCandidate(string requestUri, out string mappedPath)
    {
        mappedPath = string.Empty;
        if (!Uri.TryCreate(requestUri, UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(uri.Host, BluetoothProtocolConstants.VirtualHost, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string? normalizedPath = NormalizeRelativePath(uri.AbsolutePath);
        if (normalizedPath is null)
        {
            return false;
        }

        string candidate = MapRouteToAssetPath(normalizedPath);
        if (!IsRemoteAssetPath(candidate) || _indexedPaths.Contains(candidate))
        {
            return false;
        }

        mappedPath = candidate;
        return true;
    }

    public async Task<VirtualAssetResponse> FetchRemoteAssetAsync(
        string requestUri,
        CancellationToken cancellationToken = default)
    {
        if (!IsRemoteAssetCandidate(requestUri, out string mappedPath))
        {
            return new VirtualAssetResponse(404, "Not Found", "text/plain; charset=utf-8", "Not found"u8.ToArray());
        }

        byte[]? cached = TryReadCachedAsset(mappedPath);
        if (cached is not null)
        {
            return new VirtualAssetResponse(200, "OK", GetContentType(mappedPath), cached);
        }

        byte[]? downloaded = await _inflightDownloads.GetOrAdd(
            mappedPath,
            key => DownloadAndCacheAssetAsync(key)).ConfigureAwait(false);

        _inflightDownloads.TryRemove(mappedPath, out _);

        if (downloaded is null)
        {
            return new VirtualAssetResponse(404, "Not Found", "text/plain; charset=utf-8", Encoding.UTF8.GetBytes($"Not found: /{mappedPath}"));
        }

        return new VirtualAssetResponse(200, "OK", GetContentType(mappedPath), downloaded);
    }

    private static bool IsRemoteAssetPath(string mappedPath)
    {
        return mappedPath.EndsWith(".webp", StringComparison.OrdinalIgnoreCase);
    }

    private string? GetCacheFilePath(string mappedPath)
    {
        if (_remoteCacheDirectory is null)
        {
            return null;
        }

        string fullPath = Path.GetFullPath(Path.Combine(_remoteCacheDirectory, mappedPath.Replace('/', Path.DirectorySeparatorChar)));
        string rootWithSep = _remoteCacheDirectory.EndsWith(Path.DirectorySeparatorChar)
            ? _remoteCacheDirectory
            : _remoteCacheDirectory + Path.DirectorySeparatorChar;
        return fullPath.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase) ? fullPath : null;
    }

    private byte[]? TryReadCachedAsset(string mappedPath)
    {
        string? cachePath = GetCacheFilePath(mappedPath);
        if (cachePath is null || !File.Exists(cachePath))
        {
            return null;
        }

        try
        {
            byte[] data = File.ReadAllBytes(cachePath);
            return data.Length > 0 ? data : null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    private async Task<byte[]?> DownloadAndCacheAssetAsync(string mappedPath)
    {
        try
        {
            string url = _remoteBaseUrl + mappedPath;
            using HttpResponseMessage resp = await _httpClient.GetAsync(url).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return null;
            }

            byte[] data = await resp.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
            if (data.Length == 0)
            {
                return null;
            }

            string? cachePath = GetCacheFilePath(mappedPath);
            if (cachePath is not null)
            {
                try
                {
                    string? dir = Path.GetDirectoryName(cachePath);
                    if (!string.IsNullOrEmpty(dir))
                    {
                        Directory.CreateDirectory(dir);
                    }

                    string tmpPath = $"{cachePath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
                    await File.WriteAllBytesAsync(tmpPath, data).ConfigureAwait(false);
                    File.Move(tmpPath, cachePath, overwrite: true);
                }
                catch (IOException)
                {
                    // Cache write failures are non-fatal; still serve the downloaded bytes.
                }
            }

            return data;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or ObjectDisposedException)
        {
            return null;
        }
    }

    public static string MapRouteToAssetPath(string normalizedPath)
    {
        if (string.IsNullOrEmpty(normalizedPath) || string.Equals(normalizedPath, "index.html", StringComparison.OrdinalIgnoreCase))
        {
            return "index.html";
        }

        // ear-web navigates with extensionless routes like "MainControl_one"
        if (!normalizedPath.Contains('/', StringComparison.Ordinal) &&
            normalizedPath.StartsWith("MainControl_", StringComparison.OrdinalIgnoreCase))
        {
            string fileName = normalizedPath.EndsWith(".html", StringComparison.OrdinalIgnoreCase)
                ? normalizedPath
                : $"{normalizedPath}.html";
            return $"MainControl/{fileName}";
        }

        if (normalizedPath.StartsWith("MainControl/MainControl_", StringComparison.OrdinalIgnoreCase) &&
            !normalizedPath.EndsWith(".html", StringComparison.OrdinalIgnoreCase))
        {
            return $"{normalizedPath}.html";
        }

        return normalizedPath;
    }

    public static string? NormalizeRelativePath(string absolutePath)
    {
        string decoded = Uri.UnescapeDataString(absolutePath).Replace('\\', '/').TrimStart('/');
        var segments = decoded.Split('/', StringSplitOptions.RemoveEmptyEntries);
        foreach (string seg in segments)
        {
            if (seg == "." || seg == "..")
            {
                return null;
            }
        }
        return string.Join('/', segments);
    }

    public static string GetContentType(string path)
    {
        string ext = Path.GetExtension(path);
        return MimeTypes.TryGetValue(ext, out string? mime)
            ? mime
            : "application/octet-stream";
    }

    private static bool ShouldEnhanceDevicePageHtml(string mappedPath)
    {
        return mappedPath.StartsWith("MainControl/", StringComparison.OrdinalIgnoreCase) &&
               mappedPath.EndsWith(".html", StringComparison.OrdinalIgnoreCase);
    }

    private static byte[] InjectDesktopLayerIntoMainControlHtml(byte[] htmlBytes)
    {
        string html = Encoding.UTF8.GetString(htmlBytes);
        const string injection =
            "\n    <link href=\"/desktop-theme.css\" rel=\"stylesheet\" />\n    <script src=\"/desktop-shell.js\"></script>\n";

        html = html.Replace("<title>ear (web)</title>", "<title>Nothing X Desktop</title>", StringComparison.OrdinalIgnoreCase);

        int headCloseIndex = html.IndexOf("</head>", StringComparison.OrdinalIgnoreCase);
        if (headCloseIndex >= 0)
        {
            html = html.Insert(headCloseIndex, injection);
        }

        return Encoding.UTF8.GetBytes(html);
    }

    private byte[]? ReadAssetBytes(string mappedPath)
    {
        if (_resourceMap.TryGetValue(mappedPath, out string? manifestName))
        {
            using Stream? stream = _assembly.GetManifestResourceStream(manifestName);
            if (stream is null)
            {
                return null;
            }

            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            return ms.ToArray();
        }

        if (_archive is not null && _archiveMap.TryGetValue(mappedPath, out ZipArchiveEntry? entry))
        {
            lock (_zipLock)
            {
                if (_disposed)
                {
                    throw new ObjectDisposedException(nameof(VirtualAssetRouter));
                }

                using Stream entryStream = entry.Open();
                using var ms = new MemoryStream(entry.Length > 0 && entry.Length < int.MaxValue ? (int)entry.Length : 0);
                entryStream.CopyTo(ms);
                return ms.ToArray();
            }
        }

        return null;
    }

    private static (Dictionary<string, string> ResourceMap, ZipArchive? Archive, Dictionary<string, ZipArchiveEntry> ArchiveMap, HashSet<string> IndexedPaths) BuildResourceIndex(Assembly assembly)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var archiveMap = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
        var indexed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        ZipArchive? archive = null;

        string[] names = assembly.GetManifestResourceNames();

        // First pass: index compressed ear-web.zip archive if present
        string? archiveResourceName = names.FirstOrDefault(n =>
            string.Equals(n, EarWebArchiveName, StringComparison.OrdinalIgnoreCase));
        if (archiveResourceName is not null)
        {
            Stream? zipStream = assembly.GetManifestResourceStream(archiveResourceName);
            if (zipStream is not null)
            {
                archive = new ZipArchive(zipStream, ZipArchiveMode.Read, leaveOpen: false);
                foreach (ZipArchiveEntry entry in archive.Entries)
                {
                    if (string.IsNullOrEmpty(entry.Name))
                    {
                        continue; // directory entry
                    }

                    string key = entry.FullName.Replace('\\', '/').TrimStart('/');
                    if (!string.IsNullOrEmpty(key))
                    {
                        archiveMap[key] = entry;
                        indexed.Add(key);
                    }
                }
            }
        }

        // Second pass: index legacy loose upstream ear-web/res assets
        foreach (string rawName in names)
        {
            string normalized = rawName.Replace('\\', '/');
            if (normalized.StartsWith(EarWebPrefix, StringComparison.OrdinalIgnoreCase))
            {
                string key = normalized[EarWebPrefix.Length..];
                map[key] = rawName;
                indexed.Add(key);
            }
        }

        // Third pass: desktop-ui overrides always take priority over ear-web assets
        foreach (string rawName in names)
        {
            string normalized = rawName.Replace('\\', '/');
            if (normalized.StartsWith(DesktopUiPrefix, StringComparison.OrdinalIgnoreCase))
            {
                string key = normalized[DesktopUiPrefix.Length..];
                map[key] = rawName;
                indexed.Add(key);
            }
        }

        return (map, archive, archiveMap, indexed);
    }
}
