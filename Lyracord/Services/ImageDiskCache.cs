using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using Windows.Storage;
using Windows.Storage.Streams;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Media.Imaging;

namespace Unicord.Universal.Services
{
    /// <summary>
    /// Avatars, server icons and other small pictures kept on the phone (LocalState\imagecache), so lists show them
    /// at once instead of downloading them again every time. Discord picture URLs carry the image hash, so a changed
    /// avatar is a new URL and a new file; files older than a month are removed.
    /// </summary>
    internal static class ImageDiskCache
    {
        private const string FolderName = "imagecache";
        private static readonly TimeSpan MaxAge = TimeSpan.FromDays(30);
        private const long MaxCacheBytes = 50L * 1024 * 1024;
        private const long TargetCacheBytes = 40L * 1024 * 1024;
        private const int MaxCacheFiles = 1500;
        private const int TargetCacheFiles = 1200;
        private const int MaxMemoryBitmaps = 128;
        private const int MaxImageBytes = 6 * 1024 * 1024;
        private static int MemoryBitmapLimit => LiteModeService.IsEnabled ? 48 : MaxMemoryBitmaps;

        private readonly struct BitmapCacheKey : IEquatable<BitmapCacheKey>
        {
            // XAML objects may only be shared within the same view thread.
            public readonly int ThreadId;
            public readonly string Url;
            public readonly int Size;
            public readonly bool AutoPlay;
            public readonly bool ByHeight;

            public BitmapCacheKey(string url, int size, bool autoPlay, bool byHeight)
            {
                ThreadId = Environment.CurrentManagedThreadId;
                Url = url;
                Size = size;
                AutoPlay = autoPlay;
                ByHeight = byHeight;
            }

            public bool Equals(BitmapCacheKey other)
                => ThreadId == other.ThreadId && Size == other.Size
                && AutoPlay == other.AutoPlay
                && ByHeight == other.ByHeight
                && string.Equals(Url, other.Url, StringComparison.Ordinal);

            public override bool Equals(object obj)
                => obj is BitmapCacheKey other && Equals(other);

            public override int GetHashCode()
            {
                unchecked
                {
                    var hash = Url != null ? StringComparer.Ordinal.GetHashCode(Url) : 0;
                    hash = (hash * 397) ^ ThreadId;
                    hash = (hash * 397) ^ Size;
                    hash = (hash * 397) ^ (AutoPlay ? 1 : 0);
                    hash = (hash * 397) ^ (ByHeight ? 2 : 0);
                    return hash;
                }
            }
        }

        // File I/O is serialized on worker threads. UI lookups only touch the short index lock.
        private static readonly object _diskLock = new object();
        private static readonly object _lock = new object();
        private static readonly Dictionary<string, (long Size, DateTime Written)> _known
            = new Dictionary<string, (long, DateTime)>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, Task<byte[]>> _downloads = new Dictionary<string, Task<byte[]>>();
        private static readonly HttpClient _http = new HttpClient
            { Timeout = TimeSpan.FromSeconds(15), MaxResponseContentBufferSize = MaxImageBytes };
        private static readonly SemaphoreSlim _slots = new SemaphoreSlim(4, 4);
        private static readonly SemaphoreSlim _liteSlots = new SemaphoreSlim(2, 2);
        private static readonly Lazy<Task> _startup = new Lazy<Task>(() => Task.Run(ScanFolderBackground));
        private static long _totalBytes;
        private static string _folder;
        private static int _generation;
        private static int _recoveredPreviews;

        // Profile pages reuse an existing BitmapImage when the selected user changes.
        private static readonly ConditionalWeakTable<BitmapImage, object> _assignments = new ConditionalWeakTable<BitmapImage, object>();
        private static readonly object _memoryLock = new object();
        private static readonly Dictionary<BitmapCacheKey, LinkedListNode<(BitmapCacheKey Key, BitmapImage Image)>> _lruMap
            = new Dictionary<BitmapCacheKey, LinkedListNode<(BitmapCacheKey Key, BitmapImage Image)>>(MaxMemoryBitmaps);
        private static readonly LinkedList<(BitmapCacheKey Key, BitmapImage Image)> _lruOrder
            = new LinkedList<(BitmapCacheKey Key, BitmapImage Image)>();

