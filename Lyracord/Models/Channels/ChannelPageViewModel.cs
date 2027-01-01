using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using DSharpPlus;
using DSharpPlus.Entities;
using DSharpPlus.EventArgs;
using DSharpPlus.Windows;
using Humanizer;
using Unicord.Universal.Extensions;
using Unicord.Universal.Models.Channels;
using Unicord.Universal.Models.Messages;
using Unicord.Universal.Models.User;
using Unicord.Universal.Services;
using Unicord.Universal.Utilities;
using WamWooWam.Core;
using Windows.ApplicationModel.Resources;
using Windows.Storage.Streams;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Media;

namespace Unicord.Universal.Models
{
    public class ChannelPageViewModel : ChannelPageViewModelBase, IDisposable
    {
        // The UWP Release configuration does not define the ARM preprocessor symbol.
        private static int EffectiveLoadLimit => LiteModeService.IsEnabled ? 10 : SystemPlatform.Mobile ? 15 : 25;

        private readonly DiscordChannel _channel;
        private readonly ConcurrentDictionary<ulong, CancellationTokenSource> _typingCancellation;
        private readonly WindowHandle _windowHandle;
        private readonly ResourceLoader _strings;
        private readonly SemaphoreSlim _loadSemaphore;
        private readonly DispatcherTimer _slowModeTimer;

        private DiscordUser _currentUser;
        private double _slowModeTimeout;
        private DateTimeOffset _typingLastSent;
        private DateTimeOffset _messageLastSent;
        private string _messageText;
        private bool _isTranscoding;
        private ObservableCollection<MessageViewModel> _messages;
        private MessageViewModel _replyTo;
        private bool _replyPing = true;
        private ulong _unreadCutoffId;
        private MessageViewModel _firstUnreadMessage;
        private bool _showUnreadBanner;
        private string _unreadBannerText = "";
        private bool _hasOlderUnread;
        // Each page owns one visible model per window. Invalidate callbacks even on A -> B -> A.
        private volatile bool _visible;
        private volatile int _viewVersion;
        private ulong? _restoreAfter;
        private HashSet<ulong> _deletedDuringFetch;
        private List<DiscordMessage> _liveDuringFetch;
        private Task _refreshTask;
        internal int ViewVersion => _viewVersion;
        internal bool IsVisible => _visible && !IsDisposed && ReferenceEquals(discord, DiscordManager.Discord);
        internal bool IsCurrentView(int version) => IsVisible && version == _viewVersion;
        internal bool KeepForDraft => IsSending || IsTranscoding || ReplyTo != null || FileUploads.Count > 0 || _otherDrafts.Count > 0;

        private readonly Dictionary<ulong, UserViewModel> _authorCache = new Dictionary<ulong, UserViewModel>();
        private bool _seededFromCache;

        internal bool IsViewingHistoricalWindow { get; private set; }

        public ChannelPageViewModel(DiscordChannel channel,
                                    WindowHandle window,
                                    ICommand enterEditMode = null,
                                    ICommand exitEditMode = null)
            : base(channel)
        {
            // voice and stage channels have their own text chat (opened from the call header)
            if (!channel.IsText() && !channel.IsVoice())
                throw new InvalidOperationException("Unable to create a view model for a non-text channel"); // no op this

            _windowHandle = window;
            _strings = ResourceLoader.GetForCurrentView("ChannelPage");
            _loadSemaphore = new SemaphoreSlim(1, 1);
            _typingCancellation = new ConcurrentDictionary<ulong, CancellationTokenSource>();
            _typingLastSent = DateTime.Now - TimeSpan.FromSeconds(10);

            _channel = channel;
            _currentUser = channel.Guild?.CurrentMember ?? discord.CurrentUser;
            _messageText = ChannelDrafts.Get(channel.Id);
            _messages = new ObservableCollection<MessageViewModel>();

            WeakReferenceMessenger.Default.Register<ChannelPageViewModel, TypingStartEventArgs>(this, static (t, v) => t.OnTypingStarted(v.Event));
            WeakReferenceMessenger.Default.Register<ChannelPageViewModel, MessageCreateEventArgs>(this, static (t, v) => t.OnMessageCreated(v.Event));
            WeakReferenceMessenger.Default.Register<ChannelPageViewModel, MessageDeleteEventArgs>(this, static (t, v) => t.OnMessageDeleted(v.Event));
            WeakReferenceMessenger.Default.Register<ChannelPageViewModel, SocketCloseEventArgs>(this, static (t, v) => t.OnGatewayClosed(v.Event));
            WeakReferenceMessenger.Default.Register<ChannelPageViewModel, ResumedEventArgs>(this, static (t, v) => t.OnGatewayRestored(v.Event));
            WeakReferenceMessenger.Default.Register<ChannelPageViewModel, ReadyEventArgs>(this, static (t, v) => t.OnGatewayRestored(v.Event));

            TypingUsers = new ObservableCollection<UserViewModel>();
            FileUploads = new ObservableCollection<FileUploadModel>();
            FileUploads.CollectionChanged += (o, e) =>
            {
                InvokePropertyChanged(nameof(DisplayUploadSize));
                InvokePropertyChanged(nameof(UploadProgressBarValue));
                InvokePropertyChanged(nameof(CanSend));
                InvokePropertyChanged(nameof(UploadInfoForeground));
                InvokePropertyChanged(nameof(CanUpload));
                InvokePropertyChanged(nameof(ShowUploads));
            };

            if (channel.Guild != null)
            {
                Permissions = _channel.PermissionsFor(channel.Guild.CurrentMember);
            }
            else
            {
                Permissions = Permissions.Administrator;
            }

            _slowModeTimer = new DispatcherTimer() { Interval = TimeSpan.FromMilliseconds(250) }; // was 60 times a second during slow mode
            _slowModeTimer.Tick += (o, e) => UpdateSlowMode();

            EnterEditModeCommand = enterEditMode;
            ExitEditModeCommand = exitEditMode;
            ClearReplyCommand = new RelayCommand(() => this.ReplyTo = null);
            SwitchDraftCommand = new RelayCommand(SwitchDraft);
            MassDeleteCommand = new AsyncRelayCommand(async () =>
            {
                var loader = ResourceLoader.GetForCurrentView("ChannelPage");
                if (await UIUtilities.ShowYesNoDialogAsync(loader.GetString("MassDeleteTitle"), loader.GetString("MassDeleteMessage"), "\xE74D"))
                {
                    var items = Messages.Where(m => m.IsSelected)
                                        .ToArray();

                    ExitEditModeCommand?.Execute(null);

                    foreach (var item in items)
                    {
                        await item.Message.DeleteAsync();
                        await Task.Delay(500);
                    }
                }
            });
        }

