using System;
using System.Linq;
using DSharpPlus;
using DSharpPlus.Entities;
using Unicord.Universal.Models.Messages;
using Unicord.Universal.Models.User;

namespace Unicord.Universal.Models.Channels
{
    /// <summary>A forum tag on a post row: emoji (unicode in the text, custom as a picture) and name.</summary>
    public sealed class ForumTagChip
    {
        private readonly ulong? _emojiId;
        private Windows.UI.Xaml.Media.Imaging.BitmapImage _image;

        internal ForumTagChip(string text)
        {
            Text = text;
        }

        internal ForumTagChip(DiscordForumTag tag)
        {
            _emojiId = tag.EmojiId;
            Text = _emojiId == null && !string.IsNullOrEmpty(tag.EmojiName) ? tag.EmojiName + " " + tag.Name : tag.Name;
        }

        public string Text { get; }

        public bool HasImage
            => _emojiId != null;

        public Windows.UI.Xaml.Media.ImageSource Image
            => _emojiId is ulong id
                ? _image ??= Unicord.Universal.Services.ImageDiskCache.Create($"https://cdn.discordapp.com/emojis/{id}.png?size=32", 14)
                : null;
    }

    public class ForumThreadViewModel : ChannelPageViewModelBase
    {
        private MessageViewModel firstMessage;
        private UserViewModel creator;

        internal ForumThreadViewModel(DiscordThreadChannel channel, DiscordMessage firstMessage, ViewModelBase parent = null)
            : base(channel, false, parent)
        {
            if (Channel is not DiscordThreadChannel thread)
                throw new InvalidOperationException();

            if (thread.FirstMessage != null)
                this.firstMessage = new MessageViewModel(thread.FirstMessage);
            else if (firstMessage != null)
                this.firstMessage = new MessageViewModel(firstMessage);
            WatchReactions(this.firstMessage);

            // one line of tags: the first three and "+N" for the rest
            var tags = thread.AppliedTags;
            var chips = tags.Take(3).Select(t => new ForumTagChip(t)).ToList();
            if (tags.Count > 3)
                chips.Add(new ForumTagChip("+" + (tags.Count - 3)));
            Tags = chips.ToArray();
            TagsText = string.Join(" · ", tags.Select(t => t.EmojiId == null && !string.IsNullOrEmpty(t.EmojiName) ? t.EmojiName + " " + t.Name : t.Name));


            creator = new UserViewModel(thread.CreatorId, thread.GuildId, this);
        }

        public DiscordThreadChannel Thread
            => (DiscordThreadChannel)Channel;

        public MessageViewModel FirstMessage
        {
            get => firstMessage;
            internal set
            {
                OnPropertySet(ref firstMessage, value);
                WatchReactions(value);
                InvokePropertyChanged(nameof(HasPreview));
                InvokePropertyChanged(nameof(PreviewAuthor));
                InvokePropertyChanged(nameof(PreviewAuthorColor));
                InvokePropertyChanged(nameof(PreviewText));
                InvokePropertyChanged(nameof(TopReaction));
                InvokePropertyChanged(nameof(HasTopReaction));
                InvokePropertyChanged(nameof(ShowDefaultReaction));
                InvokePropertyChanged(nameof(CanAddReaction));
                _previewImage = null;
                InvokePropertyChanged(nameof(ShowAttachment));
                InvokePropertyChanged(nameof(DisplayAttachment));
                InvokePropertyChanged(nameof(PreviewImage));
            }
        }

        public UserViewModel Creator
        {
            get => creator;
            internal set
            {
                OnPropertySet(ref creator, value);
                InvokePropertyChanged(nameof(HasValidCreator));
            }
        }

        public bool HasValidCreator
            => !string.IsNullOrWhiteSpace(Creator.DisplayName);

        // ---- row like the official client

        public ForumTagChip[] Tags { get; }

        public bool HasTags
            => Tags.Length > 0;

        /// <summary>The post's tags as one line of accent text ("Nakige · Horror · Crime").</summary>
        public string TagsText { get; }

        public bool HasPreview
            => FirstMessage?.Message != null;

