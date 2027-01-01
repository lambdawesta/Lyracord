using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Input;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using DSharpPlus;
using DSharpPlus.Entities;
using DSharpPlus.EventArgs;
using Unicord.Universal.Commands;
using Unicord.Universal.Commands.Generic;
using Unicord.Universal.Commands.Messages;
using Unicord.Universal.Extensions;
using Unicord.Universal.Models.Channels;
using Unicord.Universal.Models.Messages.Components;
using Unicord.Universal.Models.User;
using Unicord.Universal.Services;
using Windows.ApplicationModel.Resources;
using Windows.UI.Xaml;

namespace Unicord.Universal.Models.Messages
{
    public enum MessageViewModelState
    {
        // not in a channel list
        Default = -1,
        // in a channel list
        Normal,
        Collapsed,
        Editing
    }

    public partial class MessageViewModel : ViewModelBase, ISnowflake
    {
        private static readonly ResourceLoader _strings
            = ResourceLoader.GetForViewIndependentUse("Converters");

        private ChannelViewModel _channelViewModelCache;
        private UserViewModel _userViewModelCache;
        private bool _isSelected;
        private bool _isEditing;
        private bool _isCollapsed;

        private MessageViewModel _referencedMessage;
        private MessageEditViewModel _editViewModel;
        private bool _isFirstUnread;

        private ObservableCollection<EmbedViewModel> _embeds;
        private ObservableCollection<AttachmentViewModel> _attachments;
        private ObservableCollection<StickerViewModel> _stickers;
        private ObservableCollection<ComponentViewModelBase> _components;
        private ObservableCollection<ReactionViewModel> _reactions;

        private ICommand _replyCommand;
        private ICommand _copyMessageCommand;
        private ICommand _copyUrlCommand;
        private ICommand _copyIdCommand;
        private ICommand _pinCommand;
        private ICommand _deleteCommand;
        private ICommand _reactCommand;
        private ICommand _editCommand;
        private ICommand _forwardCommand;
        private ICommand _createThreadCommand;

        public MessageViewModel(DiscordMessage discordMessage, ChannelPageViewModel parent = null, MessageViewModel parentMessage = null)
            : base((ViewModelBase)parentMessage ?? parent)
        {
            Message = discordMessage;
            Parent = parent;

            _channelViewModelCache = parent;

            if (discordMessage.ReferencedMessage != null)
                _referencedMessage = new MessageViewModel(discordMessage.ReferencedMessage, null, this);

            WeakReferenceMessenger.Default.Register<MessageViewModel, MessageUpdateEventArgs>(this, (t, e) => t.OnMessageUpdated(e.Event));

            // we dont wanna do this for replies
            if (parentMessage == null)
            {
                if (Message.ForwardedMessage != null || (Message.Embeds != null && Message.Embeds.Count > 0))
                {
                    var embedModels = GetGroupedEmbeds(Message);
                    if (embedModels.Count > 0)
                    {
                        _embeds = new ObservableCollection<EmbedViewModel>(embedModels);
                        _embeds.CollectionChanged += OnEmbedsCollectionChanged;
                    }
                }

                // a forward shows the original's attachments
                if (Message.ForwardedMessage != null || (Message.Attachments != null && Message.Attachments.Count > 0))
                {
                    var attachments = Message.ForwardedMessage?.Attachments ?? (IEnumerable<DiscordAttachment>)Message.Attachments;
                    if (attachments != null)
                    {
                        List<AttachmentViewModel> list = null;
                        foreach (var a in attachments)
                        {
                            list ??= new List<AttachmentViewModel>();
                            list.Add(new AttachmentViewModel(a, this));
                        }
                        if (list != null)
                        {
                            _attachments = new ObservableCollection<AttachmentViewModel>(list);
                            _attachments.CollectionChanged += OnAttachmentsCollectionChanged;
                        }
                    }
                }

                if (Message.Stickers != null && Message.Stickers.Count > 0)
                {
                    var stickers = new List<StickerViewModel>(Message.Stickers.Count);
                    foreach (var s in Message.Stickers)
                        stickers.Add(new StickerViewModel(s, this));
                    _stickers = new ObservableCollection<StickerViewModel>(stickers);
                }

                if (Message.Components != null && Message.Components.Count > 0)
                {
                    var components = new List<ComponentViewModelBase>(Message.Components.Count);
                    foreach (var c in Message.Components)
                        components.Add(ComponentViewModelFactory(c));
                    _components = new ObservableCollection<ComponentViewModelBase>(components);
                    _components.CollectionChanged += OnComponentsCollectionChanged;
                }

                if (Message.Reactions != null && Message.Reactions.Count > 0)
                {
                    var reactCommand = ReactCommand;
                    var reactions = new List<ReactionViewModel>(Message.Reactions.Count);
                    foreach (var r in Message.Reactions)
                        reactions.Add(new ReactionViewModel(r, reactCommand));
                    _reactions = new ObservableCollection<ReactionViewModel>(reactions);
                    _reactions.CollectionChanged += OnReactionsCollectionChanged;
                }

                if (Message.Poll != null)
                    _poll = new PollViewModel(Message.Poll, this);

                WeakReferenceMessenger.Default.Register<MessageViewModel, MessageReactionAddEventArgs>(this,
                    (t, e) => t.OnReactionAdded(e.Event));
                WeakReferenceMessenger.Default.Register<MessageViewModel, MessageReactionRemoveEventArgs>(this,
                    (t, e) => t.OnReactionRemoved(e.Event));
                WeakReferenceMessenger.Default.Register<MessageViewModel, MessageReactionRemoveEmojiEventArgs>(this,
                    (t, e) => t.OnReactionGroupRemoved(e.Event));
                WeakReferenceMessenger.Default.Register<MessageViewModel, MessageReactionsClearEventArgs>(this,
                    (t, e) => t.OnReactionsCleared(e.Event));
            }
        }

