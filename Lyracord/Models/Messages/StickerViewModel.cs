using DSharpPlus.Entities;

namespace Unicord.Universal.Models.Messages
{
    public class StickerViewModel : ViewModelBase
    {
        private readonly DiscordMessageSticker sticker;

        public StickerViewModel(DiscordMessageSticker sticker, MessageViewModel parent)
            :base(parent)
        {
            this.sticker = sticker;
        }

        internal ulong Id => sticker?.Id ?? 0;
        public string Name
            => sticker?.Name;
        public string Description
            => sticker.Description;
        public StickerType Type
            => sticker.Type;
        public StickerFormat Format
            => sticker?.FormatType ?? StickerFormat.PNG;
        public string StickerUrl
            => sticker.StickerUrl;
    }
}