        public ObservableCollection<MessageViewModel> Messages
        {
            get => _messages;
            set => OnPropertySet(ref _messages, value);
        }

        public string MessageText
        {
            get => _messageText;
            set
            {
                OnPropertySet(ref _messageText, value);
                SaveDraftText();
            }
        }

        public DiscordUser CurrentUser
        {
            get => _currentUser;
            set
            {
                OnPropertySet(ref _currentUser, value);

                if (_channel.Guild != null)
                {
                    Permissions = _channel.PermissionsFor(_currentUser as DiscordMember);
                }
                else
                {
                    Permissions = Permissions.Administrator;
                }

                InvokePropertyChanged(string.Empty);
            }
        }

        public Permissions Permissions { get; set; }

        public ObservableCollection<UserViewModel> TypingUsers { get; set; }

        public ObservableCollection<FileUploadModel> FileUploads { get; set; }

        public MessageViewModel ReplyTo
        {
            get => _replyTo; set
            {
                OnPropertySet(ref _replyTo, value);
                InvokePropertyChanged(nameof(ShowReply));
            }
        }

        public bool ReplyPing { get => _replyPing; set => OnPropertySet(ref _replyPing, value); }

        public bool ShowReply =>
            ReplyTo != null;

        public override string Topic
            => Channel.Topic != null ? Channel.Topic.Replace(new[] { "\r\n", "\r", "\n" }, " ").Truncate(512, "...") : string.Empty;

        /// <summary>
        /// The channel's symbol. (i.e. #, @ etc.)
        /// </summary>
        public string ChannelPrefix =>
            Channel.Guild != null && !Channel.IsThread ? "#"
            : Channel.Type == ChannelType.Private ? "@"
            : string.Empty;


        /// <summary>
        /// The suffix of the channel's display name. (i.e. #6402)
        /// </summary>
        public string ChannelSuffix =>
            string.Empty;

        /// <summary>
        /// The full channel name (i.e. @WamWooWam#6402, #general, etc.)
        /// </summary>
        public string FullChannelName =>
            $"{ChannelPrefix}{DisplayName}{ChannelSuffix}";

        /// <summary>
        /// The current placeholder to display in the message text box
        /// </summary>
        public string ChannelPlaceholder =>
           CanSend || (SlowModeTimeout != 0 && !ImmuneToSlowMode) ?
            string.Format(_strings.GetString("MessageChannelFormat"), ChannelPrefix, DisplayName) :
            _strings.GetString("ChannelReadonlyText");

        public bool CanType => CanSend || (SlowModeTimeout != 0 && !ImmuneToSlowMode);

        /// <summary>
        /// The title for the page displaying the channel
        /// </summary>
        public string TitleText => Channel.Guild != null ? $"{FullChannelName} - {Channel.Guild.Name}" : FullChannelName;


        public bool CanSend
        {
            get
            {
                if (IsSending || (SlowModeTimeout != 0 && !ImmuneToSlowMode))
                {
                    return false;
                }

                if (UploadSize > (ulong)UploadLimit)
                {
                    return false;
                }

                if (Channel.Type == ChannelType.Voice)
                {
                    return false;
                }

                if (Channel is DiscordDmChannel)
                {
                    return true;
                }

                if (_currentUser is DiscordMember member)
                {
                    if (Channel is DiscordThreadChannel thread)
                    {
                        if (thread.ThreadMetadata?.IsLocked == true && !Permissions.HasPermission(Permissions.ManageThreads))
                            return false;
                        return Permissions.HasPermission(Permissions.SendMessagesInThreads) && Permissions.HasPermission(Permissions.AccessChannels);
                    }
                    return Permissions.HasPermission(Permissions.SendMessages) && Permissions.HasPermission(Permissions.AccessChannels);
                }

                return false;
            }
        }

        public bool CanUpload
        {
            get
            {
                if (!CanSend)
                {
                    return false;
                }

                if (Channel is DiscordDmChannel)
                {
                    return true;
                }

                if (_currentUser is DiscordMember member)
                {
                    return Permissions.HasPermission(Permissions.AttachFiles);
                }

                return false;
            }
        }

        public double PerUserRateLimit =>
            (_channel.PerUserRateLimit ?? 0) * 1000;

        public bool ShowSlowModeTimeout =>
            SlowModeTimeout > 0;

        public double SlowModeTimeout { get => _slowModeTimeout; set => OnPropertySet(ref _slowModeTimeout, value); }

        // TODO: "ChannelPageUploadViewModel"
        public int UploadLimit => DiscordManager.Discord.CurrentUser.UploadLimit();

        public ulong UploadSize => (ulong)FileUploads.Sum(u => (double)u.Length);

        public string DisplayUploadSize => Tools.ToFileSizeString(UploadSize);

        public string DisplayUploadLimit => Tools.ToFileSizeString(UploadLimit);

        public double UploadProgressBarValue => Math.Min(UploadSize, (ulong)UploadLimit);