        private List<EmbedViewModel> GetGroupedEmbeds(DiscordMessage message)
        {
            // a forward shows the original's link previews
            IEnumerable<DiscordEmbed> embeds = message.ForwardedMessage?.Embeds ?? (IEnumerable<DiscordEmbed>)message.Embeds;
            if (embeds == null) return [];

            var embedGroups = embeds
                .GroupBy(g => g.Url);

            var embedModels = new List<EmbedViewModel>();
            foreach (var group in embedGroups)
            {
                if (group.Key == null)
                    embedModels.AddRange(group.Select(s => new EmbedViewModel(s, [], this)));
                else
                    embedModels.Add(new EmbedViewModel(group.First(), group.Skip(1).ToArray(), this));
            }

            return embedModels;
        }

        public DiscordMessage Message { get; }

        public ChannelPageViewModel Parent { get; }

        public ulong Id
            => Message.Id;
        public MessageViewModel ReferencedMessage
            => _referencedMessage;

        private Visibility _jumpHighlight = Visibility.Collapsed;
        public Visibility JumpHighlight
        {
            get => _jumpHighlight;
            internal set => OnPropertySet(ref _jumpHighlight, value);
        }

        public Visibility ReplyPreviewVisibility
            => ReferencedMessage != null || Type == MessageType.Reply ? Visibility.Visible : Visibility.Collapsed;

        public string ReplyPreview
        {
            get
            {
                if (ReferencedMessage == null)
                    return Type == MessageType.Reply ? Loc.T("Reading_Original") : "";
                try { return Converters.Static.BubbleReplyText(ReferencedMessage); }
                catch (Exception) { return Loc.T("Reading_Original"); }
            }
        }

        public ChannelViewModel Channel
            => Parent ?? (_channelViewModelCache ??=
                (Message.Channel != null ? new ChannelViewModel(Message.Channel, true, this) : new ChannelViewModel(Message.ChannelId, true, this)));