        static ImageDiskCache()
        {
            LiteModeService.Changed += (sender, args) =>
            {
                if (LiteModeService.UserEnabled)
                    _ = Task.Run(async () =>
                    {
                        await _startup.Value.ConfigureAwait(false);
                        lock (_diskLock)
                            MakeRoom(0, 0);
                    });
            };
        }

        public static void Warmup() => _ = _startup.Value;

        /// <summary>The local copy of <paramref name="url"/> if it is cached; otherwise the URL itself, and a copy is fetched for next time.</summary>
        public static string Resolve(string url)
        {
            if (!TryName(url, out var name))
                return url;
            if (IsKnown(name))
                return LocalUri(name);
            _ = DownloadBytesAsync(url, name);
            return url;
        }

        public static BitmapImage Create(string url, int decodeWidth)
            => GetOrCreateBitmap(url, decodeWidth);

        // Memory pressure can be signaled on a worker thread. Release references without touching XAML.
        public static void TrimMemoryCache()
        {
            lock (_memoryLock)
            {
                _lruMap.Clear();
                _lruOrder.Clear();
            }
        }

        private static void Evict(BitmapCacheKey key, BitmapImage image)
        {
            lock (_memoryLock)
            {
                if (_lruMap.TryGetValue(key, out var node) && ReferenceEquals(node.Value.Image, image))
                {
                    _lruMap.Remove(key);
                    _lruOrder.Remove(node);
                }
            }
        }

        public static BitmapImage GetOrCreateBitmap(string url, int decodeSize, bool autoPlay = false, bool byHeight = false)
        {
            if (string.IsNullOrWhiteSpace(url))
                return null;

            if (LiteModeService.IsEnabled)
            {
                autoPlay = false;
                decodeSize = Math.Min(decodeSize, 64);
            }

            var key = new BitmapCacheKey(url, decodeSize, autoPlay, byHeight);
            // Do not pin large covers, full-size images or playing animations in the shared cache.
            var cacheable = decodeSize > 0 && decodeSize <= 128 && !autoPlay;
            if (cacheable)
            {
                lock (_memoryLock)
                {
                    if (_lruMap.TryGetValue(key, out var existing))
                    {
                        _lruOrder.Remove(existing);
                        _lruOrder.AddFirst(existing);
                        return existing.Value.Image;
                    }
                }
            }

            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
                return null;

            var image = new BitmapImage { DecodePixelType = DecodePixelType.Logical, AutoPlay = autoPlay };
            if (decodeSize > 0)
            {
                if (byHeight)
                    image.DecodePixelHeight = decodeSize;
                else
                    image.DecodePixelWidth = decodeSize;
            }

            if (cacheable)
            {
                lock (_memoryLock)
                {
                    _lruMap[key] = _lruOrder.AddFirst((key, image));
                    while (_lruOrder.Count > MemoryBitmapLimit)
                    {
                        _lruMap.Remove(_lruOrder.Last.Value.Key);
                        _lruOrder.RemoveLast();
                    }
                }
            }

            if (TryName(url, out var name))
                LoadCached(image, url, name, key);
            else
                image.UriSource = uri;
            return image;
        }

        public static void Load(BitmapImage image, string url)
        {
            if (image == null || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
                return;

            var ticket = new object();
            _assignments.Remove(image);
            _assignments.Add(image, ticket);
            if (TryName(url, out var name))
                LoadCached(image, url, name, default, ticket);
            else
                image.UriSource = uri;
        }

        // Stickers have a stable public address. Share in-flight downloads, but let each
        // caller choose its own decode size, autoplay and placeholder.
        internal static async Task<bool> TryLoadAsync(BitmapImage image, string url)
        {
            if (image == null || !TryName(url, out var name))
                return false;
            try
            {
                await _startup.Value;
                var cached = IsKnown(name);
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    var bytes = await DownloadBytesAsync(url, name);
                    if (bytes == null || bytes.Length == 0)
                        return false;
                    try
                    {
                        await SetBytesAsync(image, bytes);
                        return true;
                    }
                    catch (Exception ex)
                    {
                        Forget(name);
                        VoiceDiagnostics.MediaFailure("стикер", new Uri(url), $"декодер 0x{ex.HResult:X8}");
                        if (!cached)
                            return false;
                    }
                }
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.MediaFailure("стикер", new Uri(url), $"0x{ex.HResult:X8}");
            }
            return false;
        }