        // TODO: refactor this
        public Brush UploadInfoForeground => !CanSend ? (Brush)Application.Current.Resources["ErrorTextForegroundBrush"] : null;

        public bool ShowUploads => FileUploads.Any() || IsTranscoding;

        public bool HasNitro => DiscordManager.Discord.CurrentUser.HasNitro();

        public bool ShowEditButton
            => Channel.Guild != null && Permissions.HasPermission(Permissions.ManageChannels);

        public bool ShowSlowMode
            => Channel.PerUserRateLimit.HasValue && Channel.PerUserRateLimit != 0;

        public string SlowModeText
            => string.Format(_strings.GetString(ImmuneToSlowMode ? "ImmuneSlowModeFormat" : "SlowModeFormat"), TimeSpan.FromSeconds(Channel.PerUserRateLimit ?? 0).ToNaturalString());

        private bool ImmuneToSlowMode
            => Permissions.HasPermission(Permissions.ManageMessages) && Permissions.HasPermission(Permissions.ManageChannels);

        public bool ShowTypingUsers
            => TypingUsers?.Any() == true;

        public bool ShowTypingContainer =>
            ShowSlowMode || ShowTypingUsers;
        public bool HideTypingContainer =>
            !ShowTypingContainer;

        public DateTimeOffset LastAccessed { get; internal set; }

        public bool IsEditMode { get; set; }

        public bool IsTranscoding
        {
            get => _isTranscoding;
            internal set
            {
                OnPropertySet(ref _isTranscoding, value);
                InvokePropertyChanged(nameof(ShowUploads));
            }
        }

        public ICommand EnterEditModeCommand { get; }
        public ICommand ExitEditModeCommand { get; }
        public ICommand MassDeleteCommand { get; }
        public ICommand ClearReplyCommand { get; }

        public bool IsDisposed { get; internal set; }

        public ulong UnreadCutoffId => _unreadCutoffId;
        public MessageViewModel FirstUnreadMessage => _firstUnreadMessage;
        public bool HasOlderUnread => _hasOlderUnread;

        public bool ShowUnreadBanner
        {
            get => _showUnreadBanner;
            private set => OnPropertySet(ref _showUnreadBanner, value);
        }

        public string UnreadBannerText
        {
            get => _unreadBannerText;
            private set => OnPropertySet(ref _unreadBannerText, value);
        }

        public void CaptureInitialUnreadState()
        {
            // The navigation badge can suppress voice channels. This editor also
            // displays their text history, so use the channel's actual read cursor.
            var state = Channel.ReadState;
            if (state != null && state.LastMessageId > 0 &&
                (state.MentionCount > 0 || Channel.LastMessageId > state.LastMessageId))
            {
                _unreadCutoffId = state.LastMessageId;
            }
            else
            {
                _unreadCutoffId = 0;
                DismissUnreadBanner(clearDivider: true);
            }
        }

        public void RefreshUnreadMarker()
        {
            if (_firstUnreadMessage != null)
            {
                _firstUnreadMessage.IsFirstUnread = false;
                _firstUnreadMessage = null;
            }

            if (_unreadCutoffId == 0)
            {
                _hasOlderUnread = false;
                ShowUnreadBanner = false;
                return;
            }

            MessageViewModel first = null;
            var count = 0;
            foreach (var msg in Messages)
            {
                if (msg.Id > _unreadCutoffId)
                {
                    if (first == null)
                        first = msg;
                    count++;
                }
            }

            if (first != null && count > 0)
            {
                _firstUnreadMessage = first;
                first.IsFirstUnread = true;
                _hasOlderUnread = Messages.Count > 0 && Messages[0].Id > _unreadCutoffId && Messages.Count >= EffectiveLoadLimit;
                UnreadBannerText = _hasOlderUnread ? Loc.F("Unread_BannerMore", count) : Loc.Plural("NewMessages", count);
                ShowUnreadBanner = true;
            }
            else
            {
                _hasOlderUnread = false;
                ShowUnreadBanner = false;
            }
        }

        public void DismissUnreadBanner(bool clearDivider)
        {
            ShowUnreadBanner = false;
            _hasOlderUnread = false;
            if (clearDivider)
            {
                _unreadCutoffId = 0;
                if (_firstUnreadMessage != null)
                {
                    _firstUnreadMessage.IsFirstUnread = false;
                    _firstUnreadMessage = null;
                }
            }
        }

        private void UpdateSlowMode()
        {
            if (!IsVisible)
            {
                _slowModeTimer.Stop();
                return;
            }

            // Derive the remaining delay from the actual send time on each return to the chat.
            SlowModeTimeout = Math.Max(0, PerUserRateLimit - (DateTimeOffset.Now - _messageLastSent).TotalMilliseconds);
            InvokePropertyChanged(nameof(ShowSlowModeTimeout));
            if (SlowModeTimeout == 0)
            {
                InvokePropertyChanged(nameof(CanSend));
                _slowModeTimer.Stop();
            }
            else if (!_slowModeTimer.IsEnabled)
                _slowModeTimer.Start();
        }

        internal void SetVisible(bool visible)
        {
            if (_visible == visible || IsDisposed || (visible && !ReferenceEquals(discord, DiscordManager.Discord)))
                return;

            _visible = visible;
            _viewVersion++;
            WindowingService.Current.SetWindowChannel(_windowHandle, visible ? Id : 0);
            if (visible)
            {
                if (SlowModeTimeout > 0)
                    UpdateSlowMode();
                return;
            }

            _slowModeTimer.Stop();

            _restoreAfter ??= Messages.LastOrDefault()?.Id ?? 0;
            _refreshTask = null;
            _liveDuringFetch = null;
            _deletedDuringFetch = null;
            foreach (var src in _typingCancellation.Values)
                src.Cancel();
            _typingCancellation.Clear();
            if (TypingUsers.Count > 0)
            {
                TypingUsers.Clear();
                NotifyTypingChanged();
            }
        }