        public UserViewModel Author
            => _userViewModelCache ??= Message.Author == null
                ? null
                : Parent != null
                    ? Parent.GetOrCreateAuthor(Message.Author, Message.WebhookMessage)
                    : new UserViewModel(Message.Author, Channel.Channel?.GuildId, this);
        public DateTimeOffset Timestamp
            => Message.Timestamp;
        /// <summary>
        /// The text: for a forward, the original's text as a quote under "↪ Forwarded" (like the official client),
        /// since the forward itself carries no text.
        /// </summary>
        public string Content
        {
            get
            {
                var forwarded = Message.ForwardedMessage;
                if (forwarded == null)
                    return Message.Content;
                var label = "*↪ " + Loc.T("Message_Forwarded") + "*";
                if (string.IsNullOrWhiteSpace(forwarded.Content))
                    return label;
                var quoted = string.Join("\n", forwarded.Content.Replace("\r", "").Split('\n').Select(l => "> " + l));
                return label + "\n" + quoted;
            }
        }

        public bool IsForwarded
            => Message.ForwardedMessage != null;

        /// <summary>Opens the chat picker and forwards this message.</summary>
        public ICommand ForwardCommand
            => _forwardCommand ??= new RelayCommand(async () => await Dialogs.ForwardDialog.ShowAsync(Message));

        /// <summary>Creates a new thread branching off this message.</summary>
        public ICommand CreateThreadCommand
            => _createThreadCommand ??= new RelayCommand(async () => await Dialogs.CreateThreadDialog.ShowForMessageAsync(Message));

        public bool CanCreateThread
        {
            get
            {
                if (Message == null || (Message.MessageType != MessageType.Default && Message.MessageType != MessageType.Reply))
                    return false;
                var ch = Message.Channel;
                if (ch == null || ch.Guild == null || (ch.Type != ChannelType.Text && ch.Type != ChannelType.Announcement))
                    return false;
                try
                {
                    var member = ch.Guild.CurrentMember;
                    if (member == null || member.IsOwner)
                        return true;
                    return ch.CurrentPermissions.HasPermission(Permissions.CreatePublicThreads);
                }
                catch (Exception)
                {
                    return false;
                }
            }
        }
        public bool IsEdited
            => Message.IsEdited;
        public bool IsSystemMessage
        {
            get
            {
                var type = Message.MessageType;
                if (type is null or MessageType.Default or MessageType.Reply or
                    MessageType.ApplicationCommand or MessageType.ContextMenuCommand)
                    return false;

                // Newer Discord message types (e.g. type 46 PollResult, 67, forwarded/activity messages)
                // that carry real text, attachments, embeds, or stickers should render as normal bubbles.
                if (type is not (MessageType.RecipientAdd or MessageType.RecipientRemove or MessageType.Call or
                    MessageType.ChannelNameChange or MessageType.ChannelIconChange or MessageType.ChannelPinnedMessage or
                    MessageType.GuildMemberJoin or MessageType.UserPremiumGuildSubscription or
                    MessageType.TierOneUserPremiumGuildSubscription or MessageType.TierTwoUserPremiumGuildSubscription or
                    MessageType.TierThreeUserPremiumGuildSubscription))
                {
                    if (!string.IsNullOrWhiteSpace(Message.Content) ||
                        (Message.Attachments != null && Message.Attachments.Count > 0) ||
                        (Message.Embeds != null && Message.Embeds.Count > 0) ||
                        (Message.Stickers != null && Message.Stickers.Count > 0))
                    {
                        return false;
                    }
                }

                return true;
            }
        }
        public MessageType Type
            => Message.MessageType ?? MessageType.Default;

