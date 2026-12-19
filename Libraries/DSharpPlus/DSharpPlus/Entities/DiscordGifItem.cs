using Newtonsoft.Json;

namespace DSharpPlus.Entities
{
    public sealed class DiscordGifItem
    {
        [JsonProperty("id", NullValueHandling = NullValueHandling.Ignore)]
        public string Id { get; set; }

        [JsonProperty("title", NullValueHandling = NullValueHandling.Ignore)]
        public string Title { get; set; }

        [JsonProperty("url", NullValueHandling = NullValueHandling.Ignore)]
        public string Url { get; set; }

        [JsonProperty("preview", NullValueHandling = NullValueHandling.Ignore)]
        public string PreviewUrl { get; set; }

        [JsonProperty("gif_src", NullValueHandling = NullValueHandling.Ignore)]
        public string GifSrc { get; set; }

        [JsonProperty("width", NullValueHandling = NullValueHandling.Ignore)]
        public int Width { get; set; }

        [JsonProperty("height", NullValueHandling = NullValueHandling.Ignore)]
        public int Height { get; set; }

        [JsonIgnore]
        public string SendUrl => !string.IsNullOrWhiteSpace(this.Url)
            ? this.Url
            : (!string.IsNullOrWhiteSpace(this.GifSrc) ? this.GifSrc : this.PreviewUrl);
    }
}