        // All history mutations run on this window's UI thread. Only the REST calls run asynchronously.
        public Task<MessageViewModel> JumpToUnreadWindowAsync()
        {
            // A short around-page at the end of the chat can skip the actual
            // first unread. Only use the marker if this window covers the cutoff.
            if (_firstUnreadMessage != null && Messages.Count > 0 && Messages[0].Id <= _unreadCutoffId)
                return Task.FromResult(_firstUnreadMessage);
            return LoadWindowAsync(_unreadCutoffId, unread: true);
        }

        public Task<MessageViewModel> LoadAroundMessageAsync(ulong messageId)
        {
            var existing = Messages.FirstOrDefault(m => m.Id == messageId);
            return existing != null ? Task.FromResult(existing) : LoadWindowAsync(messageId, unread: false);
        }

        private async Task<MessageViewModel> LoadWindowAsync(ulong messageId, bool unread)
        {
            var version = ViewVersion;
            if (messageId == 0 || !IsVisible)
                return null;

            await _loadSemaphore.WaitAsync();
            try
            {
                if (!IsCurrentView(version))
                    return null;
                _deletedDuringFetch = new HashSet<ulong>();
                var fetched = unread ? await Channel.GetMessagesAfterAsync(messageId, 50) : null;
                if (IsCurrentView(version) && (fetched == null || fetched.Count == 0))
                    fetched = await Channel.GetMessagesAroundAsync(messageId, 50);
                if (!IsCurrentView(version) || fetched == null || fetched.Count == 0)
                    return null;

                var seen = new HashSet<ulong>();
                var ordered = fetched.Where(m => m != null && m.ChannelId == Id &&
                        !_deletedDuringFetch.Contains(m.Id) && seen.Add(m.Id)).OrderBy(m => m.Id).ToList();
                // The server can return neighbours around a deleted ID. Do not lose the
                // current viewport unless we actually have the requested message.
                if (ordered.Count == 0 || (unread ? ordered.Last().Id <= messageId : !seen.Contains(messageId)))
                    return null;
                var batch = ordered.Select(m => new MessageViewModel(m, this)).ToList();
                _ = RequestMissingMembersAsync(ordered);
                var latest = Math.Max(Channel.LastMessageId.GetValueOrDefault(), Messages.LastOrDefault()?.Id ?? 0);
                IsViewingHistoricalWindow = ordered.Last().Id < latest;
                _restoreAfter = null;
                _seededFromCache = false;
                ReplaceMessages(batch);
                RefreshUnreadMarker();
                return unread ? _firstUnreadMessage : Messages.FirstOrDefault(m => m.Id == messageId);
            }
            finally
            {
                _deletedDuringFetch = null;
                _loadSemaphore.Release();
            }
        }

        internal async Task<MessageViewModel> JumpToLatestAsync()
        {
            var version = ViewVersion;
            if (IsViewingHistoricalWindow)
                await RefreshHistoryAsync(version, jumpToLatest: true);
            return IsCurrentView(version) ? Messages.LastOrDefault() : null;
        }

        private Task OnMessageCreated(MessageCreateEventArgs e)
        {
            var version = ViewVersion;
            if (!IsVisible || e.Channel?.Id != Id)
                return Task.CompletedTask;

            var message = e.Message;
            syncContext.Post(_ =>
            {
                if (!IsCurrentView(version))
                    return;
                if (message.Author != null && _typingCancellation.TryRemove(message.Author.Id, out var src))
                    src.Cancel();
                _liveDuringFetch?.Add(message);
                if (IsViewingHistoricalWindow)
                    return;
                if (string.IsNullOrWhiteSpace(message.Author?.Username))
                    _ = RequestMissingMembersAsync(new[] { message });
                InsertInOrder(message);
            }, null);
            return Task.CompletedTask;
        }

        private Task OnMessageDeleted(MessageDeleteEventArgs e)
        {
            // Retained pages still need deletions, but only for the matching channel.
            if (!IsDisposed && e.Channel?.Id == Id)
                syncContext.Post(_ =>
                {
                    if (IsDisposed)
                        return;
                    _deletedDuringFetch?.Add(e.Message.Id);
                    RemoveMessage(e.Message);
                }, null);
            return Task.CompletedTask;
        }

        private void OnGatewayClosed(SocketCloseEventArgs e)
        {
            var version = ViewVersion;
            if (IsVisible)
                syncContext.Post(_ =>
                {
                    if (IsCurrentView(version))
                        _restoreAfter ??= Messages.LastOrDefault()?.Id ?? 0;
                }, null);
        }

        private void OnGatewayRestored(object e)
        {
            var version = ViewVersion;
            if (!IsVisible)
                return;

            // Do not block the gateway receive loop on a REST request or a suspended window.
            syncContext.Post(async _ =>
            {
                if (!IsCurrentView(version) || IsViewingHistoricalWindow)
                    return;
                try { await RefreshVisibleAsync(); }
                catch (Exception ex) { VoiceDiagnostics.Log("Чат: обновление истории после подключения", ex); }
            }, null);
        }

        internal async Task<MessageViewModel> LoadMessagesAsync(ulong targetId, bool opening)
        {
            var version = ViewVersion;
            if (opening)
            {
                var channelId = Id;
                var guildId = Channel.Guild?.Id;
                _ = Task.Run(() =>
                {
                    if (guildId.HasValue)
                        App.RoamingSettings.Save($"GuildPreviousChannels::{guildId.Value}", channelId);
                    App.LocalSettings.Save("LastViewedChannel", channelId);
                });
            }

            // A distant saved position needs only an around-page, not one or more tail requests first.
            if (targetId != 0 && (IsViewingHistoricalWindow || !Messages.Any(m => m.Id == targetId)))
            {
                var target = await LoadAroundMessageAsync(targetId);
                if (target != null || !IsCurrentView(version))
                    return target;
                if (IsViewingHistoricalWindow)
                    await JumpToLatestAsync();
                else
                    await RefreshVisibleAsync();
                return null;
            }

            if (IsViewingHistoricalWindow)
                await JumpToLatestAsync();
            else
                await RefreshVisibleAsync();
            if (targetId == 0 || !IsCurrentView(version))
                return null;
            return await LoadAroundMessageAsync(targetId);
        }

