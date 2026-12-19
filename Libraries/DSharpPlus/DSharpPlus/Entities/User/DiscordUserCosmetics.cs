using System.Collections.Generic;
using Newtonsoft.Json;

namespace DSharpPlus.Entities
{
    /// <summary>Avatar decoration (user "avatar_decoration_data").</summary>
    public sealed class DiscordAvatarDecoration
    {
        [JsonProperty("asset", NullValueHandling = NullValueHandling.Ignore)]
        public string Asset { get; internal set; }

        [JsonProperty("sku_id", NullValueHandling = NullValueHandling.Ignore)]
        public ulong? SkuId { get; internal set; }

        /// <summary>
        /// Static image of the decoration (first frame of animated ones: passthrough=false), so lists do not animate.
        /// </summary>
        public string GetStaticUrl(int size = 96)
            => string.IsNullOrEmpty(this.Asset)
                ? null
                : $"https://cdn.discordapp.com/avatar-decoration-presets/{this.Asset}.png?size={size}&passthrough=false";
    }

    /// <summary>Display name style (user "display_name_styles"): font, effect and colours of the name.</summary>
    public sealed class DiscordDisplayNameStyles
    {
        [JsonProperty("font_id", NullValueHandling = NullValueHandling.Ignore)]
        public int? FontId { get; internal set; }

        [JsonProperty("effect_id", NullValueHandling = NullValueHandling.Ignore)]
        public int? EffectId { get; internal set; }

        /// <summary>RGB colours (0xRRGGBB); two or more make a gradient.</summary>
        [JsonProperty("colors", NullValueHandling = NullValueHandling.Ignore)]
        public List<int> Colors { get; internal set; }
    }
}
