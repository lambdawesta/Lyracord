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
    /// <summary>
    /// Unsent message text per channel, kept for each signed-in account in its own file
    /// (LocalSettings could not hold more than 8 KB, so bigger drafts were lost). Removed on sign-out.
    /// </summary>
    internal static class ChannelDrafts
    {
        private const string LegacySettingsKey = "ChannelDrafts_v1";
        private const int MaxEntries = 40;
        private const int MaxDraftLength = 4000;

        private static readonly object _sync = new object();
        private static Dictionary<ulong, string> _drafts;
        private static ulong _loadedFor;
        private static bool _dirty;

        private static string FileOf(ulong accountId) => $"drafts_{accountId}.json";

        private static ulong CurrentAccount()
        {
            try { return DiscordManager.Discord?.CurrentUser?.Id ?? AccountManager.ActiveAccountId; }
            catch { return 0; }
        }

        private static void EnsureLoadedLocked()
        {
            var account = CurrentAccount();
            if (_drafts != null && _loadedFor == account)
                return;

            // another account is signed in now: keep what the previous one typed in its own file
            FlushLocked();

            _drafts = new Dictionary<ulong, string>();
            _loadedFor = account;
            _dirty = false;
            if (account == 0)
                return;

            try
            {
                var raw = JsonFileStore.ReadWithLegacySetting(FileOf(account), LegacySettingsKey);
                if (!string.IsNullOrWhiteSpace(raw))
                {
                    var parsed = Newtonsoft.Json.JsonConvert.DeserializeObject<Dictionary<ulong, string>>(raw);
                    if (parsed != null)
                    {
                        foreach (var kv in parsed)
                        {
                            if (kv.Key != 0 && !string.IsNullOrWhiteSpace(kv.Value))
                                _drafts[kv.Key] = kv.Value.Length > MaxDraftLength ? kv.Value.Substring(0, MaxDraftLength) : kv.Value;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log("Черновики: чтение", ex);
            }
        }

        public static string Get(ulong channelId)
        {
            lock (_sync)
            {
                EnsureLoadedLocked();
                return _drafts.TryGetValue(channelId, out var text) ? text : "";
            }
        }

        public static void Set(ulong channelId, string text)
        {
            lock (_sync)
            {
                EnsureLoadedLocked();
                if (_loadedFor == 0)
                    return;

                if (string.IsNullOrWhiteSpace(text))
                {
                    if (_drafts.Remove(channelId))
                        _dirty = true;
                    return;
                }

                var trimmed = text.Length > MaxDraftLength ? text.Substring(0, MaxDraftLength) : text;
                if (_drafts.TryGetValue(channelId, out var existing) && string.Equals(existing, trimmed, StringComparison.Ordinal))
                    return;

                // at most MaxEntries channels keep a draft
                _drafts.Remove(channelId);
                if (_drafts.Count >= MaxEntries)
                    _drafts.Remove(_drafts.Keys.First());

                _drafts[channelId] = trimmed;
                _dirty = true;
            }
        }

        public static void Flush()
        {
            lock (_sync)
                FlushLocked();
        }

        private static void FlushLocked()
        {
            if (_drafts == null || !_dirty || _loadedFor == 0)
                return;

            try
            {
                var json = _drafts.Count > 0 ? Newtonsoft.Json.JsonConvert.SerializeObject(_drafts) : "";
                if (JsonFileStore.Write(FileOf(_loadedFor), json))
                    _dirty = false;
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log("Черновики: запись", ex);
            }
        }

        /// <summary>Sign-out: the account's drafts go with it.</summary>
        public static void DeleteForAccount(ulong accountId)
        {
            if (accountId == 0)
                return;

            lock (_sync)
            {
                if (_loadedFor == accountId)
                {
                    _drafts = null;
                    _loadedFor = 0;
                    _dirty = false;
                }
                JsonFileStore.Delete(FileOf(accountId));
            }
        }
    }

    public class ChannelPageViewModel : ChannelPageViewModelBase, IDisposable
    {
#if ARM
        private const int INITIAL_LOAD_LIMIT = 15;
#else
        private const int INITIAL_LOAD_LIMIT = 25;
#endif
        private static int EffectiveLoadLimit => Services.LiteModeService.IsEnabled ? 10 : INITIAL_LOAD_LIMIT;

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
        private volatile bool _isInitialLoading;
        private readonly object _pendingLock = new object();
        private readonly List<DiscordMessage> _pendingLiveMessages = new List<DiscordMessage>();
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
            WeakReferenceMessenger.Default.Register<ChannelPageViewModel, ResumedEventArgs>(this, static (t, v) => t.OnResumed(v.Event));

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
            _slowModeTimer.Tick += (o, e) =>
            {
                SlowModeTimeout = Math.Max(0, PerUserRateLimit - (DateTimeOffset.Now - _messageLastSent).TotalMilliseconds);
                InvokePropertyChanged(nameof(ShowSlowModeTimeout));
                if (SlowModeTimeout == 0)
                {
                    InvokePropertyChanged(nameof(CanSend));
                    _slowModeTimer.Stop();
                }
            };

            EnterEditModeCommand = enterEditMode;
            ExitEditModeCommand = exitEditMode;
            ClearReplyCommand = new RelayCommand(() => this.ReplyTo = null);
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
                ChannelDrafts.Set(Channel.Id, value);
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
                if (SlowModeTimeout != 0 && !ImmuneToSlowMode)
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
            if (ReadState?.Unread == true && ReadState.LastMessageId > 0)
            {
                _unreadCutoffId = ReadState.LastMessageId;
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

        private Task<MessageViewModel> RunOnSyncContextAsync(Func<MessageViewModel> work)
        {
            var tcs = new TaskCompletionSource<MessageViewModel>();
            syncContext.Post(_ =>
            {
                try { tcs.SetResult(work()); }
                catch (Exception ex) { tcs.SetException(ex); }
            }, null);
            return tcs.Task;
        }

        public async Task<MessageViewModel> JumpToUnreadWindowAsync()
        {
            if (!_hasOlderUnread && _firstUnreadMessage != null)
                return _firstUnreadMessage;

            if (_unreadCutoffId == 0)
                return null;

            await _loadSemaphore.WaitAsync().ConfigureAwait(false);
            try
            {
                var fetched = await Channel.GetMessagesAfterAsync(_unreadCutoffId, 50).ConfigureAwait(false);
                if (fetched == null || fetched.Count == 0)
                    fetched = await Channel.GetMessagesAroundAsync(_unreadCutoffId, 50).ConfigureAwait(false);

                if (fetched == null || fetched.Count == 0)
                    return _firstUnreadMessage;

                var ordered = fetched.OrderBy(m => m.Id).ToList();
                return await RunOnSyncContextAsync(() =>
                {
                    _ = RequestMissingMembersAsync(ordered);
                    var batch = new List<MessageViewModel>(ordered.Count);
                    foreach (var mess in ordered)
                        batch.Add(new MessageViewModel(mess, this));
                    IsViewingHistoricalWindow = ordered.Count > 0 && Channel.LastMessageId.HasValue && ordered[ordered.Count - 1].Id < Channel.LastMessageId.Value;
                    ReplaceMessages(batch);
                    RefreshUnreadMarker();
                    return _firstUnreadMessage;
                }).ConfigureAwait(false);
            }
            finally
            {
                _loadSemaphore.Release();
            }
        }

        public async Task<MessageViewModel> LoadAroundMessageAsync(ulong messageId)
        {
            var existing = Messages.FirstOrDefault(m => m.Id == messageId);
            if (existing != null)
                return existing;

            await _loadSemaphore.WaitAsync().ConfigureAwait(false);
            try
            {
                var fetched = await Channel.GetMessagesAroundAsync(messageId, 50).ConfigureAwait(false);
                if (fetched == null || fetched.Count == 0)
                    return null;

                var ordered = fetched.OrderBy(m => m.Id).ToList();
                return await RunOnSyncContextAsync(() =>
                {
                    _ = RequestMissingMembersAsync(ordered);
                    var batch = new List<MessageViewModel>(ordered.Count);
                    foreach (var mess in ordered)
                        batch.Add(new MessageViewModel(mess, this));
                    IsViewingHistoricalWindow = ordered.Count > 0 && Channel.LastMessageId.HasValue && ordered[ordered.Count - 1].Id < Channel.LastMessageId.Value;
                    ReplaceMessages(batch);
                    RefreshUnreadMarker();
                    return Messages.FirstOrDefault(m => m.Id == messageId);
                }).ConfigureAwait(false);
            }
            finally
            {
                _loadSemaphore.Release();
            }
        }

        internal async Task<MessageViewModel> JumpToLatestAsync()
        {
            if (!IsViewingHistoricalWindow)
                return Messages.LastOrDefault();

            await _loadSemaphore.WaitAsync().ConfigureAwait(false);
            try
            {
                IsViewingHistoricalWindow = false;
                await UnsafeLoadMessages().ConfigureAwait(false);
            }
            finally
            {
                _loadSemaphore.Release();
            }

            return await RunOnSyncContextAsync(() => Messages.LastOrDefault()).ConfigureAwait(false);
        }

        private Task OnMessageCreated(MessageCreateEventArgs e)
        {
            if (e.Channel == null || e.Channel.Id != Channel.Id)
                return Task.CompletedTask;

            if (_typingCancellation.TryGetValue(e.Author.Id, out var src))
            {
                src.Cancel();
            }

            if (string.IsNullOrWhiteSpace(e.Message.Author.Username))
                _ = RequestMissingMembersAsync(new[] { e.Message });

            var authorId = e.Author.Id;
            var message = e.Message;

            if (_isInitialLoading)
            {
                lock (_pendingLock)
                {
                    if (!_pendingLiveMessages.Any(m => m.Id == message.Id))
                        _pendingLiveMessages.Add(message);
                }
            }

            syncContext.Post(_ =>
            {
                var usr = TypingUsers.FirstOrDefault(u => u.Id == authorId);
                if (usr != null)
                {
                    TypingUsers.Remove(usr);
                    InvokePropertyChanged(nameof(ShowTypingUsers));
                    InvokePropertyChanged(nameof(ShowTypingContainer));
                    InvokePropertyChanged(nameof(HideTypingContainer));
                }

                if (!_isInitialLoading && !Messages.Any(m => m.Id == message.Id))
                {
                    AddMessage(message);
                }
            }, null);

            return Task.CompletedTask;
        }

        private Task OnMessageDeleted(MessageDeleteEventArgs e)
        {
            if (e.Channel != Channel) return Task.CompletedTask;

            // BUGBUG: These are fire and forget, may be better to refactor into an async event setup?
            syncContext.Post(a => RemoveMessage(e.Message), null);
            return Task.CompletedTask;
        }

        protected override async Task OnChannelUpdated(ChannelUpdateEventArgs e)
        {
            await base.OnChannelUpdated(e);

            // todo: what changed
            if (e.ChannelAfter.Id == _channel.Id)
            {
                // Channel = e.ChannelAfter;
            }
        }

        private async Task OnResumed(ResumedEventArgs e)
        {
            await _loadSemaphore.WaitAsync().ConfigureAwait(false);

            try
            {
                // needs work, but it's functional
                // i also never want to touch it again

                var rawMessages = (await Channel.GetMessagesAsync().ConfigureAwait(false));
                var messages = rawMessages.Reverse().ToList();
                var lastMessage = messages.LastOrDefault(m => m.Id == Messages.LastOrDefault()?.Id);
                if (lastMessage != null)
                {
                    if (lastMessage.Id != messages.LastOrDefault().Id)
                    {
                        var messagesToAppend = messages.Skip(messages.IndexOf(lastMessage) + 1).Reverse().ToList();
                        InsertMessages(Messages.Count - 1, messagesToAppend);
                    }
                }
                else
                {
                    ClearAndAddMessages(messages);
                }
            }
            finally
            {
                _loadSemaphore.Release();
            }
        }

        internal async Task LoadMessagesAsync()
        {
            var channelId = Channel.Id;
            var guildId = Channel.Guild?.Id;
            _ = Task.Run(() =>
            {
                if (guildId.HasValue)
                    App.RoamingSettings.Save($"GuildPreviousChannels::{guildId.Value}", channelId);
                App.LocalSettings.Save("LastViewedChannel", channelId);
            });

            await _loadSemaphore.WaitAsync().ConfigureAwait(false);

            try
            {
                IsLoading = true;

                if (!Messages.Any() || _seededFromCache)
                {
                    _seededFromCache = false;
                    await UnsafeLoadMessages().ConfigureAwait(false);
                }
                else
                {
                    var message = Messages.Last();
                    var index = Messages.IndexOf(message);
                    var messages = await Channel.GetMessagesAfterAsync(message.Id, 100).ConfigureAwait(false);
                    if (messages.Count > 0 && messages.Count < 100)
                    {
                        InsertMessages(index, messages);
                    }
                    else if (messages.Count >= 100)
                    {
                        ClearAndAddMessages(await Channel.GetMessagesAsync(EffectiveLoadLimit).ConfigureAwait(false));
                    }
                }
            }
            finally
            {
                IsLoading = false;
                _loadSemaphore.Release();
            }
        }

        private void InsertMessages(int index, IEnumerable<DiscordMessage> messages) => syncContext.Post(d =>
        {
            _ = RequestMissingMembersAsync(messages);

            var insertAt = index < 0 ? 0 : Math.Min(index + 1, Messages.Count);
            foreach (var mess in messages)
            {
                InsertMessage(insertAt, mess);
            }

            if (index < 0 && _unreadCutoffId > 0)
                RefreshUnreadMarker();
        }, this);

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

        private void ClearAndAddMessages(IEnumerable<DiscordMessage> messages) => syncContext.Post(d =>
        {
            List<DiscordMessage> pending;
            lock (_pendingLock)
            {
                _isInitialLoading = false;
                pending = _pendingLiveMessages.Count > 0 ? new List<DiscordMessage>(_pendingLiveMessages) : null;
                _pendingLiveMessages.Clear();
            }

            var ordered = new List<DiscordMessage>();
            var seen = new HashSet<ulong>();
            if (messages != null)
            {
                foreach (var mess in messages.Reverse())
                {
                    if (seen.Add(mess.Id))
                        ordered.Add(mess);
                }
            }

            if (pending != null)
            {
                pending.Sort((a, b) => a.Id.CompareTo(b.Id));
                foreach (var mess in pending)
                {
                    if (seen.Add(mess.Id))
                        ordered.Add(mess);
                }
            }

            IsViewingHistoricalWindow = false;

            if (ordered.Count == 0 && Messages.Count == 0)
                return;

            if (IsSameMessageList(Messages, ordered))
                return;

            _ = RequestMissingMembersAsync(ordered);

            var batch = new List<MessageViewModel>(ordered.Count);
            foreach (var mess in ordered)
                batch.Add(new MessageViewModel(mess, this));

            ReplaceMessages(batch);
        }, null);

        private async Task RequestMissingMembersAsync(IEnumerable<DiscordMessage> messages)
        {
            if (Channel.Guild != null)
            {
                var mentionedUsers = messages.SelectMany(m => m.MentionedUsers);
                var usersToSync = messages.Select(m => m.Author)
                                          .Where(u => string.IsNullOrWhiteSpace(u.Username) || (u is not DiscordMember m || m.IsLocal))
                                          .Concat(mentionedUsers)
                                          .Select(u => u.Id)
                                          .Distinct();


                if (usersToSync.Any())
                    await Channel.Guild.RequestUserPresencesAsync(usersToSync);
            }
        }

        private async Task UnsafeLoadMessages()
        {
            lock (_pendingLock)
                _pendingLiveMessages.Clear();
            _isInitialLoading = true;

            try
            {
                var messages = await Channel.GetMessagesAsync(EffectiveLoadLimit).ConfigureAwait(false);
                ClearAndAddMessages(messages ?? Array.Empty<DiscordMessage>());
            }
            catch
            {
                lock (_pendingLock)
                {
                    _isInitialLoading = false;
                    _pendingLiveMessages.Clear();
                }
                throw;
            }
        }

        internal async Task LoadMessagesBeforeAsync()
        {
            await _loadSemaphore.WaitAsync().ConfigureAwait(false);

            try
            {
                var message = Messages.FirstOrDefault();
                if (message != null)
                {
                    var messages = await Channel.GetMessagesBeforeAsync(message.Id, EffectiveLoadLimit)
                        .ConfigureAwait(false);
                    if (messages.Any())
                    {
                        InsertMessages(-1, messages);
                    }
                }
            }
            finally
            {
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

        /// <summary>
        /// Abstracts sending a message.
        /// </summary>
        /// <returns></returns>
        public async Task SendMessageAsync()
        {
            if (Channel.Type == ChannelType.Voice)
            {
                return;
            }
            try
            {

                if ((!string.IsNullOrWhiteSpace(MessageText) || FileUploads.Any()) && CanSend)
                {
                    // the message box keeps line breaks as "\r"; Discord wants "\n"
                    var txt = (MessageText ?? "").Replace("\r\n", "\n").Replace('\r', '\n');
                    txt = txt.Replace('\r', '\n'); // this is incredibly stupid

                    var replyTo = ReplyTo;
                    var replyPing = ReplyPing;
                    var models = FileUploads.ToArray();

                    ReplyTo = null;
                    ReplyPing = true;
                    MessageText = "";
                    ChannelDrafts.Flush();
                    FileUploads.Clear();

                    var mentions = new List<IMention> { UserMention.All, RoleMention.All, EveryoneMention.All };
                    if (replyPing && replyTo != null)
                        mentions.Add(RepliedUserMention.All);

                    if (models.Any())
                    {
                        IsUploading = true;
                        var files = new Dictionary<string, IInputStream>();
                        foreach (var item in models)
                        {
                            files.Add(item.Spoiler ? $"SPOILER_{item.FileName}" : item.FileName, await item.GetStreamAsync().ConfigureAwait(false));
                        }

                        var progress = new Progress<double?>((p) =>
                        {
                            if (p == null && !IsUploadIndeterminate)
                            {
                                IsUploadIndeterminate = true;
                            }
                            else
                            {
                                IsUploadIndeterminate = false;
                                UploadProgress = p.Value;
                            }
                        });

                        await Channel.SendFilesWithProgressAsync(Tools.HttpClient, txt, mentions, replyTo?.Message, files, progress)
                                   .ConfigureAwait(false);

                        foreach (var item in files)
                        {
                            item.Value.Dispose();
                        }

                        foreach (var item in models)
                        {
                            if (item.IsTemporary && item.StorageFile != null)
                            {
                                await item.StorageFile.DeleteAsync();
                            }

                            item.Dispose();
                        }
                    }
                    else
                    {
                        await Channel.SendMessageAsync(new DiscordMessageBuilder()
                            .WithContent(txt)
                            .WithReply(replyTo?.Id)
                            .WithAllowedMentions(mentions)).ConfigureAwait(false);
                    }


                    if (!ImmuneToSlowMode)
                    {
                        _messageLastSent = DateTimeOffset.Now;
                        SlowModeTimeout = PerUserRateLimit;
                        InvokePropertyChanged(nameof(CanSend));
                        syncContext.Post(o => ((DispatcherTimer)o).Start(), _slowModeTimer);
                    }
                }
            }
            finally
            {
                IsUploading = false;
            }
        }

        internal async Task SendGifAsync(DiscordGifItem gif)
        {
            if (gif == null || string.IsNullOrWhiteSpace(gif.SendUrl) || Channel.Type == ChannelType.Voice || !CanSend)
                return;

            var replyTo = ReplyTo;
            var replyPing = ReplyPing;
            ReplyTo = null;
            ReplyPing = true;

            var mentions = new List<IMention> { UserMention.All, RoleMention.All, EveryoneMention.All };
            if (replyPing && replyTo != null)
                mentions.Add(RepliedUserMention.All);

            await Channel.SendMessageAsync(new DiscordMessageBuilder()
                .WithContent(gif.SendUrl)
                .WithReply(replyTo?.Id)
                .WithAllowedMentions(mentions)).ConfigureAwait(false);

            if (!ImmuneToSlowMode)
            {
                _messageLastSent = DateTimeOffset.Now;
                SlowModeTimeout = PerUserRateLimit;
                InvokePropertyChanged(nameof(CanSend));
                syncContext.Post(o => ((DispatcherTimer)o).Start(), _slowModeTimer);
            }
        }

        internal async Task SendStickerAsync(DiscordMessageSticker sticker)
        {
            if (sticker == null || Channel.Type == ChannelType.Voice || !CanSend)
                return;

            var replyTo = ReplyTo;
            var replyPing = ReplyPing;
            ReplyTo = null;
            ReplyPing = true;

            var mentions = new List<IMention> { UserMention.All, RoleMention.All, EveryoneMention.All };
            if (replyPing && replyTo != null)
                mentions.Add(RepliedUserMention.All);

            var builder = new DiscordMessageBuilder { Sticker = sticker }
                .WithAllowedMentions(mentions);
            if (replyTo != null)
                builder.WithReply(replyTo.Id);

            await Channel.SendMessageAsync(builder).ConfigureAwait(false);

            if (!ImmuneToSlowMode)
            {
                _messageLastSent = DateTimeOffset.Now;
                SlowModeTimeout = PerUserRateLimit;
                InvokePropertyChanged(nameof(CanSend));
                syncContext.Post(o => ((DispatcherTimer)o).Start(), _slowModeTimer);
            }
        }

        public async Task TruncateMessagesAsync(int max = INITIAL_LOAD_LIMIT)
        {
            if (Services.LiteModeService.IsEnabled && max > 10)
                max = 10;
            if (Messages.Count <= max)
                return;

            await _loadSemaphore.WaitAsync();

            try
            {
                if (Messages.Count > max)
                {
                    var trimmed = new ObservableCollection<MessageViewModel>(Messages.TakeLast(max));
                    if (trimmed.Count > 0)
                        trimmed[0].UpdateCollapsed(null);
                    Messages = trimmed;
                }
            }
            finally
            {
                _loadSemaphore.Release();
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
            if (e.Channel.Id == Channel.Id && e.User.Id != CurrentUser.Id)
            {
                if (_typingCancellation.TryRemove(e.User.Id, out var src))
                {
                    src.Cancel();
                }

                syncContext.Post(o =>
                {
                    TypingUsers.Add(new UserViewModel(e.User, Channel.GuildId, this));
                    InvokePropertyChanged(nameof(ShowTypingUsers));
                    InvokePropertyChanged(nameof(ShowTypingContainer));
                    InvokePropertyChanged(nameof(HideTypingContainer));
                }, null);

                HandleTypingStart(e);
            }

            return Task.CompletedTask;
        }

        private void HandleTypingStart(TypingStartEventArgs e)
        {
            var source = new CancellationTokenSource(10_000);
            source.Token.Register(() => syncContext.Post(o =>
            {
                foreach (var user in TypingUsers.Where(u => u.Id == e.User.Id).ToArray())
                    TypingUsers.Remove(user);
                InvokePropertyChanged(nameof(ShowTypingUsers));
                InvokePropertyChanged(nameof(ShowTypingContainer));
                InvokePropertyChanged(nameof(HideTypingContainer));
            }, null));

            _typingCancellation[e.User.Id] = source;
        }

        #endregion

        private void AddMessage(DiscordMessage message)
        {
            var prev = Messages.Count > 0 ? Messages[Messages.Count - 1] : null;
            var vm = new MessageViewModel(message, this);
            vm.SetInitialCollapsed(prev);
            Messages.Add(vm);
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
            IsDisposed = true;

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