        internal Task RefreshVisibleAsync()
        {
            if (!IsVisible || IsViewingHistoricalWindow)
                return Task.CompletedTask;
            if (_refreshTask == null || _refreshTask.IsCompleted)
                _refreshTask = RefreshHistoryAsync(ViewVersion);
            return _refreshTask;
        }

        private async Task RefreshHistoryAsync(int version, bool jumpToLatest = false)
        {
            await _loadSemaphore.WaitAsync();
            try
            {
                if (!IsCurrentView(version) || (IsViewingHistoricalWindow && !jumpToLatest))
                    return;

                IsLoading = true;
                var limit = EffectiveLoadLimit;
                var anchor = jumpToLatest || _seededFromCache ? 0UL : _restoreAfter ?? Messages.LastOrDefault()?.Id ?? 0;
                _liveDuringFetch = new List<DiscordMessage>();
                _deletedDuringFetch = new HashSet<ulong>();

                // A tail page also finds holes before replayed live events. Bridge one more page
                // at most. If the gap is larger, keep a continuous tail and page older messages on demand.
                var latest = (await Channel.GetMessagesAsync(limit)).ToList();
                if (!IsCurrentView(version))
                    return;
                if (anchor > 0 && latest.Count >= limit && latest.Min(m => m.Id) > anchor)
                {
                    var before = latest.Min(m => m.Id);
                    var older = await Channel.GetMessagesBeforeAsync(before, limit);
                    if (!IsCurrentView(version))
                        return;
                    latest.AddRange(older);
                }

                var first = latest.Count == 0 ? 0UL : latest.Min(m => m.Id);
                if (anchor > 0 && latest.Count > 0 && first > anchor)
                {
                    // A replayed event can precede RESUMED and still be newer than the REST snapshot.
                    var last = latest.Max(m => m.Id);
                    latest.AddRange(Messages.Where(m => m.Id > last).Select(m => m.Message));
                }
                var seen = new HashSet<ulong>();
                var ordered = latest.Concat(_liveDuringFetch)
                    .Where(m => !_deletedDuringFetch.Contains(m.Id) && seen.Add(m.Id))
                    .OrderBy(m => m.Id).ToList();

                if (anchor != 0 && first != 0 && first <= anchor && Messages.Count > 0)
                {
                    var existing = new HashSet<ulong>(Messages.Select(m => m.Id));
                    var missing = ordered.Where(m => m.Id >= Messages[0].Id && !existing.Contains(m.Id)).ToList();
                    if (missing.Count > 0)
                    {
                        _ = RequestMissingMembersAsync(missing);
                        foreach (var message in missing)
                            InsertInOrder(message);
                    }
                }
                else if (!IsSameMessageList(Messages, ordered))
                {
                    _ = RequestMissingMembersAsync(ordered);
                    ReplaceMessages(ordered.Select(m => new MessageViewModel(m, this)).ToList());
                }

                _seededFromCache = false;
                _restoreAfter = null;
                IsViewingHistoricalWindow = false;
                if (_unreadCutoffId != 0 && ShowUnreadBanner)
                    RefreshUnreadMarker();
            }
            finally
            {
                _liveDuringFetch = null;
                _deletedDuringFetch = null;
                IsLoading = false;
                _loadSemaphore.Release();
            }
        }

        internal UserViewModel GetOrCreateAuthor(DiscordUser author, bool isWebhook = false)
        {
            if (author == null)
                return null;

            var guildId = Channel.Guild?.Id;
            if (isWebhook || (author.IsBot && (string.IsNullOrEmpty(author.Discriminator) || author.Discriminator == "0000" || author.Discriminator == "0")))
                return new UserViewModel(author, guildId, this);

            lock (_authorCache)
            {
                if (_authorCache.TryGetValue(author.Id, out var existing))
                    return existing;

                var created = new UserViewModel(author, guildId, this);
                _authorCache[author.Id] = created;
                return created;
            }
        }

        private static void ApplyInitialCollapsed(IList<MessageViewModel> batch)
        {
            for (var i = 0; i < batch.Count; i++)
                batch[i].SetInitialCollapsed(i > 0 ? batch[i - 1] : null);
        }

        internal void RefreshCollapsedFor(MessageViewModel message)
        {
            if (message == null || Messages == null)
                return;

            var index = Messages.IndexOf(message);
            if (index < 0)
                return;

            var previous = index > 0 ? Messages[index - 1] : null;
            message.UpdateCollapsed(previous);
        }

        internal bool TrySeedFromCache()
        {
            if (Messages.Count > 0 || discord is not DiscordClient client)
                return false;

            var cached = client.GetCachedChannelMessages(Channel.Id, EffectiveLoadLimit);
            if (cached == null || cached.Count == 0)
                return false;

            _ = RequestMissingMembersAsync(cached);

            var batch = new List<MessageViewModel>(cached.Count);
            foreach (var mess in cached)
                batch.Add(new MessageViewModel(mess, this));

            ApplyInitialCollapsed(batch);
            IsViewingHistoricalWindow = false;
            _seededFromCache = true;
            UnsafeOnPropertySet(ref _messages, new ObservableCollection<MessageViewModel>(batch), nameof(Messages));
            return true;
        }

        private void ReplaceMessages(List<MessageViewModel> batch)
        {
            ApplyInitialCollapsed(batch);
            UnsafeOnPropertySet(ref _messages, new ObservableCollection<MessageViewModel>(batch), nameof(Messages));
        }

