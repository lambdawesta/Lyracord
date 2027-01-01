using System;
using System.Threading;

namespace Unicord.Universal.Services
{
    /// <summary>
    /// Low-RAM / data-saver toggle persisted in LocalSettings and cached in a volatile int so hot UI rendering
    /// paths perform zero WinRT IPC.
    /// </summary>
    internal static class LiteModeService
    {
        public const string SettingKey = "LiteMode";

        // -1 = uninitialized, 0 = off, 1 = on
        private static int _cached = -1;

        public static event EventHandler Changed;

        // System pressure is temporary. Keep the saved switch independent of the effective mode.
        private static volatile bool _underPressure;
        public static bool IsEnabled => _underPressure || UserEnabled;
        internal static int MessageBudget => _underPressure ? 128 : UserEnabled ? 512 : SystemPlatform.Mobile ? 1024 : 4096;

        internal static void SetMemoryPressure(bool high)
        {
            if (high == _underPressure)
                return;
            _underPressure = high;
            DiscordManager.Discord?.ResizeMessageCache(MessageBudget);
        }

        internal static void TrimCaches()
        {
            ImageDiskCache.TrimMemoryCache();
            VoiceMessages.ClearCache();
        }

        public static bool UserEnabled
        {
            get
            {
                var v = Volatile.Read(ref _cached);
                if (v < 0)
                {
                    bool enabled = false;
                    try { enabled = App.LocalSettings.Read(SettingKey, false); }
                    catch (Exception) { }
                    v = enabled ? 1 : 0;
                    Volatile.Write(ref _cached, v);
                }
                return v == 1;
            }
            set
            {
                var next = value ? 1 : 0;
                var prev = Volatile.Read(ref _cached);
                if (prev == next)
                    return;

                Volatile.Write(ref _cached, next);
                try { App.LocalSettings.Save(SettingKey, value); }
                catch (Exception) { }

                DiscordManager.Discord?.ResizeMessageCache(MessageBudget);
                if (value)
                    TrimCaches();

                Changed?.Invoke(null, EventArgs.Empty);
            }
        }
    }
}