        public string SystemMessageText => Message.MessageType switch
        {
            MessageType.RecipientAdd => string.Format(_strings.GetString("UserJoinedGroupFormat"), Author.Mention),
            MessageType.RecipientRemove => string.Format(_strings.GetString("UserLeftGroupFormat"), Author.Mention),
            MessageType.Call => string.Format(_strings.GetString("UserStartedCallFormat"), Author.Mention),
            MessageType.ChannelNameChange => string.Format(_strings.GetString("UserChannelNameChangeFormat"), Author.Mention),
            MessageType.ChannelIconChange => string.Format(_strings.GetString("UserChannelIconChangeFormat"), Author.Mention),
            MessageType.ChannelPinnedMessage => string.Format(_strings.GetString("UserMessagePinFormat"), Author.Mention),
            MessageType.GuildMemberJoin => string.Format(WelcomeStrings[(int)(Message.CreationTimestamp.ToUnixTimeMilliseconds() % WelcomeStrings.Length)], Author.Mention),
            MessageType.UserPremiumGuildSubscription => string.Format(_strings.GetString(
                                        string.IsNullOrWhiteSpace(Content) ?
                                        "UserPremiumGuildSubscriptionFormat" :
                                        "UserPremiumMultiGuildSubscriptionFormat"), Author.Mention, Content),
            MessageType.TierOneUserPremiumGuildSubscription => string.Format(_strings.GetString(
                                        string.IsNullOrWhiteSpace(Content) ?
                                        "UserPremiumGuildSubscriptionTierFormat" :
                                        "UserPremiumMultiGuildSubscriptionTierFormat"), Author.Mention, Content, 1),
            MessageType.TierTwoUserPremiumGuildSubscription => string.Format(_strings.GetString(
                                        string.IsNullOrWhiteSpace(Content) ?
                                        "UserPremiumGuildSubscriptionTierFormat" :
                                        "UserPremiumMultiGuildSubscriptionTierFormat"), Author.Mention, Content, 2),
            MessageType.TierThreeUserPremiumGuildSubscription => string.Format(_strings.GetString(
                                        string.IsNullOrWhiteSpace(Content) ?
                                        "UserPremiumGuildSubscriptionTierFormat" :
                                        "UserPremiumMultiGuildSubscriptionTierFormat"), Author.Mention, Content, 3),
            _ => !string.IsNullOrWhiteSpace(Content)
                ? Content
                : Loc.F("Chat_SystemEvent", Author?.DisplayName ?? "", (int)(Message.MessageType ?? 0)),
        };

        public string SystemMessageSymbol => Message.MessageType switch
        {
            MessageType.RecipientAdd => "\xE72A",
            MessageType.RecipientRemove => "\xE72B",
            MessageType.Call => "\xE717",
            MessageType.ChannelNameChange
                or MessageType.ChannelIconChange => "\xE70F",
            MessageType.ChannelPinnedMessage => "\xE840",
            MessageType.GuildMemberJoin => "\xE72A",
            MessageType.UserPremiumGuildSubscription
                or MessageType.TierOneUserPremiumGuildSubscription
                or MessageType.TierTwoUserPremiumGuildSubscription
                or MessageType.TierThreeUserPremiumGuildSubscription => "\xECAD",
            _ => "\xE783",
        };

        public bool IsMention
        {
            get
            {
                // Bound only by the non-Metro message template (Fluent, Performance, Sun Valley). A message read
                // straight from JSON may have no cached channel and no mention lists: it is then simply not a mention
                // (Message.Channel.Guild threw and closed the app on opening any chat in those themes).
                try
                {
                    var message = Message;
                    if (message == null)
                        return false;
                    if (message.MentionEveryone)
                        return true;

                    var currentUserId = DiscordManager.Discord?.CurrentUser?.Id;
                    if (currentUserId != null && message.MentionedUsers != null && message.MentionedUsers.Any(u => u?.Id == currentUserId))
                        return true;

                    var currentMember = message.Channel?.Guild?.CurrentMember;
                    var roleIds = message.MentionedRoleIds;
                    return currentMember?.RoleIds != null && roleIds != null && roleIds.Any(r => currentMember.RoleIds.Contains(r));
                }
                catch (System.Exception ex)
                {
                    VoiceDiagnostics.Log("Сообщение: проверка упоминания", ex);
                    return false;
                }
            }
        }

        public bool IsCollapsed => _isCollapsed;