        private static async Task SetBytesAsync(BitmapImage image, byte[] bytes, object ticket = null)
        {
            using (var stream = new InMemoryRandomAccessStream())
            {
                await stream.WriteAsync(bytes.AsBuffer());
                if (!IsCurrent(image, ticket))
                    return;
                stream.Seek(0);
                await image.SetSourceAsync(stream);
            }
        }

        // Remember only a short-lived fingerprint, not signed URLs or attachment bytes.
        // Match the exact failed transform. The caller still validates the current alternate.
        private static readonly Dictionary<string, DateTime> _rejectedPreviews = new Dictionary<string, DateTime>();

        internal static bool PreferAlternate(Uri preview)
        {
            if (preview == null || !preview.IsAbsoluteUri)
                return false;
            lock (_lock)
            {
                if (_rejectedPreviews.Count == 0 || !TryName(preview.AbsoluteUri, out var key))
                    return false;
                return _rejectedPreviews.TryGetValue(key, out var until) && until > DateTime.UtcNow;
            }
        }

        private static void RememberRejectedPreview(Uri preview, int generation)
        {
            if (!TryName(preview.AbsoluteUri, out var key))
                return;
            lock (_lock)
            {
                if (generation != _generation)
                    return;
                if (_rejectedPreviews.Count >= 32)
                    _rejectedPreviews.Clear();
                _rejectedPreviews[key] = DateTime.UtcNow.AddMinutes(5);
            }
        }

