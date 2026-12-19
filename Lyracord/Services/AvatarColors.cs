using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading.Tasks;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using Windows.UI;

namespace Unicord.Universal.Services
{
    /// <summary>
    /// The colour of an avatar for the voice call tiles (like the official client): the dominant colourful hue of a
    /// 32 px copy of the avatar, darkened so white names and icons stay readable. Grey avatars give a grey tile.
    /// Results are kept per avatar URL (tiles are rebuilt on every voice state change).
    /// </summary>
    internal static class AvatarColors
    {
        private static readonly Dictionary<string, Color?> _cache = new Dictionary<string, Color?>();
        private static readonly Dictionary<string, Task<Color?>> _pending = new Dictionary<string, Task<Color?>>();
        private static readonly HttpClient _http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };

        public static bool TryGetCached(string avatarUrl, out Color? color)
        {
            lock (_cache)
                return _cache.TryGetValue(avatarUrl ?? "", out color);
        }

        public static Task<Color?> GetAsync(string avatarUrl)
        {
            if (string.IsNullOrEmpty(avatarUrl))
                return Task.FromResult<Color?>(null);
            // the default avatars are packaged images (ms-appx), not something to download
            if (!avatarUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && !avatarUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                return Task.FromResult<Color?>(null);
            lock (_cache)
            {
                if (_cache.TryGetValue(avatarUrl, out var known))
                    return Task.FromResult(known);
                if (_pending.TryGetValue(avatarUrl, out var running))
                    return running;
                var task = ComputeAsync(avatarUrl);
                _pending[avatarUrl] = task;
                return task;
            }
        }

        private static async Task<Color?> ComputeAsync(string avatarUrl)
        {
            Color? result = null;
            try
            {
                var bytes = await _http.GetByteArrayAsync(SmallPng(avatarUrl)).ConfigureAwait(false);
                using (var stream = new InMemoryRandomAccessStream())
                {
                    await stream.WriteAsync(bytes.AsBuffer());
                    stream.Seek(0);
                    var decoder = await BitmapDecoder.CreateAsync(stream);
                    var pixels = await decoder.GetPixelDataAsync(
                        BitmapPixelFormat.Bgra8,
                        BitmapAlphaMode.Straight,
                        new BitmapTransform { ScaledWidth = 24, ScaledHeight = 24, InterpolationMode = BitmapInterpolationMode.Linear },
                        ExifOrientationMode.IgnoreExifOrientation,
                        ColorManagementMode.DoNotColorManage);
                    result = Dominant(pixels.DetachPixelData());
                }
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log("Плитки: цвет аватарки", ex);
            }

            lock (_cache)
            {
                _cache[avatarUrl] = result;
                _pending.Remove(avatarUrl);
            }
            return result;
        }

        /// <summary>The avatar as a 32 px PNG (the decoder of the phone does not read WebP; animated ones give their first frame).</summary>
        private static string SmallPng(string url)
        {
            var builder = new UriBuilder(url);
            var path = builder.Path;
            var dot = path.LastIndexOf('.');
            var slash = path.LastIndexOf('/');
            builder.Path = (dot > slash ? path.Substring(0, dot) : path) + ".png";
            builder.Query = "size=32";
            return builder.Uri.ToString();
        }

        /// <summary>
        /// Hue histogram weighted by saturation and brightness (colourful pixels count most); the strongest hue's
        /// average colour, or the plain average when the avatar is nearly grey. Then a dark tile tone of it.
        /// </summary>
        private static Color? Dominant(byte[] bgra)
        {
            const int Bins = 24;
            var weight = new double[Bins];
            var r = new double[Bins];
            var g = new double[Bins];
            var b = new double[Bins];
            double allR = 0, allG = 0, allB = 0, all = 0, colourful = 0;

            for (var i = 0; i + 3 < bgra.Length; i += 4)
            {
                if (bgra[i + 3] < 128)
                    continue;
                double pb = bgra[i] / 255.0, pg = bgra[i + 1] / 255.0, pr = bgra[i + 2] / 255.0;
                allR += pr; allG += pg; allB += pb; all++;

                var max = Math.Max(pr, Math.Max(pg, pb));
                var min = Math.Min(pr, Math.Min(pg, pb));
                var delta = max - min;
                var sat = max <= 0 ? 0 : delta / max;
                if (sat < 0.2 || max < 0.15)
                    continue;

                double hue;
                if (max == pr) hue = ((pg - pb) / delta + 6) % 6;
                else if (max == pg) hue = (pb - pr) / delta + 2;
                else hue = (pr - pg) / delta + 4;
                var bin = (int)(hue / 6 * Bins) % Bins;

                var w = sat * max;
                weight[bin] += w; r[bin] += pr * w; g[bin] += pg * w; b[bin] += pb * w;
                colourful += w;
            }

            if (all == 0)
                return null;

            double cr, cg, cb;
            if (colourful < all * 0.08)
            {
                cr = allR / all; cg = allG / all; cb = allB / all; // a grey avatar: its grey
            }
            else
            {
                // the strongest hue with its neighbours, so a hue split over two bins is not lost
                var best = 0;
                double bestWeight = -1;
                for (var i = 0; i < Bins; i++)
                {
                    var w = weight[i] + 0.5 * (weight[(i + 1) % Bins] + weight[(i + Bins - 1) % Bins]);
                    if (w > bestWeight) { bestWeight = w; best = i; }
                }
                double sw = 0, sr = 0, sg = 0, sb = 0;
                foreach (var i in new[] { (best + Bins - 1) % Bins, best, (best + 1) % Bins })
                {
                    sw += weight[i]; sr += r[i]; sg += g[i]; sb += b[i];
                }
                cr = sr / sw; cg = sg / sw; cb = sb / sw;
            }

            return TileTone(cr, cg, cb);
        }

        /// <summary>Same hue, saturation capped, lightness set to a dark tile level for white text.</summary>
        private static Color TileTone(double r, double g, double b)
        {
            var max = Math.Max(r, Math.Max(g, b));
            var min = Math.Min(r, Math.Min(g, b));
            var l = (max + min) / 2;
            double h = 0, s = 0;
            var d = max - min;
            if (d > 0)
            {
                s = l > 0.5 ? d / (2 - max - min) : d / (max + min);
                if (max == r) h = ((g - b) / d + (g < b ? 6 : 0)) / 6;
                else if (max == g) h = ((b - r) / d + 2) / 6;
                else h = ((r - g) / d + 4) / 6;
            }

            s = Math.Min(s, 0.55);
            l = 0.27;

            double Hue(double p, double q, double t)
            {
                if (t < 0) t += 1;
                if (t > 1) t -= 1;
                if (t < 1.0 / 6) return p + (q - p) * 6 * t;
                if (t < 0.5) return q;
                if (t < 2.0 / 3) return p + (q - p) * (2.0 / 3 - t) * 6;
                return p;
            }
            var q2 = l < 0.5 ? l * (1 + s) : l + s - l * s;
            var p2 = 2 * l - q2;
            byte B(double v) => (byte)Math.Round(Math.Max(0, Math.Min(1, v)) * 255);
            return Color.FromArgb(255, B(Hue(p2, q2, h + 1.0 / 3)), B(Hue(p2, q2, h)), B(Hue(p2, q2, h - 1.0 / 3)));
        }
    }
}