        private static bool IsSameMessageList(IList<MessageViewModel> current, IList<DiscordMessage> incoming)
        {
            if (current == null || incoming == null || current.Count != incoming.Count)
                return false;

            for (var i = 0; i < incoming.Count; i++)
            {
                var cur = current[i].Message;
                var next = incoming[i];
                if (cur.Id != next.Id
                    || cur.EditedTimestamp != next.EditedTimestamp
                    || !string.Equals(cur.Content, next.Content, StringComparison.Ordinal)
                    || (cur.Reactions?.Count ?? 0) != (next.Reactions?.Count ?? 0)
                    || (cur.Embeds?.Count ?? 0) != (next.Embeds?.Count ?? 0)
                    || (cur.Attachments?.Count ?? 0) != (next.Attachments?.Count ?? 0))
                    return false;
            }

            return true;
        }

        private async Task RequestMissingMembersAsync(IEnumerable<DiscordMessage> messages)
        {
            if (!IsVisible || Channel.Guild == null)
                return;
            var users = messages.Select(m => m.Author)
                                .Where(u => u != null && (string.IsNullOrWhiteSpace(u.Username) || u is not DiscordMember member || member.IsLocal))
                                .Concat(messages.SelectMany(m => m.MentionedUsers ?? Array.Empty<DiscordUser>()))
                                .Where(u => u != null)
                                .Select(u => u.Id).Distinct().ToList();
            if (users.Count > 0)
                await Channel.Guild.RequestUserPresencesAsync(users);
        }

        // A saved position, reply or unread divider can be many pages from the
        // live end. Let the reader continue in either direction without skipping a gap.
        internal async Task LoadAdjacentMessagesAsync(bool newer)
        {
            var version = ViewVersion;
            if (!IsVisible || (newer && !IsViewingHistoricalWindow) || !_loadSemaphore.Wait(0))
                return;
            try
            {
                var anchor = newer ? Messages.LastOrDefault() : Messages.FirstOrDefault();
                if (anchor == null)
                    return;
                _deletedDuringFetch = new HashSet<ulong>();
                var fetched = newer
                    ? await Channel.GetMessagesAfterAsync(anchor.Id, EffectiveLoadLimit)
                    : await Channel.GetMessagesBeforeAsync(anchor.Id, EffectiveLoadLimit);
                if (!IsCurrentView(version) || fetched == null || fetched.Count == 0)
                    return;
                var page = fetched.Where(m => m != null && m.ChannelId == Id &&
                        (newer ? m.Id > anchor.Id : m.Id < anchor.Id) && !_deletedDuringFetch.Contains(m.Id))
                    .OrderBy(m => m.Id).ToList();
                if (page.Count == 0)
                    return;
                _ = RequestMissingMembersAsync(page);
                foreach (var item in page)
                    InsertInOrder(item);
                if (newer)
                    IsViewingHistoricalWindow = Messages.Last().Id < Channel.LastMessageId.GetValueOrDefault();
                if (_unreadCutoffId > 0)
                    RefreshUnreadMarker();
            }
            finally
            {
                _deletedDuringFetch = null;
                _loadSemaphore.Release();
            }
        }

        public string ProcessMessageText(string input)
        {
            // step 1: normalise whitespace
            var output = input.Replace('\r', '\n');
            var index = 0;

            while ((index = output.IndexOf('@', index)) != -1)
            {
                var index2 = -1;
                if ((index2 = output.IndexOf('#', index)) != -1)
                {
                    // process a user (definitely)

                    var username = output.Substring(index, index2 - index);
                    var discriminator = output.Substring(index2, 4);


                }

                // process a user *or* role
            }

            // TODO: emoji, channels

            return output;
        }

        // Keep the submitted content separate from whatever is being typed during the request.
        private sealed class Draft
        {
            public string Text;
            public MessageViewModel Reply;
            public bool Ping;
            public FileUploadModel[] Files;
        }

        private readonly Queue<Draft> _otherDrafts = new Queue<Draft>();
        private Draft _sending;
        public bool IsSending => _sending != null;
        public bool CanSwitchDraft => !IsSending && _otherDrafts.Count > 0;
        public ICommand SwitchDraftCommand { get; }

        private bool HasDraft => !string.IsNullOrEmpty(MessageText) || ReplyTo != null || FileUploads.Count > 0;

        private Draft CaptureDraft() => new Draft
        {
            Text = MessageText ?? "",
            Reply = ReplyTo,
            Ping = ReplyPing,
            Files = FileUploads.ToArray()
        };

        private void SetDraft(Draft draft)
        {
            ReplyTo = draft?.Reply;
            ReplyPing = draft?.Ping ?? true;
            FileUploads.Clear();
            if (draft != null)
                foreach (var file in draft.Files)
                    FileUploads.Add(file);
            MessageText = draft?.Text ?? "";
            InvokePropertyChanged(nameof(CanSwitchDraft));
        }

        private void SwitchDraft()
        {
            if (!CanSwitchDraft || IsDisposed)
                return;
            if (HasDraft)
                _otherDrafts.Enqueue(CaptureDraft());
            SetDraft(_otherDrafts.Dequeue());
            ChannelDrafts.Flush();
        }

        private void SaveDraftText()
        {
            if (IsDisposed || !ReferenceEquals(discord, DiscordManager.Discord))
                return;
            // Keep a recoverable text draft on disk until Discord confirms the send.
            var text = MessageText;
            if (string.IsNullOrWhiteSpace(text))
                text = _sending?.Text ?? _otherDrafts.FirstOrDefault()?.Text;
            ChannelDrafts.Set(Channel.Id, text, backup: string.IsNullOrWhiteSpace(MessageText));
        }

