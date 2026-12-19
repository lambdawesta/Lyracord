using System;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;
using DSharpPlus;
using Microsoft.Toolkit.Uwp.UI;
using Windows.Storage;
using Windows.UI.Xaml.Controls;

namespace Unicord.Universal.Services
{
    internal readonly struct CacheBucketStats
    {
        public CacheBucketStats(int files, long bytes)
        {
            Files = files;
            Bytes = bytes;
        }

        public int Files { get; }
        public long Bytes { get; }
    }

    internal sealed class CacheSummary
    {
        public CacheBucketStats Images { get; set; }
        public CacheBucketStats ChatMedia { get; set; }
        public CacheBucketStats Guilds { get; set; }
        public CacheBucketStats Temp { get; set; }

        public int TotalFiles => Images.Files + ChatMedia.Files + Guilds.Files + Temp.Files;
        public long TotalBytes => Images.Bytes + ChatMedia.Bytes + Guilds.Bytes + Temp.Bytes;
    }

    /// <summary>
    /// Measures and selectively clears Lyracord's four local storage buckets: imagecache, chat media ImageCache,
    /// guildcache, and temporary files / diagnostic log.
    /// </summary>
    internal static class CacheManagerService
    {
        private const string ChatMediaFolderName = "ImageCache";
        private const string GuildCacheFolderName = "guildcache";
        private const string LogFileName = "voice-app.log";

        public static async Task<CacheSummary> GetSummaryAsync()
        {
            var imagesTask = ImageDiskCache.GetStatsAsync();

            var localRoot = ApplicationData.Current.LocalFolder.Path;
            var tempRoot = ApplicationData.Current.TemporaryFolder.Path;
            var chatMediaPath = Path.Combine(tempRoot, ChatMediaFolderName);
            var guildCachePath = Path.Combine(localRoot, GuildCacheFolderName);
            var logPath = Path.Combine(localRoot, LogFileName);

            var bgTask = Task.Run(() =>
            {
                var chatMedia = MeasureDirectory(chatMediaPath);
                var guilds = MeasureDirectory(guildCachePath);
                var temp = MeasureDirectory(tempRoot, excludeSubdir: ChatMediaFolderName);

                var tempFiles = temp.Files;
                var tempBytes = temp.Bytes;
                try
                {
                    var logInfo = new FileInfo(logPath);
                    if (logInfo.Exists)
                    {
                        tempFiles++;
                        tempBytes += logInfo.Length;
                    }
                }
                catch (Exception) { }

                return (chatMedia, guilds, new CacheBucketStats(tempFiles, tempBytes));
            });

            var images = await imagesTask;
            var (chat, guild, tmp) = await bgTask;

            return new CacheSummary
            {
                Images = new CacheBucketStats(images.Files, images.Bytes),
                ChatMedia = chat,
                Guilds = guild,
                Temp = tmp
            };
        }

        public static Task ClearImagesAsync()
            => ImageDiskCache.ClearAsync();

        public static async Task ClearChatMediaAsync()
        {
            try { await ImageCache.Instance.ClearAsync(); }
            catch (Exception) { }

            var path = Path.Combine(ApplicationData.Current.TemporaryFolder.Path, ChatMediaFolderName);
            await Task.Run(() => DeleteDirectoryContents(path));
        }

        public static Task ClearGuildCacheAsync()
        {
            var path = Path.Combine(ApplicationData.Current.LocalFolder.Path, GuildCacheFolderName);
            return Task.Run(() =>
            {
                try { DiscordClient.ClearGuildCache(); }
                catch (Exception) { }
                DeleteDirectoryContents(path);
            });
        }

        public static async Task ClearTempFilesAsync()
        {
            try { await WebView.ClearTemporaryWebDataAsync(); }
            catch (Exception) { }

            var tempRoot = ApplicationData.Current.TemporaryFolder.Path;
            var logPath = Path.Combine(ApplicationData.Current.LocalFolder.Path, LogFileName);
            await Task.Run(() =>
            {
                DeleteDirectoryContents(tempRoot, excludeSubdir: ChatMediaFolderName);
                try
                {
                    if (File.Exists(logPath))
                        File.Delete(logPath);
                }
                catch (Exception) { }
            });
        }

        public static async Task ClearAllAsync()
        {
            await ClearImagesAsync();
            await ClearChatMediaAsync();
            await ClearGuildCacheAsync();
            await ClearTempFilesAsync();
        }

        public static string FormatSize(long bytes)
        {
            if (bytes <= 0)
                return "0 KB";
            if (bytes >= 1024L * 1024L)
                return string.Format(CultureInfo.CurrentCulture, "{0:0.0} MB", bytes / (1024.0 * 1024.0));
            if (bytes >= 1024L)
                return string.Format(CultureInfo.CurrentCulture, "{0:0} KB", Math.Max(1.0, bytes / 1024.0));
            return string.Format(CultureInfo.CurrentCulture, "{0} B", bytes);
        }

        private static CacheBucketStats MeasureDirectory(string path, string excludeSubdir = null, bool skipPartFiles = false)
        {
            if (string.IsNullOrEmpty(path) || !Directory.Exists(path))
                return new CacheBucketStats(0, 0);

            int files = 0;
            long bytes = 0;
            try
            {
                foreach (var file in Directory.GetFiles(path))
                {
                    try
                    {
                        if (skipPartFiles && file.EndsWith(".part", StringComparison.OrdinalIgnoreCase))
                            continue;
                        files++;
                        bytes += new FileInfo(file).Length;
                    }
                    catch (Exception) { }
                }

                foreach (var dir in Directory.GetDirectories(path))
                {
                    if (!string.IsNullOrEmpty(excludeSubdir) &&
                        string.Equals(Path.GetFileName(dir), excludeSubdir, StringComparison.OrdinalIgnoreCase))
                        continue;

                    var sub = MeasureDirectory(dir, excludeSubdir: null, skipPartFiles: skipPartFiles);
                    files += sub.Files;
                    bytes += sub.Bytes;
                }
            }
            catch (Exception) { }

            return new CacheBucketStats(files, bytes);
        }

        private static void DeleteDirectoryContents(string path, string excludeSubdir = null)
        {
            if (string.IsNullOrEmpty(path) || !Directory.Exists(path))
                return;

            try
            {
                foreach (var file in Directory.GetFiles(path))
                {
                    try { File.Delete(file); }
                    catch (Exception) { }
                }

                foreach (var dir in Directory.GetDirectories(path))
                {
                    if (!string.IsNullOrEmpty(excludeSubdir) &&
                        string.Equals(Path.GetFileName(dir), excludeSubdir, StringComparison.OrdinalIgnoreCase))
                        continue;

                    try { Directory.Delete(dir, recursive: true); }
                    catch (Exception)
                    {
                        DeleteDirectoryContents(dir);
                    }
                }
            }
            catch (Exception) { }
        }
    }
}