        internal bool ComputeCollapsed(MessageViewModel previous)
        {
            if (Parent == null || _isFirstUnread || previous == null)
                return false;

            if ((previous.Message.MessageType == MessageType.Default || previous.Message.MessageType == MessageType.Reply)
                && Message.ReferencedMessage == null
                && Message.Author != null
                && previous.Message.Author != null
                && previous.Message.Author.Id == Message.Author.Id)
            {
                var timeSpan = Message.CreationTimestamp - previous.Message.CreationTimestamp;
                if (timeSpan <= TimeSpan.FromMinutes(10))
                    return true;
            }

            return false;
        }

        internal void SetInitialCollapsed(MessageViewModel previous)
        {
            _isCollapsed = ComputeCollapsed(previous);
        }

        internal void UpdateCollapsed(MessageViewModel previous)
        {
            var next = ComputeCollapsed(previous);
            if (_isCollapsed == next)
                return;

            _isCollapsed = next;
            InvokePropertyChanged(nameof(IsCollapsed));
            InvokePropertyChanged(nameof(State));
        }

        /// <summary>True on the first unread message in the channel so the "new messages" divider sits right above it.</summary>
        public bool IsFirstUnread
        {
            get => _isFirstUnread;
            internal set
            {
                if (_isFirstUnread == value)
                    return;
                _isFirstUnread = value;
                if (value)
                {
                    if (_isCollapsed)
                    {
                        _isCollapsed = false;
                        InvokePropertyChanged(nameof(IsCollapsed));
                    }
                }
                else
                {
                    Parent?.RefreshCollapsedFor(this);
                }
                InvokePropertyChanged(nameof(IsFirstUnread));
                InvokePropertyChanged(nameof(FirstUnreadVisibility));
                InvokePropertyChanged(nameof(State));
            }
        }

        public Visibility FirstUnreadVisibility => _isFirstUnread ? Visibility.Visible : Visibility.Collapsed;
        public string UnreadDividerText => Loc.T("Unread_Divider");

        public bool IsSelected { get => _isSelected; set => OnPropertySet(ref _isSelected, value); }

        public bool IsEditing
        {
            get => _isEditing;
            set
            {
                OnPropertySet(ref _isEditing, value, nameof(IsEditing), nameof(State));
                if (_isEditing)
                    EditViewModel = new MessageEditViewModel(this);
            }
        }

        public MessageEditViewModel EditViewModel
        {
            get => _editViewModel;
            set => OnPropertySet(ref _editViewModel, value);
        }

        public MessageViewModelState State
        {
            get
            {
                if (Parent == null)
                    return MessageViewModelState.Default;

                if (IsEditing)
                    return MessageViewModelState.Editing;

                return IsCollapsed ? MessageViewModelState.Collapsed : MessageViewModelState.Normal;
            }
        }

        public ObservableCollection<EmbedViewModel> Embeds => _embeds;
        public ObservableCollection<AttachmentViewModel> Attachments => _attachments;
        public ObservableCollection<StickerViewModel> Stickers => _stickers;
        public ObservableCollection<ComponentViewModelBase> Components => _components;
        public ObservableCollection<ReactionViewModel> Reactions => _reactions;

        public bool HasEmbeds => _embeds?.Count > 0;
        public bool HasAttachments => _attachments?.Count > 0;
        public bool HasStickers => _stickers?.Count > 0;
        public bool HasComponents => _components?.Count > 0;

        private PollViewModel _poll;

        /// <summary>The message's poll, if any.</summary>
        public PollViewModel Poll => _poll;
        public bool HasPoll => _poll != null;
        public bool HasReactions => _reactions?.Count > 0;