        // A failed XAML thumbnail gets a bounded HTTP request. Signed message attachments
        // use the same network limits as icons but never enter the persistent icon cache.
        internal static async Task<bool> TryLoadPreviewAsync(BitmapImage image, Uri preview, Uri alternate, CancellationToken token)
        {
            var generation = Volatile.Read(ref _generation);
            var current = preview;
            bool rejected = false;
            for (int attempt = 0; attempt < 3 && !token.IsCancellationRequested; attempt++)
            {
                try
                {
                    var result = await FetchOnceAsync(current.AbsoluteUri, null, generation, token);
                    if (token.IsCancellationRequested || generation != Volatile.Read(ref _generation))
                        return false;
                    if (result.Bytes != null)
                    {
                        try
                        {
                            await SetBytesAsync(image, result.Bytes);
                            if (token.IsCancellationRequested)
                                return false;
                            if (rejected && current != preview)
                                RememberRejectedPreview(preview, generation);
                            if (Interlocked.Increment(ref _recoveredPreviews) <= 10)
                                VoiceDiagnostics.Log(current == preview ? "Картинка: загружена повторно по HTTP" : "Картинка: загружена по запасному адресу");
                            return true;
                        }
                        catch (Exception ex)
                        {
                            VoiceDiagnostics.MediaFailure("картинка", current, $"декодер 0x{ex.HResult:X8}");
                        }
                    }

                    if (alternate != null)
                    {
                        rejected = result.Unsupported;
                        current = alternate;
                        alternate = null;
                    }
                    else if (result.Retry && attempt < 2)
                        await Task.Delay(attempt == 0 ? 2000 : 6000, token);
                    else
                        return false;
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { return false; }
                catch (Exception ex)
                {
                    VoiceDiagnostics.MediaFailure("картинка", current, $"0x{ex.HResult:X8}");
                    return false;
                }
            }
            return false;
        }

        private static bool IsCurrent(BitmapImage image, object ticket)
            => ticket == null || (image != null && _assignments.TryGetValue(image, out var current) && ReferenceEquals(current, ticket));

        private static async void LoadCached(BitmapImage image, string url, string name, BitmapCacheKey key, object ticket = null)
        {
            try
            {
                var target = new WeakReference<BitmapImage>(image);
                if (!_startup.Value.IsCompleted)
                {
                    image = null;
                    await _startup.Value;
                    if (!target.TryGetTarget(out image) || !IsCurrent(image, ticket))
                        return;
                }
                if (IsKnown(name))
                {
                    // Detach both callbacks after the first decode. A reusable profile bitmap may
                    // later be assigned a different URI and must never delete the old file then.
                    void Detach(BitmapImage source)
                    {
                        source.ImageFailed -= Failed;
                        source.ImageOpened -= Opened;
                    }
                    void Opened(object sender, RoutedEventArgs args) => Detach((BitmapImage)sender);
                    void Failed(object sender, ExceptionRoutedEventArgs args)
                    {
                        var source = (BitmapImage)sender;
                        Detach(source);
                        if (!IsCurrent(source, ticket))
                            return;
                        Forget(name);
                        LoadCached(source, url, name, key, ticket);
                    }
                    image.ImageFailed += Failed;
                    image.ImageOpened += Opened;
                    image.UriSource = new Uri(LocalUri(name));
                    return;
                }

                // Queued network work must not hold images from a list that was already replaced.
                image = null;
                var bytes = await DownloadBytesAsync(url, name);
                if (!target.TryGetTarget(out image) || !IsCurrent(image, ticket))
                    return;

                if (bytes != null && bytes.Length > 0)
                {
                    await SetBytesAsync(image, bytes, ticket);
                    return;
                }
            }
            catch (Exception)
            {
                if (!IsCurrent(image, ticket))
                    return;
                // A failed decode should not keep broken bytes or a blank image cached.
                Forget(name);
            }
            Evict(key, image);
        }

        // ms-appdata only reaches local, roaming and temp, not LocalCache: 1.14.3 kept the files in LocalCache and
        // every picture failed to show. The cache now lives in LocalFolder\imagecache.
        private static string LocalUri(string name) => $"ms-appdata:///local/{FolderName}/{name}";

        private static bool Unindex(string name)
        {
            lock (_lock)
            {
                if (!_known.TryGetValue(name, out var item))
                    return false;
                _totalBytes -= item.Size;
                _known.Remove(name);
                return true;
            }
        }

        private static void Forget(string name)
        {
            if (!Unindex(name))
                return;
            _ = Task.Run(() =>
            {
                lock (_diskLock)
                {
                    if (!IsKnown(name))
                        TryDelete(Path.Combine(_folder, name));
                }
            });
        }

        private static bool TryName(string url, out string name)
        {
            name = null;
            if (string.IsNullOrEmpty(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
                return false;
            if (uri.Scheme != "https" && uri.Scheme != "http")
                return false;

            // FNV-1a 64 of the whole URL (size and format are part of it), keeping the picture's extension
            ulong hash = 14695981039346656037;
            foreach (var c in url)
            {
                hash ^= c;
                hash *= 1099511628211;
            }
            var ext = Path.GetExtension(uri.AbsolutePath);
            if (string.IsNullOrEmpty(ext) || ext.Length > 5)
                ext = ".png";
            name = hash.ToString("x16") + ext.ToLowerInvariant();
            return true;
        }

        private static bool IsKnown(string name)
        {
            Warmup();
            lock (_lock)
                return _known.ContainsKey(name);
        }

        private static bool TryDelete(string path)
        {
            try { File.Delete(path); return true; }
            catch (Exception) { return false; }
        }

        private static void Index(string name, long size, DateTime written)
        {
            lock (_lock)
            {
                if (_known.TryGetValue(name, out var old))
                    _totalBytes -= old.Size;
                _known[name] = (size, written);
                _totalBytes += size;
            }
        }

        private static void ScanFolderBackground()
        {
            try
            {
                var oldFolder = Path.Combine(ApplicationData.Current.LocalCacheFolder.Path, FolderName);
                if (Directory.Exists(oldFolder))
                {
                    try { Directory.Delete(oldFolder, true); } catch (Exception) { }
                }

                _folder = Path.Combine(ApplicationData.Current.LocalFolder.Path, FolderName);
                Directory.CreateDirectory(_folder);
                var cutoff = DateTime.UtcNow - MaxAge;
                foreach (var path in Directory.EnumerateFiles(_folder))
                {
                    try
                    {
                        var file = new FileInfo(path);
                        if (path.EndsWith(".part", StringComparison.OrdinalIgnoreCase) ||
                            file.LastWriteTimeUtc < cutoff || file.Length == 0 || file.Length > MaxImageBytes)
                        {
                            TryDelete(path);
                            continue;
                        }
                        Index(file.Name, file.Length, file.LastWriteTimeUtc);
                    }
                    catch (Exception) { }
                }
                lock (_diskLock)
                    MakeRoom(0, 0);
            }
            catch (Exception)
            {
                // Storage can be unavailable; network images must still work.
            }
        }

        // Called on a worker under _diskLock. Normal saves are O(1). Only sort the in-memory
        // index at a high-water mark, then leave headroom for the next batch of pictures.
        private static bool MakeRoom(int extraFiles, long extraBytes)
        {
            // Transient RAM pressure must not force a disk purge and later re-downloads.
            var lite = LiteModeService.UserEnabled;
            var maxBytes = lite ? 20L * 1024 * 1024 : MaxCacheBytes;
            var targetBytes = lite ? 15L * 1024 * 1024 : TargetCacheBytes;
            List<KeyValuePair<string, (long Size, DateTime Written)>> oldest;
            lock (_lock)
            {
                if (_totalBytes + extraBytes <= maxBytes && _known.Count + extraFiles <= MaxCacheFiles)
                    return true;
                oldest = new List<KeyValuePair<string, (long Size, DateTime Written)>>(_known);
            }
            oldest.Sort((a, b) => a.Value.Written.CompareTo(b.Value.Written));
            foreach (var entry in oldest)
            {
                lock (_lock)
                {
                    if (_totalBytes + extraBytes <= targetBytes && _known.Count + extraFiles <= TargetCacheFiles)
                        return true;
                }
                if (TryDelete(Path.Combine(_folder, entry.Key)))
                    Unindex(entry.Key);
            }
            lock (_lock)
                return _totalBytes + extraBytes <= maxBytes && _known.Count + extraFiles <= MaxCacheFiles;
        }

        public static async Task<(int Files, long Bytes)> GetStatsAsync()
        {
            await _startup.Value.ConfigureAwait(false);
            lock (_lock)
                return (_known.Count, _totalBytes);
        }

        public static Task ClearAsync()
        {
            TrimMemoryCache();
            lock (_lock)
            {
                _generation++;
                _downloads.Clear();
                _rejectedPreviews.Clear();
            }
            return Task.Run(async () =>
            {
                await _startup.Value.ConfigureAwait(false);
                lock (_diskLock)
                {
                    if (_folder == null || !Directory.Exists(_folder))
                        return;
                    foreach (var path in Directory.EnumerateFiles(_folder))
                    {
                        if (TryDelete(path))
                            Unindex(Path.GetFileName(path));
                    }
                }
            });
        }

        // One task includes the retries and disk commit. There is no gap between removing
        // a running HTTP request and making the file visible to the next caller.
        private static Task<byte[]> DownloadBytesAsync(string url, string name)
        {
            lock (_lock)
            {
                if (_downloads.TryGetValue(name, out var running))
                    return running;
                var generation = _generation;
                var task = Task.Run(() => FetchBytesAsync(url, name, generation));
                _downloads[name] = task;
                return task;
            }
        }

        private static async Task<byte[]> FetchBytesAsync(string url, string name, int generation)
        {
            try
            {
                await _startup.Value.ConfigureAwait(false);
                // The startup scan or a preceding writer may have indexed the file meanwhile.
                if (IsKnown(name))
                {
                    try { return File.ReadAllBytes(Path.Combine(_folder, name)); }
                    catch (Exception) { Forget(name); }
                }

                using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60)))
                {
                    for (int attempt = 0; attempt < 3; attempt++)
                    {
                        if (attempt != 0)
                            await Task.Delay(attempt == 1 ? 2000 : 6000, timeout.Token).ConfigureAwait(false);
                        if (generation != Volatile.Read(ref _generation))
                            return null;

                        var result = await FetchOnceAsync(url, name, generation, timeout.Token).ConfigureAwait(false);
                        if (!result.Retry)
                            return result.Bytes;
                    }
                }
            }
            catch (Exception) { }
            finally
            {
                lock (_lock)
                {
                    if (generation == _generation)
                        _downloads.Remove(name);
                }
            }
            return null;
        }