        // A cached page can outlive a deletion/undo in Activity. Never restore a pending
        // send into the editor or clear a cached attachment when synchronising plain text.
        internal void RefreshStoredText()
        {
            if (IsDisposed || IsSending || !ReferenceEquals(discord, DiscordManager.Discord) ||
                (_otherDrafts.Count > 0 && string.IsNullOrWhiteSpace(_messageText)))
                return;
            var saved = ChannelDrafts.Get(Channel.Id, _messageText);
            if (_messageText != saved)
                OnPropertySet(ref _messageText, saved, nameof(MessageText));
        }

        private void NotifySendingChanged()
        {
            InvokePropertyChanged(nameof(IsSending));
            InvokePropertyChanged(nameof(CanSend));
            InvokePropertyChanged(nameof(CanSwitchDraft));
        }

        private async Task UploadAsync(Draft draft, string text, IEnumerable<IMention> mentions)
        {
            var streams = new Dictionary<string, IInputStream>(StringComparer.OrdinalIgnoreCase);
            IsUploading = true;
            IsUploadIndeterminate = true;
            UploadProgress = 0;
            try
            {
                foreach (var file in draft.Files)
                {
                    var original = (file.Spoiler ? "SPOILER_" : "") + file.FileName;
                    var name = original;
                    for (int i = 2; streams.ContainsKey(name); i++)
                        name = System.IO.Path.GetFileNameWithoutExtension(original) + $" ({i})" + System.IO.Path.GetExtension(original);
                    streams.Add(name, await file.GetStreamAsync() ?? throw new InvalidOperationException("Missing upload stream"));
                }

                var progress = new Progress<double?>(value =>
                {
                    if (_sending != draft || IsDisposed)
                        return;
                    IsUploadIndeterminate = !value.HasValue;
                    if (value.HasValue)
                        UploadProgress = value.Value;
                });
                if (!ReferenceEquals(discord, DiscordManager.Discord))
                    throw new OperationCanceledException();
                await Channel.SendFilesWithProgressAsync(Tools.HttpClient, text, mentions, draft.Reply?.Message, streams, progress);
            }
            finally
            {
                foreach (var stream in streams.Values)
                    stream.Dispose();
                IsUploading = false;
            }
        }

        public async Task SendMessageAsync()
        {
            if (IsDisposed || !CanSend || IsTranscoding || !ReferenceEquals(discord, DiscordManager.Discord)
                || (string.IsNullOrWhiteSpace(MessageText) && FileUploads.Count == 0))
                return;

            var draft = _sending = CaptureDraft();
            SetDraft(null);
            NotifySendingChanged();
            ChannelDrafts.Flush();
            var sent = false;
            try
            {
                var text = draft.Text.Replace("\r\n", "\n").Replace('\r', '\n');
                var mentions = new List<IMention> { UserMention.All, RoleMention.All, EveryoneMention.All };
                if (draft.Ping && draft.Reply != null)
                    mentions.Add(RepliedUserMention.All);

                if (draft.Files.Length > 0)
                    await UploadAsync(draft, text, mentions);
                else
                    await Channel.SendMessageAsync(new DiscordMessageBuilder()
                        .WithContent(text)
                        .WithReply(draft.Reply?.Id)
                        .WithAllowedMentions(mentions));
                sent = true;
            }
            finally
            {
                _sending = null;
                if (!IsDisposed && ReferenceEquals(discord, DiscordManager.Discord))
                {
                    if (!sent)
                        _otherDrafts.Enqueue(draft);
                    if (!HasDraft && _otherDrafts.Count > 0)
                        SetDraft(_otherDrafts.Dequeue());
                    SaveDraftText();
                    ChannelDrafts.Flush();
                    NotifySendingChanged();
                }
            }

            if (!IsDisposed && !ImmuneToSlowMode)
            {
                _messageLastSent = DateTimeOffset.Now;
                SlowModeTimeout = PerUserRateLimit;
                InvokePropertyChanged(nameof(CanSend));
                if (IsVisible && SlowModeTimeout > 0)
                    UpdateSlowMode();
            }

            // Cleanup errors must never turn a confirmed send into a retry.
            foreach (var file in draft.Files)
            {
                try
                {
                    if (file.IsTemporary && file.StorageFile != null)
                        await file.StorageFile.DeleteAsync();
                }
                catch (Exception ex) { VoiceDiagnostics.Log("Вложение: удаление временной копии", ex); }
                finally { file.Dispose(); }
            }
        }

        private void ClearSentReply(MessageViewModel reply, bool ping)
        {
            if (ReplyTo == reply && ReplyPing == ping)
            {
                ReplyTo = null;
                ReplyPing = true;
            }
        }

        internal async Task SendGifAsync(DiscordGifItem gif)
        {
            if (gif == null || string.IsNullOrWhiteSpace(gif.SendUrl) || Channel.Type == ChannelType.Voice || !CanSend)
                return;

            var replyTo = ReplyTo;
            var replyPing = ReplyPing;
            var mentions = new List<IMention> { UserMention.All, RoleMention.All, EveryoneMention.All };
            if (replyPing && replyTo != null)
                mentions.Add(RepliedUserMention.All);

            await Channel.SendMessageAsync(new DiscordMessageBuilder()
                .WithContent(gif.SendUrl)
                .WithReply(replyTo?.Id)
                .WithAllowedMentions(mentions));
            ClearSentReply(replyTo, replyPing);

            if (!ImmuneToSlowMode)
            {
                _messageLastSent = DateTimeOffset.Now;
                SlowModeTimeout = PerUserRateLimit;
                InvokePropertyChanged(nameof(CanSend));
                if (IsVisible && SlowModeTimeout > 0)
                    syncContext.Post(_ => UpdateSlowMode(), null);
            }
        }