        public string PreviewAuthor
            => FirstMessage?.Author?.DisplayName is string name ? name + "  " : "";

        /// <summary>
        /// Author colour for ColourBrushConverter (role colours get the same contrast adjustment as in the chat; dark
        /// blue names were unreadable): the role colour, the name style brush, else the normal text colour.
        /// </summary>
        public object PreviewAuthorColor
        {
            get
            {
                var color = FirstMessage?.Author?.NameColor;
                if (color is Windows.UI.Xaml.Media.Brush brush)
                    return brush;
                if (color is DiscordColor c && c.Value != 0)
                    return c;
                return (Windows.UI.Xaml.Media.Brush)Windows.UI.Xaml.Application.Current.Resources["ApplicationForegroundThemeBrush"];
            }
        }

        /// <summary>First message as one line of plain text (markdown marks and line breaks removed).</summary>
        public string PreviewText
        {
            get
            {
                var text = FirstMessage?.Message?.Content;
                if (string.IsNullOrWhiteSpace(text))
                    return FirstMessage?.Message?.Attachments.Count > 0 ? "📎" : "";
                text = System.Text.RegularExpressions.Regex.Replace(text, @"\*\*|__|~~|\|\||`+|^#+\s|^>\s", "", System.Text.RegularExpressions.RegexOptions.Multiline);
                text = System.Text.RegularExpressions.Regex.Replace(text, @"\s+", " ").Trim();
                return text.Length > 200 ? text.Substring(0, 200) : text;
            }
        }

        /// <summary>The reaction with the most votes (the official list shows one).</summary>
        public ReactionViewModel TopReaction
            => FirstMessage?.Reactions?.OrderByDescending(r => r.Count).FirstOrDefault();

        public bool HasTopReaction
            => TopReaction != null;

        public string MessageCountText
            => (Thread.MessageCount ?? 0).ToString();

        /// <summary>Last activity (last message, else the post's creation) as "5 h ago".</summary>
        public string TimeAgo
        {
            get
            {
                var id = Thread.LastMessageId ?? Thread.Id;
                var when = DateTimeOffset.FromUnixTimeMilliseconds((long)(id >> 22) + 1420070400000L);
                var span = DateTimeOffset.UtcNow - when;
                // short, like Metro lists: "now", "5 min", "20 h", "103 d"
                if (span.TotalMinutes < 1)
                    return Unicord.Universal.Services.Loc.T("Forum_AgoNow");
                if (span.TotalHours < 1)
                    return Unicord.Universal.Services.Loc.F("Forum_AgoMinutes", (int)span.TotalMinutes);
                if (span.TotalDays < 1)
                    return Unicord.Universal.Services.Loc.F("Forum_AgoHours", (int)span.TotalHours);
                return Unicord.Universal.Services.Loc.F("Forum_AgoDays", (int)span.TotalDays);
            }
        }

        private MessageViewModel _watched;

        private void WatchReactions(MessageViewModel message)
        {
            if (_watched != null)
            {
                if (_watched.Reactions != null)
                    _watched.Reactions.CollectionChanged -= OnReactionsChanged;
                _watched.PropertyChanged -= OnWatchedPropertyChanged;
            }
            _watched = message;
            if (message != null)
            {
                if (message.Reactions != null)
                    message.Reactions.CollectionChanged += OnReactionsChanged;
                message.PropertyChanged += OnWatchedPropertyChanged;
            }
        }

        private void OnWatchedPropertyChanged(object sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (sender is not MessageViewModel message)
                return;
            if (e.PropertyName == nameof(MessageViewModel.Reactions))
            {
                if (message.Reactions != null)
                {
                    message.Reactions.CollectionChanged -= OnReactionsChanged;
                    message.Reactions.CollectionChanged += OnReactionsChanged;
                }
                OnReactionsChanged(sender, null);
            }
        }