        // Do not retry an oversized response as a transient HTTP error. Read directly into
        // the final array for known lengths and enforce the same cap on chunked transfers.
        private static async Task<byte[]> ReadImageAsync(HttpContent content, CancellationToken token)
        {
            long? length = content.Headers.ContentLength;
            if (length > MaxImageBytes || length == 0)
                return null;

            using (var stream = await content.ReadAsStreamAsync().ConfigureAwait(false))
            {
                if (length.HasValue)
                {
                    var bytes = new byte[(int)length.Value];
                    int offset = 0;
                    while (offset < bytes.Length)
                    {
                        var read = await stream.ReadAsync(bytes, offset, bytes.Length - offset, token).ConfigureAwait(false);
                        if (read == 0)
                            throw new EndOfStreamException();
                        offset += read;
                    }
                    // A decompressed stream can be longer than the advertised length.
                    if (await stream.ReadAsync(new byte[1], 0, 1, token).ConfigureAwait(false) != 0)
                        return null;
                    return bytes;
                }

                var block = new byte[16384];
                using (var data = new MemoryStream())
                {
                    int read;
                    while ((read = await stream.ReadAsync(block, 0, block.Length, token).ConfigureAwait(false)) != 0)
                    {
                        if (data.Length + read > MaxImageBytes)
                            return null;
                        data.Write(block, 0, read);
                    }
                    return data.ToArray();
                }
            }
        }