        internal async Task SendStickerAsync(DiscordMessageSticker sticker)
        {
            if (sticker == null || Channel.Type == ChannelType.Voice || !CanSend)
                return;

            var replyTo = ReplyTo;
            var replyPing = ReplyPing;
            var mentions = new List<IMention> { UserMention.All, RoleMention.All, EveryoneMention.All };
            if (replyPing && replyTo != null)
                mentions.Add(RepliedUserMention.All);

            var builder = new DiscordMessageBuilder { Sticker = sticker }
                .WithAllowedMentions(mentions);
            if (replyTo != null)
                builder.WithReply(replyTo.Id);

            await Channel.SendMessageAsync(builder);
            ClearSentReply(replyTo, replyPing);

            if (!ImmuneToSlowMode)
            {
                _messageLastSent = DateTimeOffset.Now;
                SlowModeTimeout = PerUserRateLimit;
                InvokePropertyChanged(nameof(CanSend));
                if (IsVisible && SlowModeTimeout > 0)
                    syncContext.Post(_ => UpdateSlowMode(), null);
            }
        }

        // Called after the page stops displaying this model. An in-flight load has already
        // been invalidated by SetVisible(false), so switching chats never waits for the network.
        internal void TrimHiddenHistory()
        {
            if (IsVisible || IsDisposed)
                return;

            var limit = IsViewingHistoricalWindow ? 50 : EffectiveLoadLimit;
            if (Messages.Count > limit)
            {
                var trimmed = new ObservableCollection<MessageViewModel>(Messages.TakeLast(limit));
                trimmed[0].UpdateCollapsed(null);
                Messages = trimmed;
                if (_firstUnreadMessage != null && !trimmed.Contains(_firstUnreadMessage))
                    _firstUnreadMessage = null;
            }

            var retained = new HashSet<ulong>(Messages.Select(m => m.Message.Author?.Id ?? 0));
            lock (_authorCache)
            {
                foreach (var id in _authorCache.Keys.Where(id => !retained.Contains(id)).ToArray())
                    _authorCache.Remove(id);
            }
        }

        #region Typing

        public async Task TriggerTypingAsync()
        {
            if ((DateTimeOffset.Now - _typingLastSent).Seconds > 10)
            {
                _typingLastSent = DateTimeOffset.Now;

                try
                {
                    await Channel.TriggerTypingAsync().ConfigureAwait(false);
                }
                catch { }
            }
        }

        private Task OnTypingStarted(TypingStartEventArgs e)
        {
            var version = ViewVersion;
            if (!IsVisible || e.Channel?.Id != Id || e.User == null || e.User.Id == CurrentUser?.Id)
                return Task.CompletedTask;

            syncContext.Post(_ =>
            {
                if (!IsCurrentView(version))
                    return;

                var id = e.User.Id;
                if (_typingCancellation.TryRemove(id, out var old))
                    old.Cancel();
                else
                {
                    TypingUsers.Add(new UserViewModel(e.User, Channel.GuildId, this));
                    NotifyTypingChanged();
                }

                var source = new CancellationTokenSource(10_000);
                _typingCancellation[id] = source;
                source.Token.Register(() => syncContext.Post(state =>
                {
                    source.Dispose();
                    if (!IsCurrentView(version))
                        return;
                    if (_typingCancellation.TryGetValue(id, out var current))
                    {
                        if (current != source)
                            return;
                        _typingCancellation.TryRemove(id, out var ignored);
                    }
                    var user = TypingUsers.FirstOrDefault(u => u.Id == id);
                    if (user != null)
                    {
                        TypingUsers.Remove(user);
                        NotifyTypingChanged();
                    }
                }, null));
            }, null);
            return Task.CompletedTask;
        }

        private void NotifyTypingChanged()
        {
            InvokePropertyChanged(nameof(ShowTypingUsers));
            InvokePropertyChanged(nameof(ShowTypingContainer));
            InvokePropertyChanged(nameof(HideTypingContainer));
        }

        #endregion

        private void InsertInOrder(DiscordMessage message)
        {
            // Live, replayed and paged messages may overlap or arrive out of order.
            int low = 0, high = Messages.Count;
            while (low < high)
            {
                int middle = low + (high - low) / 2;
                if (Messages[middle].Id < message.Id)
                    low = middle + 1;
                else
                    high = middle;
            }
            if (low == Messages.Count || Messages[low].Id != message.Id)
                InsertMessage(low, message);
        }

        private void InsertMessage(int index, DiscordMessage message)
        {
            var prev = index > 0 && index - 1 < Messages.Count ? Messages[index - 1] : null;
            var vm = new MessageViewModel(message, this);
            vm.SetInitialCollapsed(prev);
            Messages.Insert(index, vm);

            if (index + 1 < Messages.Count)
                Messages[index + 1].UpdateCollapsed(vm);
        }

        private void RemoveMessage(DiscordMessage message)
        {
            var index = -1;
            for (var i = 0; i < Messages.Count; i++)
            {
                if (Messages[i].Id == message.Id)
                {
                    index = i;
                    break;
                }
            }
            if (index < 0)
                return;

            Messages.RemoveAt(index);
            if (index < Messages.Count)
            {
                var newPrev = index > 0 ? Messages[index - 1] : null;
                Messages[index].UpdateCollapsed(newPrev);
            }
        }

        public virtual void Dispose()
        {
            if (IsDisposed)
                return;
            SetVisible(false);
            IsDisposed = true;
            WeakReferenceMessenger.Default.UnregisterAll(this);
            _slowModeTimer.Stop();
            foreach (var draft in _otherDrafts)
                foreach (var file in draft.Files)
                    file.Dispose();
            _otherDrafts.Clear();

            Messages.Clear();
            lock (_authorCache)
            {
                foreach (var user in _authorCache.Values)
                    WeakReferenceMessenger.Default.UnregisterAll(user);
                _authorCache.Clear();
            }

            foreach (var item in FileUploads)
            {
                item.Dispose();
            }
        }
    }
}