        private void OnReactionsChanged(object sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
        {
            InvokePropertyChanged(nameof(TopReaction));
            InvokePropertyChanged(nameof(HasTopReaction));
            InvokePropertyChanged(nameof(ShowDefaultReaction));
        }

        public bool ShowAttachment
            => PreviewUrl != null;

        private Windows.UI.Xaml.Media.Imaging.BitmapImage _previewImage;

        /// <summary>The post's first picture (or a video's first frame) at card size, not the original.</summary>
        public Windows.UI.Xaml.Media.ImageSource PreviewImage
        {
            get
            {
                var url = PreviewUrl;
                if (url == null)
                    return null;
                return _previewImage ??= Unicord.Universal.Services.ImageDiskCache.Create(url, 64);
            }
        }

        /// <summary>
        /// Media proxy URL of the first picture resized to at most 480 px wide (the proxy scales images and gives the
        /// first frame of videos as an image); spoilers are not previewed.
        /// </summary>
        private string PreviewUrl
        {
            get
            {
                var attachment = DisplayAttachment;
                if (attachment == null || attachment.IsSpoiler || attachment.IsAudio || string.IsNullOrEmpty(attachment.ProxyUrl))
                    return null;
                var width = attachment.NaturalWidth;
                var height = attachment.NaturalHeight;
                if (double.IsNaN(width) || double.IsNaN(height) || width <= 0 || height <= 0)
                    return null;
                // a 72 px square on the card (about 180 physical px): the shorter side at 192 px is enough
                var scale = Math.Min(1.0, 176.0 / Math.Min(width, height));
                var w = Math.Max(1, (int)Math.Round(width * scale));
                var h = Math.Max(1, (int)Math.Round(height * scale));
                var url = attachment.ProxyUrl;
                var format = Unicord.Universal.Utilities.WebPHelpers.ShouldUseWebP ? "webp" : "jpeg";
                return url + (url.Contains("?") ? "&" : "?") + $"width={w}&height={h}&format={format}";
            }
        }

        /// <summary>The add-reaction button: once the first message is known, with Add Reactions in the forum.</summary>
        public bool CanAddReaction
            => FirstMessage?.Message != null
               && (Thread.Parent?.CurrentPermissions.HasPermission(DSharpPlus.Permissions.AddReactions) ?? true);

        public AttachmentViewModel DisplayAttachment
            => FirstMessage?.Attachments?.FirstOrDefault(a => !double.IsNaN(a.NaturalWidth));

        private bool _defaultReactionSent;

        private DefaultReaction ForumDefaultReaction
            => (Thread.Parent as DiscordForumChannel)?.DefaultReaction;

        /// <summary>Unicode default reaction of the forum (custom emoji: <see cref="DefaultReactionImage"/>).</summary>
        public string DefaultReactionText
            => ForumDefaultReaction is DefaultReaction r && r.EmojiId == null ? r.EmojiName : null;

        public string DefaultReactionImage
            => ForumDefaultReaction?.EmojiId is ulong id ? $"https://cdn.discordapp.com/emojis/{id}.png?size=32" : null;

        /// <summary>
        /// The forum's default reaction as a one-tap button, like the official client, while the post has no reaction
        /// with that emoji yet.
        /// </summary>
        public bool ShowDefaultReaction
        {
            get
            {
                var r = ForumDefaultReaction;
                if (r == null || _defaultReactionSent || FirstMessage?.Message == null)
                    return false;
                return !FirstMessage.Message.Reactions.Any(x => r.EmojiId != null
                    ? x.Emoji.Id == r.EmojiId
                    : x.Emoji.Name == r.EmojiName);
            }
        }

        public async void ReactWithDefault()
        {
            try
            {
                var r = ForumDefaultReaction;
                var message = FirstMessage?.Message;
                if (r == null || message == null)
                    return;
                var emoji = r.EmojiId is ulong id
                    ? DiscordEmoji.FromGuildEmote(discord, id)
                    : DiscordEmoji.FromUnicode(r.EmojiName);
                _defaultReactionSent = true;
                InvokePropertyChanged(nameof(ShowDefaultReaction));
                await message.CreateReactionAsync(emoji);
            }
            catch (Exception ex)
            {
                _defaultReactionSent = false;
                InvokePropertyChanged(nameof(ShowDefaultReaction));
                Unicord.Universal.Services.VoiceDiagnostics.Log("Форум: реакция по умолчанию", ex);
            }
        }
    }
}
