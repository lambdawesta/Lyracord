using System;
using DSharpPlus.Entities;

namespace Unicord.Universal.Models.Messages
{
    public class EmbedImageViewModel : ViewModelBase
    {
        public EmbedImageViewModel(DiscordEmbedImage image, EmbedViewModel parent)
            : base(parent)
        {
            NaturalWidth = image.Width;
            NaturalHeight = image.Height;
            Source = image.ProxyUrl.ToUri();
            Url = image.Url.ToString();
        }

        public EmbedImageViewModel(DiscordEmbedThumbnail image, EmbedViewModel parent)
            : base(parent)
        {
            NaturalWidth = image.Width;
            NaturalHeight = image.Height;
            Source = image.ProxyUrl.ToUri();
            Url = image.Url.ToString();
        }

        public int NaturalWidth { get; }
        public int NaturalHeight { get; }
        public Uri Source { get; }

        /// <summary>The picture for a GIF or video before it plays: scaled down and in a format the phone decodes.</summary>
        public Uri PosterSource
        {
            get
            {
                double width = NaturalWidth, height = NaturalHeight;
                if (width > 0 && height > 0)
                    WamWooWam.Core.Drawing.ScaleProportions(ref width, ref height, 480, 480);
                return Unicord.Universal.Controls.ImageElement.ProxyUri(Source, width, height);
            }
        }
        public string Url { get; }
    }
}