        private static async Task<(byte[] Bytes, bool Retry, bool Unsupported)> FetchOnceAsync(string url, string name, int generation, CancellationToken token)
        {
            var lite = LiteModeService.IsEnabled;
            if (lite)
                await _liteSlots.WaitAsync(token).ConfigureAwait(false);
            try
            {
                await _slots.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    if (generation != Volatile.Read(ref _generation))
                        return (null, false, false);

                    bool preview = name == null;
                    bool sticker = !preview && url.IndexOf("/stickers/", StringComparison.OrdinalIgnoreCase) >= 0;
                    string kind = preview ? "картинка" : sticker ? "стикер" : null;
                    void Failed(string reason)
                    {
                        if (kind != null && !token.IsCancellationRequested)
                            VoiceDiagnostics.MediaFailure(kind, new Uri(url), reason);
                    }

                    byte[] bytes = null;
                    var watch = System.Diagnostics.Stopwatch.StartNew();
                    try
                    {
                        using (var request = CancellationTokenSource.CreateLinkedTokenSource(token))
                        {
                            request.CancelAfter(TimeSpan.FromSeconds(15));
                            using (var response = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, request.Token).ConfigureAwait(false))
                            {
                                var status = (int)response.StatusCode;
                                if (!response.IsSuccessStatusCode)
                                {
                                    Failed($"HTTP {status}");
                                    return (null, status >= 500 || status == 408, status == 415);
                                }
                                var type = response.Content.Headers.ContentType?.MediaType;
                                if (kind != null && !string.IsNullOrEmpty(type) &&
                                    !type.StartsWith("image/", StringComparison.OrdinalIgnoreCase) &&
                                    !type.Equals("application/octet-stream", StringComparison.OrdinalIgnoreCase))
                                {
                                    Failed($"HTTP {status}, ответ не является изображением");
                                    return (null, false, false);
                                }
                                bytes = await ReadImageAsync(response.Content, request.Token).ConfigureAwait(false);
                                if (bytes == null || bytes.Length == 0)
                                {
                                    Failed($"HTTP {status}, пустой ответ или превышен лимит");
                                    return (null, false, false);
                                }
                            }
                        }
                    }
                    catch (HttpRequestException ex) { Failed($"HTTP 0x{ex.HResult:X8}"); return (null, true, false); }
                    catch (IOException ex) { Failed($"чтение 0x{ex.HResult:X8}"); return (null, true, false); }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested) { Failed("тайм-аут"); return (null, true, false); }
                    finally
                    {
                        if (!token.IsCancellationRequested)
                            PerfTimings.Media(kind ?? "аватары и эмодзи", watch.Elapsed.TotalMilliseconds,
                                bytes != null && bytes.Length > 0, HostOf(url));
                    }

                    if (!preview)
                        SaveToDisk(name, bytes, generation);
                    return (bytes, false, false);
                }
                finally { _slots.Release(); }
            }
            finally { if (lite) _liteSlots.Release(); }
        }

        private static string HostOf(string url)
            => Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Host : "?";

        private static void SaveToDisk(string name, byte[] bytes, int generation)
        {
            lock (_diskLock)
            {
                if (generation != Volatile.Read(ref _generation) || _folder == null || IsKnown(name))
                    return;
                var path = Path.Combine(_folder, name);
                var temp = path + ".part";
                try
                {
                    if (!MakeRoom(1, bytes.Length))
                        return;
                    File.WriteAllBytes(temp, bytes);
                    if (File.Exists(path))
                        File.Delete(path);
                    File.Move(temp, path);
                    Index(name, bytes.Length, DateTime.UtcNow);
                }
                catch (Exception)
                {
                    TryDelete(temp);
                }
            }
        }
    }
}
