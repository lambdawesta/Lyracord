using System;
using Unicord.Universal.Services;

namespace Unicord.Universal.Models.Voice
{
    /// <summary>
    /// Persisted Go Live screen sharing quality presets (long-edge resolution, FPS and bitrate).
    /// Changes apply the next time screen sharing starts.
    /// </summary>
    internal static class ScreenShareSettings
    {
        private const string ResolutionKey = "ScreenShareMaxEdge";
        private const string FpsKey = "ScreenShareFps";
        private const string BitrateKey = "ScreenShareBitrateKbps";

        public static readonly uint[] ResolutionOptions = { 480u, 768u, 960u, 1280u, 1920u };
        public static readonly uint[] FpsOptions = { 15u, 24u, 30u };
        public static readonly uint[] BitrateKbpsOptions = { 0u, 900u, 1400u, 2500u, 4000u };

        private static uint DefaultResolution => SystemPlatform.Mobile ? 768u : 1280u;

        public static uint MaxLongEdge
        {
            get => SnapOption(App.LocalSettings.Read(ResolutionKey, DefaultResolution), ResolutionOptions, DefaultResolution);
            set => App.LocalSettings.Save(ResolutionKey, SnapOption(value, ResolutionOptions, DefaultResolution));
        }

        public static uint Fps
        {
            get => SnapOption(App.LocalSettings.Read(FpsKey, 30u), FpsOptions, 30u);
            set => App.LocalSettings.Save(FpsKey, SnapOption(value, FpsOptions, 30u));
        }

        public static uint BitrateKbps
        {
            get
            {
                var raw = App.LocalSettings.Read(BitrateKey, 0u);
                return Array.IndexOf(BitrateKbpsOptions, raw) >= 0 ? raw : 0u;
            }
            set
            {
                var valid = Array.IndexOf(BitrateKbpsOptions, value) >= 0 ? value : 0u;
                App.LocalSettings.Save(BitrateKey, valid);
            }
        }

        public static int ResolutionIndex
        {
            get => Math.Max(0, Array.IndexOf(ResolutionOptions, MaxLongEdge));
            set
            {
                if (value >= 0 && value < ResolutionOptions.Length)
                    MaxLongEdge = ResolutionOptions[value];
            }
        }

        public static int FpsIndex
        {
            get => Math.Max(0, Array.IndexOf(FpsOptions, Fps));
            set
            {
                if (value >= 0 && value < FpsOptions.Length)
                    Fps = FpsOptions[value];
            }
        }

        public static int BitrateIndex
        {
            get => Math.Max(0, Array.IndexOf(BitrateKbpsOptions, BitrateKbps));
            set
            {
                if (value >= 0 && value < BitrateKbpsOptions.Length)
                    BitrateKbps = BitrateKbpsOptions[value];
            }
        }

        public static uint EffectiveBitrateBps
        {
            get
            {
                var manual = BitrateKbps;
                if (manual > 0)
                    return manual * 1000u;

                var edge = MaxLongEdge;
                var fps = Fps;
                if (edge <= 480u)
                    return fps <= 15u ? 500_000u : (fps <= 24u ? 750_000u : 900_000u);
                if (edge <= 768u)
                    return fps <= 15u ? 900_000u : (fps <= 24u ? 1_200_000u : 1_400_000u);
                if (edge <= 960u)
                    return fps <= 15u ? 1_200_000u : (fps <= 24u ? 1_600_000u : 1_900_000u);
                if (edge <= 1280u)
                    return fps <= 15u ? 1_600_000u : (fps <= 24u ? 2_200_000u : 2_600_000u);
                return fps <= 15u ? 2_500_000u : (fps <= 24u ? 3_500_000u : 4_200_000u);
            }
        }

        public static string FormatSummary()
        {
            var manual = BitrateKbps;
            return manual > 0
                ? $"{MaxLongEdge}@{Fps}fps, {manual} kbps"
                : $"{MaxLongEdge}@{Fps}fps, Auto ({EffectiveBitrateBps / 1000u} kbps)";
        }

        private static uint SnapOption(uint value, uint[] options, uint fallback)
        {
            if (value == 0)
                return fallback;
            if (Array.IndexOf(options, value) >= 0)
                return value;

            uint best = fallback;
            uint bestDiff = uint.MaxValue;
            foreach (var opt in options)
            {
                var diff = value > opt ? value - opt : opt - value;
                if (diff < bestDiff)
                {
                    bestDiff = diff;
                    best = opt;
                }
            }
            return best;
        }
    }
}
