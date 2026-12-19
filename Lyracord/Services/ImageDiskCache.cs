using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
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
    /// avatar is a new URL and a new file; files unused for a month are removed.
    /// </summary>
    internal static class ImageDiskCache
    {
        private const string FolderName = "imagecache";
        private static readonly TimeSpan MaxAge = TimeSpan.FromDays(30);
        private const long MaxCacheBytes = 50L * 1024 * 1024;
        private const long TargetCacheBytes = 40L * 1024 * 1024;
        private const int MaxCacheFiles = 1500;
        private const int TargetCacheFiles = 1200;
        private const int MaxMemoryBitmaps = 192;
        private static int MemoryBitmapLimit => LiteModeService.IsEnabled ? 64 : MaxMemoryBitmaps;

        private readonly struct BitmapCacheKey : IEquatable<BitmapCacheKey>
        {
            public readonly string Url;
            public readonly int Size;
            public readonly bool AutoPlay;
            public readonly bool ByHeight;

            public BitmapCacheKey(string url, int size, bool autoPlay, bool byHeight)
            {
                Url = url;
                Size = size;
                AutoPlay = autoPlay;
                ByHeight = byHeight;
            }

            public bool Equals(BitmapCacheKey other)
                => Size == other.Size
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
                    hash = (hash * 397) ^ Size;
                    hash = (hash * 397) ^ (AutoPlay ? 1 : 0);
                    hash = (hash * 397) ^ (ByHeight ? 2 : 0);
                    return hash;
                }
            }
        }

        private static readonly object _lock = new object();
        private static readonly Dictionary<string, Task<byte[]>> _downloads = new Dictionary<string, Task<byte[]>>();
        private static readonly HttpClient _http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        private static HashSet<string> _known;
        private static string _folder;
        private static volatile bool _initialized;
        private static int _warmupStarted;
        private static int _clearGeneration;

        // UI-thread-only LRU cache for small BitmapImage instances (avatars, custom emoji, badges, decorations).
        private static readonly Dictionary<BitmapCacheKey, LinkedListNode<(BitmapCacheKey Key, BitmapImage Image)>> _lruMap
            = new Dictionary<BitmapCacheKey, LinkedListNode<(BitmapCacheKey Key, BitmapImage Image)>>(MaxMemoryBitmaps);
        private static readonly LinkedList<(BitmapCacheKey Key, BitmapImage Image)> _lruOrder
            = new LinkedList<(BitmapCacheKey Key, BitmapImage Image)>();
        private static int _lruGeneration;

        /// <summary>Starts indexing and pruning the disk cache on a background thread (safe to call repeatedly).</summary>
        public static void Warmup()
        {
            if (Interlocked.Exchange(ref _warmupStarted, 1) != 0)
                return;

            _ = Task.Run(ScanFolderBackground);
        }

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

        /// <summary>A picture for code-built lists: shown from the phone when cached, otherwise downloaded once and kept.</summary>
        public static BitmapImage Create(string url, int decodeWidth)
        {
            var image = new BitmapImage { DecodePixelWidth = decodeWidth, DecodePixelType = DecodePixelType.Logical };
            Load(image, url);
            return image;
        }

        public static void TrimMemoryCache()
            => Interlocked.Increment(ref _clearGeneration);

        /// <summary>
        /// UI-thread helper returning a shared LRU-cached <see cref="BitmapImage"/> backed by disk and deduplicated HTTP downloads.
        /// Displays downloaded bytes directly from memory without waiting for the background flash write.
        /// </summary>
        public static BitmapImage GetOrCreateBitmap(string url, int decodeSize, bool autoPlay = false, bool byHeight = false)
        {
            if (string.IsNullOrWhiteSpace(url))
                return null;

            if (LiteModeService.IsEnabled)
            {
                autoPlay = false;
                if (decodeSize > 64)
                    decodeSize = 64;
            }

            var gen = Volatile.Read(ref _clearGeneration);
            if (_lruGeneration != gen)
            {
                _lruMap.Clear();
                _lruOrder.Clear();
                _lruGeneration = gen;
            }

            var key = new BitmapCacheKey(url, decodeSize, autoPlay, byHeight);
            if (_lruMap.TryGetValue(key, out var existing))
            {
                if (!ReferenceEquals(existing, _lruOrder.First))
                {
                    _lruOrder.Remove(existing);
                    _lruOrder.AddFirst(existing);
                }
                return existing.Value.Image;
            }

            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
                return null;

            var image = new BitmapImage
            {
                DecodePixelType = DecodePixelType.Logical,
                AutoPlay = autoPlay
            };

            if (decodeSize > 0)
            {
                if (byHeight)
                    image.DecodePixelHeight = decodeSize;
                else
                    image.DecodePixelWidth = decodeSize;
            }

            var node = _lruOrder.AddFirst((key, image));
            _lruMap[key] = node;
            while (_lruOrder.Count > MemoryBitmapLimit)
            {
                var last = _lruOrder.Last;
                _lruMap.Remove(last.Value.Key);
                _lruOrder.RemoveLast();
            }

            if (uri.Scheme == "ms-appdata" || !TryName(url, out var name))
            {
                image.UriSource = uri;
                return image;
            }

            if (IsKnown(name))
            {
                ExceptionRoutedEventHandler failed = null;
                failed = (s, e) =>
                {
                    image.ImageFailed -= failed;
                    Forget(name);
                    try { image.UriSource = uri; } catch (Exception) { }
                };
                image.ImageFailed += failed;
                image.UriSource = new Uri(LocalUri(name));
                return image;
            }

            LoadIntoBitmapFromNetworkAsync(image, url, uri, name);
            return image;
        }

        private static async void LoadIntoBitmapFromNetworkAsync(BitmapImage image, string url, Uri uri, string name)
        {
            try
            {
                var bytes = await DownloadWithRetryAsync(url, name);
                if (bytes != null && bytes.Length > 0)
                {
                    try
                    {
                        using (var ras = new InMemoryRandomAccessStream())
                        {
                            await ras.WriteAsync(bytes.AsBuffer());
                            ras.Seek(0);
                            await image.SetSourceAsync(ras);
                        }
                        return;
                    }
                    catch (Exception)
                    {
                    }
                }

                image.UriSource = uri;
            }
            catch (Exception)
            {
                try { image.UriSource = uri; } catch (Exception) { }
            }
        }

        public static async void Load(BitmapImage image, string url)
        {
            try
            {
                if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
                    return;
                if (!TryName(url, out var name))
                {
                    image.UriSource = uri;
                    return;
                }
                if (IsKnown(name))
                {
                    // if the copy on the phone cannot be shown, forget it and take the picture from the network
                    ExceptionRoutedEventHandler failed = null;
                    failed = (s, e) =>
                    {
                        image.ImageFailed -= failed;
                        Forget(name);
                        try { image.UriSource = uri; } catch (Exception) { }
                    };
                    image.ImageFailed += failed;
                    image.UriSource = new Uri(LocalUri(name));
                    return;
                }

                var bytes = await DownloadWithRetryAsync(url, name);
                if (bytes != null && bytes.Length > 0)
                {
                    try
                    {
                        using (var ras = new InMemoryRandomAccessStream())
                        {
                            await ras.WriteAsync(bytes.AsBuffer());
                            ras.Seek(0);
                            await image.SetSourceAsync(ras);
                        }
                        return;
                    }
                    catch (Exception)
                    {
                    }
                }

                image.UriSource = uri; // fallback if in-memory decode failed
            }
            catch (Exception)
            {
                // a missing picture must never break a page
            }
        }

        // ms-appdata only reaches local, roaming and temp, not LocalCache: 1.14.3 kept the files in LocalCache and
        // every picture failed to show. The cache now lives in LocalFolder\imagecache.
        private static string LocalUri(string name) => $"ms-appdata:///local/{FolderName}/{name}";

        private static void Forget(string name)
        {
            string path = null;
            lock (_lock)
            {
                _known?.Remove(name);
                if (_folder != null)
                    path = Path.Combine(_folder, name);
            }
            if (path != null)
                _ = Task.Run(() => { try { File.Delete(path); } catch (Exception) { } });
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

            string folder;
            lock (_lock)
            {
                EnsureFolderPath();
                if (_known.Contains(name))
                    return true;
                if (_initialized)
                    return false;
                folder = _folder;
            }

            if (folder == null)
                return false;

            // Brief window before background indexing finishes: check the single file directly.
            try
            {
                if (File.Exists(Path.Combine(folder, name)))
                {
                    lock (_lock)
                        _known.Add(name);
                    return true;
                }
            }
            catch (Exception)
            {
            }

            return false;
        }

        // must be called under _lock — O(1), no directory enumeration
        private static void EnsureFolderPath()
        {
            if (_known == null)
                _known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (_folder != null)
                return;

            try
            {
                _folder = Path.Combine(ApplicationData.Current.LocalFolder.Path, FolderName);
                Directory.CreateDirectory(_folder);
            }
            catch (Exception)
            {
                _folder = null;
            }
        }

        private static void ScanFolderBackground()
        {
            string folder;
            lock (_lock)
            {
                EnsureFolderPath();
                folder = _folder;
            }

            if (folder == null)
            {
                _initialized = true;
                return;
            }

            try
            {
                // leftovers of 1.14.3/1.15.0, which used LocalCache (unreachable through ms-appdata)
                var oldFolder = Path.Combine(ApplicationData.Current.LocalCacheFolder.Path, FolderName);
                if (Directory.Exists(oldFolder))
                {
                    try { Directory.Delete(oldFolder, true); } catch (Exception) { }
                }

                var old = new List<string>();
                var kept = new List<(string Path, string Name, long Size, DateTime ModifiedUtc)>();
                var keptNames = new List<string>();
                long totalBytes = 0;
                var cutoff = DateTime.UtcNow - MaxAge;

                foreach (var file in Directory.GetFiles(folder))
                {
                    try
                    {
                        var fi = new FileInfo(file);
                        if (file.EndsWith(".part", StringComparison.OrdinalIgnoreCase) || fi.LastWriteTimeUtc < cutoff)
                        {
                            old.Add(file);
                        }
                        else
                        {
                            var name = fi.Name;
                            totalBytes += fi.Length;
                            kept.Add((file, name, fi.Length, fi.LastWriteTimeUtc));
                        }
                    }
                    catch (Exception)
                    {
                    }
                }

                // Cap total disk usage and file count (oldest files first) so the cache cannot grow unbounded.
                var maxBytes = LiteModeService.IsEnabled ? 20L * 1024 * 1024 : MaxCacheBytes;
                var targetBytes = LiteModeService.IsEnabled ? 15L * 1024 * 1024 : TargetCacheBytes;
                if (totalBytes > maxBytes || kept.Count > MaxCacheFiles)
                {
                    kept.Sort((a, b) => a.ModifiedUtc.CompareTo(b.ModifiedUtc));
                    var remainingFiles = kept.Count;
                    var skip = 0;
                    foreach (var entry in kept)
                    {
                        if (totalBytes <= targetBytes && remainingFiles <= TargetCacheFiles)
                            break;
                        old.Add(entry.Path);
                        totalBytes -= entry.Size;
                        remainingFiles--;
                        skip++;
                    }
                    for (var i = skip; i < kept.Count; i++)
                        keptNames.Add(kept[i].Name);
                }
                else
                {
                    for (var i = 0; i < kept.Count; i++)
                        keptNames.Add(kept[i].Name);
                }

                lock (_lock)
                {
                    EnsureFolderPath();
                    foreach (var name in keptNames)
                        _known.Add(name);
                    _initialized = true;
                }

                foreach (var file in old)
                {
                    try { File.Delete(file); } catch (Exception) { }
                }
            }
            catch (Exception)
            {
                _initialized = true;
            }
        }

        /// <summary>Returns the current cached file count and total size in bytes.</summary>
        public static Task<(int Files, long Bytes)> GetStatsAsync()
        {
            return Task.Run(() =>
            {
                string folder;
                lock (_lock)
                {
                    EnsureFolderPath();
                    folder = _folder;
                }
                if (folder == null || !Directory.Exists(folder))
                    return (0, 0L);

                var count = 0;
                long bytes = 0;
                foreach (var file in Directory.GetFiles(folder))
                {
                    try
                    {
                        if (file.EndsWith(".part", StringComparison.OrdinalIgnoreCase))
                            continue;
                        count++;
                        bytes += new FileInfo(file).Length;
                    }
                    catch (Exception)
                    {
                    }
                }
                return (count, bytes);
            });
        }

        /// <summary>Deletes all cached pictures from LocalState\imagecache.</summary>
        public static Task ClearAsync()
        {
            Interlocked.Increment(ref _clearGeneration);
            return Task.Run(() =>
            {
                string folder;
                lock (_lock)
                {
                    EnsureFolderPath();
                    folder = _folder;
                    _known?.Clear();
                }
                if (folder == null || !Directory.Exists(folder))
                    return;

                foreach (var file in Directory.GetFiles(folder))
                {
                    try { File.Delete(file); } catch (Exception) { }
                }
            });
        }

        /// <summary>
        /// The download again after 2 and 6 s when it failed: the phone's network often drops for a moment (badges
        /// and avatars stayed empty until the page was opened again). Null when all three tries failed.
        /// </summary>
        private static async Task<byte[]> DownloadWithRetryAsync(string url, string name)
        {
            var bytes = await DownloadBytesAsync(url, name);
            foreach (var delay in new[] { 2000, 6000 })
            {
                if (bytes != null && bytes.Length > 0)
                    break;
                await Task.Delay(delay);
                if (IsKnown(name))
                    return await DownloadBytesAsync(url, name); // another request got it meanwhile and saved it
                bytes = await DownloadBytesAsync(url, name);
            }
            return bytes;
        }

        private static Task<byte[]> DownloadBytesAsync(string url, string name)
        {
            Warmup();

            lock (_lock)
            {
                EnsureFolderPath();
                if (_folder == null)
                    return Task.FromResult<byte[]>(null);
                if (_downloads.TryGetValue(name, out var running))
                    return running;
                var folder = _folder;
                var task = Task.Run(() => FetchBytesAsync(url, name, folder));
                _downloads[name] = task;
                return task;
            }
        }

        private static async Task<byte[]> FetchBytesAsync(string url, string name, string folder)
        {
            try
            {
                var watch = System.Diagnostics.Stopwatch.StartNew();
                byte[] bytes;
                try
                {
                    bytes = await _http.GetByteArrayAsync(url).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    PerfTimings.Media("аватары и эмодзи", watch.Elapsed.TotalMilliseconds, false, HostOf(url));
                    throw;
                }
                PerfTimings.Media("аватары и эмодзи", watch.Elapsed.TotalMilliseconds, bytes != null && bytes.Length > 0, HostOf(url));
                if (bytes == null || bytes.Length == 0)
                    return null;

                _ = Task.Run(() => SaveToDisk(folder, name, bytes));
                return bytes;
            }
            catch (Exception)
            {
                return null;
            }
            finally
            {
                lock (_lock)
                    _downloads.Remove(name);
            }
        }

        private static string HostOf(string url)
            => Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Host : "?";

        private static void SaveToDisk(string folder, string name, byte[] bytes)
        {
            var path = Path.Combine(folder, name);
            var temp = path + ".part";
            try
            {
                File.WriteAllBytes(temp, bytes);
                if (File.Exists(path))
                    File.Delete(path);
                File.Move(temp, path);
                lock (_lock)
                {
                    EnsureFolderPath();
                    _known.Add(name);
                }
            }
            catch (Exception)
            {
                try { if (File.Exists(temp)) File.Delete(temp); } catch (Exception) { }
            }
        }
    }
}