        public ICommand ReplyCommand => _replyCommand ??= new ReplyCommand(this);
        public ICommand CopyMessageCommand => _copyMessageCommand ??= new CopyMessageCommand(this);
        public ICommand CopyUrlCommand => _copyUrlCommand ??= new CopyUrlCommand(this);
        public ICommand CopyIdCommand => _copyIdCommand ??= new CopyIdCommand(this);
        public ICommand PinCommand => _pinCommand ??= new PinMessageCommand(this);
        public ICommand DeleteCommand => _deleteCommand ??= new DeleteMessageCommand(this);
        public ICommand ReactCommand => _reactCommand ??= new ReactCommand(this);
        public ICommand EditCommand => _editCommand ??= new RelayCommand(() => this.IsEditing = true);

        private void OnEmbedsCollectionChanged(object sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
            => InvokePropertyChanged(nameof(HasEmbeds));

        private void OnAttachmentsCollectionChanged(object sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
            => InvokePropertyChanged(nameof(HasAttachments));

        private void OnComponentsCollectionChanged(object sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
            => InvokePropertyChanged(nameof(HasComponents));

        private void OnReactionsCollectionChanged(object sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
            => InvokePropertyChanged(nameof(HasReactions));

        private ObservableCollection<EmbedViewModel> EnsureEmbeds()
        {
            if (_embeds != null)
                return _embeds;
            _embeds = new ObservableCollection<EmbedViewModel>();
            _embeds.CollectionChanged += OnEmbedsCollectionChanged;
            InvokePropertyChanged(nameof(Embeds));
            InvokePropertyChanged(nameof(HasEmbeds));
            return _embeds;
        }

        private ObservableCollection<AttachmentViewModel> EnsureAttachments()
        {
            if (_attachments != null)
                return _attachments;
            _attachments = new ObservableCollection<AttachmentViewModel>();
            _attachments.CollectionChanged += OnAttachmentsCollectionChanged;
            InvokePropertyChanged(nameof(Attachments));
            InvokePropertyChanged(nameof(HasAttachments));
            return _attachments;
        }

        private ObservableCollection<ComponentViewModelBase> EnsureComponents()
        {
            if (_components != null)
                return _components;
            _components = new ObservableCollection<ComponentViewModelBase>();
            _components.CollectionChanged += OnComponentsCollectionChanged;
            InvokePropertyChanged(nameof(Components));
            InvokePropertyChanged(nameof(HasComponents));
            return _components;
        }

        private ObservableCollection<ReactionViewModel> EnsureReactions()
        {
            if (_reactions != null)
                return _reactions;
            _reactions = new ObservableCollection<ReactionViewModel>();
            _reactions.CollectionChanged += OnReactionsCollectionChanged;
            InvokePropertyChanged(nameof(Reactions));
            InvokePropertyChanged(nameof(HasReactions));
            return _reactions;
        }

        private Task OnReactionAdded(MessageReactionAddEventArgs e)
        {
            if (e.Message.Id != Message.Id)
                return Task.CompletedTask;

            UpdateReactions();
            return Task.CompletedTask;
        }

        private Task OnReactionRemoved(MessageReactionRemoveEventArgs e)
        {
            if (e.Message.Id != Message.Id)
                return Task.CompletedTask;

            UpdateReactions();
            return Task.CompletedTask;
        }

        private Task OnReactionsCleared(MessageReactionsClearEventArgs e)
        {
            if (e.Message.Id != Message.Id)
                return Task.CompletedTask;

            if (_reactions != null && _reactions.Count > 0)
                syncContext.Post((o) => ((MessageViewModel)o)._reactions?.Clear(), this);
            return Task.CompletedTask;
        }

        private Task OnReactionGroupRemoved(MessageReactionRemoveEmojiEventArgs e)
        {
            if (e.Message.Id != Message.Id)
                return Task.CompletedTask;

            UpdateReactions();
            return Task.CompletedTask;
        }

        private void OnMessageUpdated(MessageUpdateEventArgs e)
        {
            if (e.Message.Id != Message.Id || e.Message.ChannelId != Message.ChannelId)
                return;

            // The page can outlive the gateway cache entry. Compare the old attachment IDs
            // before applying a patch to an independent copy, including same-count replacements.
            var before = ReferenceEquals(Message, e.Message) ? e.MessageBefore : Message;
            var attachmentsChanged = e.HasAttachments && Message.ForwardedMessage == null &&
                (before == null || !before.Attachments.Select(a => a.Id).SequenceEqual(e.Message.Attachments.Select(a => a.Id)));
            e.ApplyTo(Message);

            if (e.HasContent)
                InvokePropertyChanged(nameof(Content));
            if (e.HasEditedTimestamp)
                InvokePropertyChanged(nameof(IsEdited));

            if (attachmentsChanged)
            {
                var files = Message.Attachments;
                syncContext.Post(o =>
                {
                    if (files.Count == 0)
                    {
                        _attachments?.Clear();
                        return;
                    }

                    var att = EnsureAttachments();
                    att.Clear();
                    foreach (var attachment in files)
                        att.Add(new AttachmentViewModel(attachment, this));
                }, null);
            }

            // Bots edit their message after a press, and polls get their final results.
            if (e.HasComponents || e.HasPoll)
            {
                var buttons = Message.Components;
                var poll = Message.Poll;
                syncContext.Post(o =>
                {
                    if (e.HasComponents)
                    {
                        if (buttons == null || buttons.Count == 0)
                        {
                            _components?.Clear();
                        }
                        else
                        {
                            var components = EnsureComponents();
                            components.Clear();
                            foreach (var component in buttons)
                                components.Add(ComponentViewModelFactory(component));
                        }
                    }

                    if (e.HasPoll)
                    {
                        if (_poll == null || poll == null)
                        {
                            _poll = poll == null ? null : new PollViewModel(poll, this);
                            InvokePropertyChanged(nameof(Poll));
                            InvokePropertyChanged(nameof(HasPoll));
                        }
                        else
                        {
                            _poll.Load(poll);
                        }
                    }
                }, null);
            }

            if (!e.HasEmbeds)
                return;

            var groupedEmbeds = GetGroupedEmbeds(Message);
            if (groupedEmbeds.Count > 0 || (_embeds != null && _embeds.Count > 0))
            {
                syncContext.Post(o =>
                {
                    if (groupedEmbeds.Count == 0)
                    {
                        _embeds?.Clear();
                        return;
                    }

                    var embeds = EnsureEmbeds();
                    embeds.Clear();
                    foreach (var model in groupedEmbeds)
                        embeds.Add(model);
                }, null);
            }
        }

        private ComponentViewModelBase ComponentViewModelFactory(DiscordComponent component)
        {
            if (component is DiscordActionRowComponent actionRow)
                return new ActionRowComponentViewModel(actionRow, ComponentViewModelFactory, this);

            if (component is DiscordButtonComponent button)
                return new ButtonComponentViewModel(button, this);

            if (component is DiscordLinkButtonComponent link)
                return new ButtonComponentViewModel(link, this);

            if (component is DiscordSelectComponent select)
                return new SelectComponentViewModel(select, this);

            return new UnknownComponentViewModel(component, this);
        }

        // TODO: would an observable dictionary type be faster here?
        // probably.
        private void UpdateReactions()
        {
            if ((Message.Reactions == null || Message.Reactions.Count == 0) && (_reactions == null || _reactions.Count == 0))
                return;

            syncContext.Post((o) =>
            {
                var reactions = Message.Reactions != null && Message.Reactions.Count > 0
                    ? EnsureReactions()
                    : _reactions;
                if (reactions == null)
                    return;

                if (Message.Reactions != null)
                {
                    foreach (var reaction in Message.Reactions)
                    {
                        ReactionViewModel model;
                        if ((model = reactions.FirstOrDefault(r => r.Equals(reaction))) == null)
                            reactions.Add(new ReactionViewModel(reaction, ReactCommand));
                        else
                            model.Update(reaction);
                    }
                }

                foreach (var model in reactions.ToList())
                {
                    if (Message.Reactions == null || !Message.Reactions.Any(r => model.Emoji == r.Emoji))
                        reactions.Remove(model);
                }
            }, null);
        }
    }
}
