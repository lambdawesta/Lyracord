using System;
using System.Collections.Concurrent;
using System.Diagnostics;

namespace DSharpPlus
{
    /// <summary>
    /// Timings of the gateway work for the app's report: how big READY was, how long unpacking, JSON parsing and
    /// filling the cache took, and every event whose handling was slow. Holds no message content or tokens.
    /// </summary>
    public sealed partial class DiscordClient
    {
        /// <summary>
        /// Build number of the official client this one presents itself as (X-Super-Properties and IDENTIFY).
        /// Discord hides newer features from old builds: with 325421 (2024) the profile returned no evolving badges
        /// (Game Time, Streaming, ... Nov 2026). Set before creating the client; the app can override it.
        /// </summary>
        public static int ClientBuildNumber { get; set; } = DefaultClientBuildNumber;

        /// <summary>Stable web client, 21 Nov 2026 (678976, e85e837).</summary>
        public const int DefaultClientBuildNumber = 678976;

        private readonly ConcurrentQueue<string> _diagnostics = new ConcurrentQueue<string>();

        /// <summary>Raised for each new timing line (also kept in <see cref="Diagnostics"/>).</summary>
        public event Action<string> DiagnosticAdded;

        /// <summary>The latest timing lines, oldest first.</summary>
        public string[] Diagnostics => this._diagnostics.ToArray();

        // filled while one gateway message is handled (messages are handled one after another)
        private long _rxCompressedBytes, _rxBytes, _rxReadyBytes;
        private double _rxDecompressMs, _rxParseMs;
        private string _rxEvent;

        // the last payloads sent to the gateway: when Discord closes with 4002 ("could not decode what you sent")
        // the log says what it was. IDENTIFY and RESUME (they carry the token) and heartbeats are not kept.
        private readonly ConcurrentQueue<string> _recentSends = new ConcurrentQueue<string>();

        internal void RememberSentPayload(string json)
        {
            if (string.IsNullOrEmpty(json) || json.Contains("\"token\"") || json.StartsWith("{\"op\":1,", StringComparison.Ordinal))
                return;
            var line = $"{DateTime.Now:HH:mm:ss} {json.Length} B: " + (json.Length > 240 ? json.Substring(0, 240) + "…" : json);
            this._recentSends.Enqueue(line);
            while (this._recentSends.Count > 5 && this._recentSends.TryDequeue(out _)) { }
        }

        internal void ReportGatewayClose(int code, string message)
        {
            if (code < 4000 || code >= 5000)
                return;
            var sends = this._recentSends.ToArray();
            this.AddDiagnostic($"соединение закрыто Discord: {code} '{message}'; последние отправленные: " +
                               (sends.Length == 0 ? "нет" : string.Join(" | ", sends)));
        }

        internal static double Ms(long fromTimestamp)
            => (Stopwatch.GetTimestamp() - fromTimestamp) * 1000.0 / Stopwatch.Frequency;

        internal void AddDiagnostic(string line)
        {
            this._diagnostics.Enqueue(line);
            while (this._diagnostics.Count > 60 && this._diagnostics.TryDequeue(out _)) { }
            try { this.DiagnosticAdded?.Invoke(line); } catch (Exception) { }
        }

        private static string Size(long bytes)
            => bytes >= 1024 * 1024 ? $"{bytes / 1048576.0:0.0} МБ" : $"{bytes / 1024.0:0} КБ";

        /// <summary>Called after a gateway message was fully handled.</summary>
        private void ReportMessage(double totalMs)
        {
            var isReady = this._rxEvent == "READY";
            // READY always; other events only when large or slow
            if (!isReady && totalMs < 150 && this._rxBytes < 256 * 1024)
                return;

            var name = this._rxEvent ?? "?";
            var line = this._rxCompressedBytes > 0
                ? $"{name}: {Size(this._rxCompressedBytes)} сжато → {Size(this._rxBytes)}, распаковка {this._rxDecompressMs:0} мс, JSON {this._rxParseMs:0} мс, всего {totalMs:0} мс"
                : $"{name}: {Size(this._rxBytes)}, JSON {this._rxParseMs:0} мс, всего {totalMs:0} мс";
            if (isReady && !this._readyGuildCacheRejected)
                line += $", версий серверов {this.ReadyGuildVersionCount}";
            this.AddDiagnostic(line);
        }
    }
}
