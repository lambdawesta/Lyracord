using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using DSharpPlus.Entities;
using CommunityToolkit.Mvvm.Input;
using Unicord.Universal.Controls;
using Unicord.Universal.Integration;
using Unicord.Universal.Interop;
using Unicord.Universal.Models;
using Unicord.Universal.Models.Emoji;
using Unicord.Universal.Models.Messages;
using Unicord.Universal.Services;
using Unicord.Universal.Utilities;
using Windows.ApplicationModel;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation.Metadata;
using Windows.Media.Capture;
using Windows.Storage;
using Windows.Storage.BulkAccess;
using Windows.Storage.FileProperties;
using Windows.Storage.Pickers;
using Windows.Storage.Search;
using Windows.Storage.Streams;
using Windows.System;
using Windows.UI.Core;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Navigation;
using Windows.Foundation;
using Unicord.Universal.Extensions;

namespace Unicord.Universal.Pages
{
    public sealed partial class ChannelPage : Page, INotifyPropertyChanged
    {
        private readonly List<ChannelPageViewModel> _channelHistory
            = new List<ChannelPageViewModel>();

        // A text-only draft is already on disk. Keep attachments, replies and alternate drafts
        // in memory when Back removes a page from navigation history.
        private readonly Dictionary<ulong, ChannelPageViewModel> _heldDrafts = new Dictionary<ulong, ChannelPageViewModel>();
        private bool _onPage;
        private bool _listening;
        private bool _needsInitialLoad;

        public ChannelPageViewModel ViewModel
        {
            get => _viewModel;
            private set
            {
                // Back can switch chats without navigating away from this cached page.
                if (!ReferenceEquals(_viewModel, value))
                    _ = MessageTextBox?.CancelRecordingIfActiveAsync();
                HideCurrentChat();
                _viewModel = value;
                _viewModel?.RefreshStoredText();
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ViewModel)));
            }
        }

        public bool IsPaneOpen { get; private set; }

        private ChannelPageViewModel _viewModel;
        private System.Diagnostics.Stopwatch _openWatch; // opening a chat, for the speed report
        private bool _scrollHandlerAdded;
        private ScrollViewer _messageScrollViewer;

        public event PropertyChangedEventHandler PropertyChanged;

        public ChannelPage()
        {
            InitializeComponent();
            MessageTextBox.SendVoiceAsync = SendVoiceAsync;
            NavigationCacheMode = NavigationCacheMode.Enabled;
            // Replacing an outer frame (for example during logout) can unload a nested
            // page without navigating its own frame. Do not retain it through global events.
            Unloaded += (s, e) => StopListening();

            if (ApiInformation.IsApiContractPresent(typeof(UniversalApiContract).FullName, 5))
            {
                if (ApiInformation.IsApiContractPresent(typeof(UniversalApiContract).FullName, 6))
                    KeyboardAcceleratorPlacementMode = KeyboardAcceleratorPlacementMode.Hidden;

                this.AddAccelerator(VirtualKey.D, VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift, EditMode_Invoked);
                this.AddAccelerator(VirtualKey.U, VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift, Upload_Invoked);
            }

            UploadItems.IsEnabledChanged += UploadItems_IsEnabledChanged;
            MessageList.AddHandler(TappedEvent, new TappedEventHandler(MessageList_Tapped), true);
            AttachMessageGestures();
            ChatActivity.Watch(this, (client, ids) =>
            {
                if (ViewModel?.IsVisible == true && ids.Contains(ViewModel.Id))
                    UpdateReadingButtons();
            });
            MarkReadBannerLabel.Text = Loc.T("Unread_MarkRead");
            ToolTipService.SetToolTip(JumpToBottomButton, Loc.T("Channel_JumpToBottom"));
            ToolTipService.SetToolTip(CreatePollButton, Loc.T("Poll_CreateTitle"));

            VisualStateManager.GoToState(this, "NormalMode", false);
            VisualStateManager.GoToState(Header, "NormalMode", true);
        }

        private void HideCurrentChat()
        {
            if (ViewModel?.IsVisible == true)
                PauseReading();
            CancelMessageGestures();
            ViewModel?.SetVisible(false);
        }

        private async void OnEnteredBackground(object sender, EnteredBackgroundEventArgs e)
        {
            try
            {
                if (!Dispatcher.HasThreadAccess)
                {
                    await Dispatcher.RunAsync(CoreDispatcherPriority.High, () =>
                    {
                        HideCurrentChat();
                        _ = MessageTextBox.CancelRecordingIfActiveAsync(keepPreview: true);
                    });
                    return;
                }
                HideCurrentChat();
                var deferral = e.GetDeferral();
                Task cancellation;
                try
                {
                    cancellation = MessageTextBox.CancelRecordingIfActiveAsync(keepPreview: true);
                    // A pending microphone request or an error dialog can outlive the background transition.
                    if (!cancellation.IsCompleted)
                        await Task.WhenAny(cancellation, Task.Delay(1500)).ConfigureAwait(false);
                }
                finally
                {
                    deferral.Complete();
                }

                // Observe a late failure without holding the system deferral.
                await cancellation.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log("Голосовое: отмена при переходе в фон", ex);
            }
        }

        private void OnSuspending(object sender, SuspendingEventArgs e)
        {
            ChannelDrafts.Flush();
            if (!Dispatcher.HasThreadAccess)
                return;
            HideCurrentChat();
            foreach (var item in _channelHistory)
                item.TrimHiddenHistory();
            ReleaseEmptyDrafts();
        }

        private void ReleaseEmptyDrafts()
        {
            foreach (var model in _heldDrafts.Values.Where(m => !m.KeepForDraft).ToArray())
            {
                _heldDrafts.Remove(model.Id);
                model.Dispose();
            }
        }

        private void RetireModel(ChannelPageViewModel model)
        {
            model.SetVisible(false);
            if (model.KeepForDraft)
            {
                model.TrimHiddenHistory();
                _heldDrafts[model.Id] = model;
            }
            else
                model.Dispose();
        }

        private void OnVisibilityChanged(object sender, VisibilityChangedEventArgs args)
        {
            if (args.Visible)
                ShowCurrentChat();
            else
                HideCurrentChat();
        }

        private void OnLeavingBackground(object sender, LeavingBackgroundEventArgs e)
        {
            if (Dispatcher.HasThreadAccess)
                ShowCurrentChat();
            else
                _ = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, ShowCurrentChat);
        }

        private async void ShowCurrentChat()
        {
            var model = ViewModel;
            if (!_onPage || !_listening || model == null || model.IsDisposed || model.IsVisible || !Window.Current.Visible)
                return;

            var version = model.ViewVersion;
            try
            {
                model.SetVisible(true);
                version = model.ViewVersion;
                if (!model.IsVisible)
                    return;
                bool opening = _needsInitialLoad;
                _needsInitialLoad = false;
                if (opening)
                    model.TrySeedFromCache();
                await Load(opening);
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log("Чат: открытие или возврат на экран", ex);
                if (model.IsCurrentView(version) && !_readingReady)
                {
                    _readingReady = true;
                    ReadingSettled();
                }
            }
        }

        protected override async void OnNavigatedTo(NavigationEventArgs e)
        {
            var target = e.Parameter as MessageTarget;
            var chan = target?.Channel ?? e.Parameter as DiscordChannel;
            if (chan == null || (target != null && !ChatLibrary.IsCurrent(target.Account)))
                return;

            if (!chan.IsText() && !chan.IsVoice())
            {
                // a forum that reached the chat page (an old navigation path): open it on the forum page instead
                var forum = await DiscordNavigationService.PrepareForumAsync(chan);
                VoiceDiagnostics.Log($"Чат: канал {chan.Name} типа {(int)chan.Type} не текстовый, {(forum is DiscordForumChannel ? "открываю форум" : "не открываю")}");
                if (forum is DiscordForumChannel && Frame != null)
                {
                    Frame.Navigate(typeof(Unicord.Universal.Pages.Subpages.ForumChannelPage), forum);
                    Frame.BackStack.RemoveAt(Frame.BackStack.Count - 1);
                }
                else if (Frame?.CanGoBack == true)
                {
                    Frame.GoBack();
                }
                return;
            }

            _openWatch = System.Diagnostics.Stopwatch.StartNew();
            MarkReadBannerLabel.Text = Loc.T("Unread_MarkRead");
            ToolTipService.SetToolTip(JumpToBottomButton, Loc.T("Channel_JumpToBottom"));
            ToolTipService.SetToolTip(CreatePollButton, Loc.T("Poll_CreateTitle"));
            JumpToBottomButton.Visibility = Visibility.Collapsed;
            ChannelDrafts.Flush();
            MetroTransitions.PageIn(this, e.NavigationMode);
            _onPage = true;
            StartListening();

            var enterEditMode = new RelayCommand<MessageViewModel>(EnterEditMode);
            var exitEditMode = new RelayCommand(LeaveEditMode);

            if (_viewModel?.IsEditMode == true)
            {
                LeaveEditMode();
            }

            ReleaseEmptyDrafts();
            var previous = ViewModel;
            var model = previous?.Id == chan.Id && !previous.IsDisposed
                ? previous
                : _channelHistory.FirstOrDefault(c => c.Id == chan.Id && !c.IsDisposed);
            if (model == null && _heldDrafts.TryGetValue(chan.Id, out model))
                _heldDrafts.Remove(chan.Id);

            if (model == null)
                model = new ChannelPageViewModel(chan, WindowingService.Current.GetHandle(this), enterEditMode, exitEditMode);
            else
                _channelHistory.Remove(model);

            ViewModel = model;
            DataContext = model;
            StartReading(e.NavigationMode == NavigationMode.New ? target?.MessageId ?? 0 : 0);
            if (previous != null && previous != model)
            {
                previous.TrimHiddenHistory();
                _channelHistory.Add(previous);
            }

            // TODO: this check should be for the input method, not platform
            if (SystemPlatform.Desktop)
                MessageTextBox.Focus(FocusState.Keyboard);

            while (_channelHistory.Count > 10)
            {
                var oldModel = _channelHistory.ElementAt(0);
                RetireModel(oldModel);
                _channelHistory.RemoveAt(0);
            }

            _needsInitialLoad = true;
            ShowCurrentChat();
        }

        internal void FocusTextBox()
        {
            MessageTextBox.Focus();
        }

        protected override void OnNavigatingFrom(NavigatingCancelEventArgs e)
        {
            RememberViewport();
            base.OnNavigatingFrom(e);
        }

        protected override void OnNavigatedFrom(NavigationEventArgs e)
        {
            _onPage = false;
            StopListening();
        }

        private void StartListening()
        {
            if (_listening)
                return;
            _listening = true;
            Window.Current.VisibilityChanged += OnVisibilityChanged;
            Application.Current.LeavingBackground += OnLeavingBackground;
            Application.Current.EnteredBackground += OnEnteredBackground;
            Application.Current.Suspending += OnSuspending;
            SystemNavigationManager.GetForCurrentView().BackRequested += Navigation_BackRequested;
        }

        private void StopListening()
        {
            if (!_listening)
                return;
            _listening = false;
            ChannelDrafts.Flush();
            _ = MessageTextBox?.CancelRecordingIfActiveAsync();
            HideCurrentChat();
            Window.Current.VisibilityChanged -= OnVisibilityChanged;
            Application.Current.LeavingBackground -= OnLeavingBackground;
            Application.Current.EnteredBackground -= OnEnteredBackground;
            Application.Current.Suspending -= OnSuspending;
            var navigation = SystemNavigationManager.GetForCurrentView();
            navigation.BackRequested -= Navigation_BackRequested;
        }

        private void Page_Loaded(object sender, RoutedEventArgs e)
        {
            if (_onPage && !_listening)
            {
                StartListening();
                ShowCurrentChat();
            }

            if (!_scrollHandlerAdded)
            {
                var scrollViewer = MessageList.FindChild<ScrollViewer>("ScrollViewer");
                _messageScrollViewer = scrollViewer;
                scrollViewer.ViewChanged += ScrollViewer_ViewChanged;
                scrollViewer.HorizontalScrollMode = ScrollMode.Disabled;
                scrollViewer.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
                scrollViewer.ManipulationMode = ManipulationModes.All;

                var swipeService = SwipeOpenService.GetForCurrentView();
                swipeService.AddAdditionalElement(MessageList);
                swipeService.AddAdditionalElement(scrollViewer);

                _scrollHandlerAdded = true;
            }
        }

        private bool DismissChatGesture()
        {
            if (_quickReactions == null && _swipeTranslation == null)
                return false;
            CancelMessageGestures();
            return true;
        }

        private void Navigation_BackRequested(object sender, BackRequestedEventArgs e)
        {
            if (e.Handled)
                return;

            var overlay = OverlayService.GetForCurrentView();
            if (overlay.IsOverlayVisible)
            {
                e.Handled = true;
                overlay.CloseOverlay();
                return;
            }

            if (TryReturnFromQuote())
            {
                e.Handled = true;
                return;
            }

            FullscreenService.GetForCurrentView()?.LeaveFullscreen();
            var last = _channelHistory.ElementAtOrDefault(_channelHistory.Count - 1);
            if (last != null)
            {
                e.Handled = true;

                _channelHistory.Remove(last);

                ChannelDrafts.Flush();
                var old = ViewModel;
                ViewModel = last;
                DataContext = ViewModel;
                StartReading(0);

                RetireModel(old);
                _needsInitialLoad = true;
                ShowCurrentChat();
            }
        }

        private async Task Load(bool opening)
        {
            var model = ViewModel;
            var version = model.ViewVersion;
            model.LastAccessed = DateTimeOffset.Now;
            ViewModel.CaptureInitialUnreadState();
            if (ViewModel.Messages.Count > 0)
                ViewModel.RefreshUnreadMarker();
            var requested = _openMessageId;
            var saved = requested == 0 ? ChatLibrary.Position(_readingAccount, model.Id) : null;
            var targetId = requested != 0 ? requested : saved?.MessageId ?? 0;
            MessageViewModel jumpTargetVm = null;
            bool failed = false;

            var watch = _openWatch;
            _openWatch = null;
            var prepareMs = watch?.Elapsed.TotalMilliseconds ?? 0;
            double syncMs = 0, loadMs = 0;
            try
            {
                if (ViewModel.Channel.Guild?.IsSynced == false)
                    _ = ViewModel.Channel.Guild.SyncAsync();

                var loadStarted = watch?.Elapsed.TotalMilliseconds ?? 0;
                jumpTargetVm = await model.LoadMessagesAsync(targetId, opening);
                loadMs = (watch?.Elapsed.TotalMilliseconds ?? 0) - loadStarted;
            }
            catch (Exception ex)
            {
                failed = true;
                VoiceDiagnostics.Log("Чат: открытие истории", ex);
                if (model.IsCurrentView(version) && targetId != 0)
                    jumpTargetVm = model.Messages.FirstOrDefault(m => m.Id == targetId);
            }

            if (!model.IsCurrentView(version))
                return;
            if (requested != 0 && jumpTargetVm == null)
            {
                await ChatActions.ErrorAsync("Reading_Unavailable");
                if (!model.IsCurrentView(version))
                    return;
            }
            if (!failed && saved != null && jumpTargetVm == null)
                ChatLibrary.Remember(_readingAccount, model.Id, 0);
            if (watch != null)
            {
                // the list is drawn once the dispatcher gets to low-priority work: that is when the chat is on screen
                var kind = ViewModel.Channel.Guild == null ? "личный" : "сервер";
                var vm = ViewModel;
                VoiceDiagnostics.SetMemoryContext($"чат {kind} {vm.Channel.Id % 100000}");
                _ = Dispatcher.RunAsync(CoreDispatcherPriority.Low, () =>
                {
                    if (!model.IsCurrentView(version))
                        return;
                    PerfTimings.Add($"чат ({kind}, {vm.Messages.Count} сообщ.): подготовка {prepareMs:0} мс" +
                                    (syncMs > 0 ? $", синхронизация сервера {syncMs:0} мс" : "") +
                                    $", загрузка сообщений {loadMs:0} мс, память {VoiceDiagnostics.MemoryText()}, до показа", watch.Elapsed.TotalMilliseconds);
                    VoiceDiagnostics.Log("Чат: состав " + DescribeMessages(vm));
                });
            }

            model.RefreshUnreadMarker();
            if (jumpTargetVm != null)
                await PlaceAsync(model, version, jumpTargetVm, saved?.Offset ?? 0, requested != 0);
            else if (!model.IsViewingHistoricalWindow && model.FirstUnreadMessage != null)
                await PlaceAsync(model, version, model.FirstUnreadMessage, 0, false);
            else if (model.Messages.Count > 0 && !model.IsViewingHistoricalWindow && !failed)
            {
                await Dispatcher.RunAsync(CoreDispatcherPriority.Low, () =>
                {
                    if (model.IsCurrentView(version) && model.Messages.LastOrDefault() is MessageViewModel last)
                        MessageList.ScrollIntoView(last, ScrollIntoViewAlignment.Default);
                });
            }

            if (!model.IsCurrentView(version))
                return;
            _openMessageId = 0;
            _savedLoadFailed = failed && saved != null && jumpTargetVm == null;
            _restored = saved != null && (jumpTargetVm != null || _savedLoadFailed);
            _readingReady = true;
            ReadingSettled();
            if (opening)
                await JumpListManager.AddToListAsync(model);
        }

        private void UpdateJumpToBottomVisibility()
        {
            var show = ViewModel?.IsViewingHistoricalWindow == true
                || (_messageScrollViewer != null && (_messageScrollViewer.ScrollableHeight - _messageScrollViewer.VerticalOffset) > 280);
            var next = show ? Visibility.Visible : Visibility.Collapsed;
            if (JumpToBottomButton.Visibility != next)
                JumpToBottomButton.Visibility = next;
        }

        private void UpdateScrollMode()
        {
            // While paging towards newer history, keep the current content on
            // screen. Follow incoming messages only once we reach the live end.
            if (MessageList.ItemsPanelRoot is ItemsStackPanel panel)
            {
                var mode = ViewModel?.IsViewingHistoricalWindow == true
                    ? ItemsUpdatingScrollMode.KeepItemsInView : ItemsUpdatingScrollMode.KeepLastItemInView;
                if (panel.ItemsUpdatingScrollMode != mode)
                    panel.ItemsUpdatingScrollMode = mode;
            }
        }

        private bool IsChatActive() => WindowingService.Current.IsActive(WindowingService.Current.GetHandle(this));

        private async void ScrollViewer_ViewChanged(object sender, ScrollViewerViewChangedEventArgs e)
        {
            var scroll = sender as ScrollViewer;
            if (scroll == null)
                return;
            CancelReplySwipeIfScrolled(scroll.VerticalOffset);

            _messageScrollViewer = scroll;
            UpdateJumpToBottomVisibility();

            var model = ViewModel;
            if (model?.IsVisible != true || !_readingReady || _moving || !IsChatActive())
                return;
            if (e.IsIntermediate)
            {
                _savedLoadFailed = false;
                return;
            }
            UpdateReadingButtons();
            RememberViewport();

            try
            {
                if (AtLiveEdge())
                    await AcknowledgeVisibleEndAsync();
                else if (model.IsViewingHistoricalWindow && scroll.VerticalOffset > 0 &&
                    scroll.ScrollableHeight - scroll.VerticalOffset <= 150)
                {
                    var version = model.ViewVersion;
                    await model.LoadAdjacentMessagesAsync(newer: true);
                    if (model.IsCurrentView(version) && !model.IsViewingHistoricalWindow)
                        await Dispatcher.RunAsync(CoreDispatcherPriority.Low, () =>
                        {
                            if (!model.IsCurrentView(version) || _moving)
                                return;
                            UpdateScrollMode();
                            UpdateJumpToBottomVisibility();
                            UpdateReadingButtons();
                        });
                }
                else if (scroll.VerticalOffset <= 150)
                    await model.LoadAdjacentMessagesAsync(newer: false);
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log("Чат: загрузка истории", ex);
            }
        }

        private void JumpToUnread_Click(object sender, RoutedEventArgs e) => GoToNewMessages(true);

        private void JumpToBottom_Click(object sender, RoutedEventArgs e) => GoToNewMessages(false);

        private async void GoToNewMessages(bool unread)
        {
            var model = ViewModel;
            if (model?.IsVisible != true || !_readingReady || _moving)
                return;
            var version = model.ViewVersion;
            _moving = true;
            try
            {
                MessageViewModel target = null;
                if (unread)
                {
                    model.CaptureInitialUnreadState();
                    model.RefreshUnreadMarker();
                    target = await model.JumpToUnreadWindowAsync();
                }
                if (!model.IsCurrentView(version))
                    return;
                if (target != null)
                {
                    if (!await PlaceAsync(model, version, target, 0, false))
                        return;
                }
                else
                {
                    target = await model.JumpToLatestAsync();
                    if (target == null || !model.IsCurrentView(version))
                        return;
                    MessageList.ScrollIntoView(target, ScrollIntoViewAlignment.Default);
                    await Dispatcher.RunAsync(CoreDispatcherPriority.Low, () =>
                    {
                        if (model.IsCurrentView(version) && _messageScrollViewer != null)
                            _messageScrollViewer.ChangeView(null, _messageScrollViewer.ScrollableHeight, null, true);
                    });
                }
                if (model.IsCurrentView(version))
                {
                    _quoteTrail.Clear();
                    _savedLoadFailed = false;
                    _restored = false;
                    ChatLibrary.Remember(_readingAccount, model.Id, 0);
                }
            }
            catch (Exception ex) { VoiceDiagnostics.Log("Чат: переход к новым сообщениям", ex); }
            finally
            {
                if (model.IsCurrentView(version))
                    ReadingSettled();
            }
        }

        private async void MarkChannelRead_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var model = ViewModel;
                var latest = Math.Max(model.Messages.LastOrDefault()?.Id ?? 0, model.Channel.LastMessageId ?? 0);
                if (latest == 0)
                    return;
                await model.Channel.AcknowledgeAsync(latest);
                if (ReferenceEquals(ViewModel, model) && model.Channel.LastMessageId.GetValueOrDefault() <= latest)
                    model.DismissUnreadBanner(clearDivider: true);
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log("Непрочитанное: отметить прочитанным", ex);
            }
        }

        private async void OnMessageTextBoxPaste(object sender, TextControlPasteEventArgs e)
        {
            try
            {
                var dataPackageView = Clipboard.GetContent();
                if (dataPackageView.Contains(StandardDataFormats.StorageItems))
                {
                    e.Handled = true;

                    if (PhotoPicker.Visibility == Visibility.Visible)
                        HidePhotoPicker.Begin();

                    var items = (await dataPackageView.GetStorageItemsAsync()).OfType<StorageFile>();
                    foreach (var item in items)
                    {
                        await UploadItems.AddStorageFileAsync(item);
                    }

                    return;
                }

                if (dataPackageView.Contains("DeviceIndependentBitmapV5"))
                {
                    try
                    {
                        var data = (IRandomAccessStream)await dataPackageView.GetDataAsync("DeviceIndependentBitmapV5");
                        var file = await BitmapInterop.GetFromRandomAccessStreamAsync(data);

                        if (PhotoPicker.Visibility == Visibility.Visible)
                            HidePhotoPicker.Begin();
                        await UploadItems.AddStorageFileAsync(file, true);
                        return;
                    }
                    catch
                    {

                    }
                }

                if (dataPackageView.Contains(StandardDataFormats.Bitmap))
                {
                    e.Handled = true;

                    if (PhotoPicker.Visibility == Visibility.Visible)
                        HidePhotoPicker.Begin();

                    var file = await Tools.GetImageFileFromDataPackage(dataPackageView);
                    await UploadItems.AddStorageFileAsync(file, true);

                    return;
                }
            }
            catch (Exception ex)
            {
                Logger.LogError(ex);
                await UIUtilities.ShowErrorDialogAsync(
                    "Failed to upload.",
                    "Whoops, something went wrong while uploading that file, sorry!");
            }
        }

        private async Task SendAsync()
        {
            var model = ViewModel;
            if (model == null)
                return;
            try
            {
                await model.SendMessageAsync();
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log("Чат: отправка сообщения", ex);
                if (ReferenceEquals(model, ViewModel) && !model.IsDisposed && Frame?.Content == this)
                    await UIUtilities.ShowErrorDialogAsync(Loc.T("Chat_SendUnconfirmedTitle"), Loc.T("Chat_SendUnconfirmed"));
            }
        }

        private void UploadItems_IsEnabledChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if ((bool)e.NewValue)
            {
                UploadItems.Visibility = Visibility.Visible;
                HideUploadPanel.Stop();
                ShowUploadPanel.Begin();
            }
            else
            {
                ShowUploadPanel.Stop();
                HideUploadPanel.Begin();
            }
        }

        private void uploadButton_Click(object sender, RoutedEventArgs e)
        {
            if (PhotoPicker.Visibility == Visibility.Visible)
            {
                HidePhotoPicker.Begin();
            }
            else
            {
                ShowPhotoPicker.Begin();

                try
                {
                    var queryOption = new QueryOptions(CommonFileQuery.OrderByDate, new string[] { ".jpg", ".jpeg", ".png", ".mp4", ".mov", ".gif" });
                    queryOption.SetThumbnailPrefetch(ThumbnailMode.PicturesView, 256, ThumbnailOptions.UseCurrentScale);
                    queryOption.FolderDepth = FolderDepth.Deep;
                    queryOption.IndexerOption = IndexerOption.UseIndexerWhenAvailable;

                    var photosQuery = KnownFolders.PicturesLibrary.CreateFileQueryWithOptions(queryOption);
                    var factory = new FileInformationFactory(photosQuery, ThumbnailMode.PicturesView, 256, ThumbnailOptions.UseCurrentScale, true);
                    PhotosList.ItemsSource = factory.GetVirtualizedFilesVector();
                }
                catch (Exception ex)
                {
                    // TODO: Port
                    Logger.LogError(ex);
                }
            }
        }

        private async void OpenPopoutButton_Click(object sender, RoutedEventArgs e)
        {
            var capture = new CameraCaptureUI();
            var file = await capture.CaptureFileAsync(CameraCaptureUIMode.PhotoOrVideo);
            if (file != null)
            {
                var fileName = $"Lyracord_{DateTimeOffset.Now:yyyy-MM-dd_HH-mm-ss}{Path.GetExtension(file.Path)}";
                var folder = App.RoamingSettings.Read("SavePhotos", true) ? KnownFolders.CameraRoll : ApplicationData.Current.TemporaryFolder;
                await file.MoveAsync(folder, fileName, NameCollisionOption.GenerateUniqueName);

                HidePhotoPicker.Begin();
                await UploadItems.AddStorageFileAsync(file);
            }
        }

        private async void PhotosList_ItemClick(object sender, ItemClickEventArgs e)
        {
            HidePhotoPicker.Begin();

            if (e.ClickedItem is IStorageFile item)
            {
                await UploadItems.AddStorageFileAsync(item);
            }
        }

        private void ChannelPage_OnDragEnter(object sender, DragEventArgs e)
        {

        }

        private void ChannelPage_OnDragOver(object sender, DragEventArgs e)
        {
            if (ViewModel.CanUpload)
            {
                e.AcceptedOperation = DataPackageOperation.Copy;
                e.DragUIOverride.Caption = $"Send to {ViewModel.FullChannelName}";
                e.DragUIOverride.IsCaptionVisible = true;
            }
            else
            {
                e.AcceptedOperation = DataPackageOperation.None;
            }
        }

        private void ChannelPage_OnDragLeave(object sender, DragEventArgs e)
        {

        }

        private async void ChannelPage_OnDrop(object sender, DragEventArgs e)
        {
            if (!ViewModel.CanUpload)
                return;

            if (e.DataView.Contains(StandardDataFormats.Bitmap))
            {

                var file = await Tools.GetImageFileFromDataPackage(e.DataView);
                await UploadItems.AddStorageFileAsync(file, true);

                return;
            }

            if (e.DataView.Contains(StandardDataFormats.WebLink))
            {

                var link = await e.DataView.GetWebLinkAsync();
                MessageTextBox.AppendText(link.ToString());

                return;
            }

            if (e.DataView.Contains(StandardDataFormats.Text))
            {

                var text = await e.DataView.GetTextAsync();
                MessageTextBox.AppendText(text);

                return;
            }

            if (e.DataView.Contains(StandardDataFormats.StorageItems))
            {

                var items = await e.DataView.GetStorageItemsAsync();
                foreach (var item in items.OfType<IStorageFile>())
                {
                    await UploadItems.AddStorageFileAsync(item, false);
                }
            }
        }

        /// <summary>
        /// The shape of the last messages for the log (no text, no names): type, attachments with type, size and
        /// pixels, embed types, stickers, forwards, polls. A chat that crashes the app shows here what it holds.
        /// </summary>
        private static string DescribeMessages(ChannelPageViewModel vm)
        {
            try
            {
                var sb = new System.Text.StringBuilder();
                var messages = vm.Messages.ToList();
                sb.Append(messages.Count).Append(" сообщ.");
                foreach (var mvm in messages.Skip(Math.Max(0, messages.Count - 25)))
                {
                    var m = mvm.Message;
                    if (m == null)
                        continue;
                    sb.Append(" | т").Append((int?)m.MessageType ?? -1);
                    if (m.Flags.HasValue && m.Flags.Value != 0)
                        sb.Append(" ф").Append((int)m.Flags.Value);
                    foreach (var a in m.Attachments)
                        sb.Append(" влож[").Append(a.MediaType ?? "?").Append(' ').Append(a.Width ?? 0).Append('×').Append(a.Height ?? 0)
                          .Append(' ').Append(a.FileSize / 1024).Append(" КБ]");
                    foreach (var em in m.Embeds)
                        sb.Append(" эмбед[").Append(em.Type ?? "?").Append(em.Image != null ? " img" : "").Append(em.Thumbnail != null ? " thumb" : "")
                          .Append(em.Video != null ? " video" : "").Append(']');
                    if (m.Stickers != null && m.Stickers.Count > 0)
                        sb.Append(" стикеров ").Append(m.Stickers.Count);
                    if (m.ForwardedMessage != null)
                        sb.Append(" пересылка(влож ").Append(m.ForwardedMessage.Attachments?.Count ?? 0).Append(')');
                    if (m.Poll != null)
                        sb.Append(" опрос");
                    if (m.Components != null && m.Components.Count > 0)
                        sb.Append(" компонентов ").Append(m.Components.Count);
                    if (m.ReferencedMessage != null)
                        sb.Append(" ответ");
                }
                return sb.ToString();
            }
            catch (Exception ex)
            {
                return "не удалось: " + ex.GetType().Name;
            }
        }

        private async void CreatePollButton_Click(object sender, RoutedEventArgs e)
        {
            HidePhotoPicker.Begin();
            var channel = ViewModel?.Channel;
            if (channel == null)
                return;
            try
            {
                await Dialogs.CreatePollDialog.ShowAsync(channel);
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log("Опрос: окно", ex);
            }
        }

        private async void OnOpenLocalButtonClick(object sender, RoutedEventArgs e)
        {
            try
            {
                var picker = new FileOpenPicker
                {
                    SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
                    CommitButtonText = $"Upload to {_viewModel.FullChannelName}",
                    ViewMode = PickerViewMode.Thumbnail
                };

                picker.FileTypeFilter.Add("*");

                var files = await picker.PickMultipleFilesAsync();

                HidePhotoPicker.Begin();
                foreach (var file in files)
                {
                    await UploadItems.AddStorageFileAsync(file);
                }
            }
            catch { }
        }

        private void EnterEditMode(MessageViewModel message)
        {

            CancelMessageGestures();
            _viewModel.IsEditMode = true;
            VisualStateManager.GoToState(this, "EditMode", true);
            VisualStateManager.GoToState(Header, "EditMode", true);

            if (message != null)
            {
                MessageList.SelectedItems.Add(message);
            }
        }

        private void LeaveEditMode()
        {

            _viewModel.IsEditMode = false;
            VisualStateManager.GoToState(this, "NormalMode", true);
            VisualStateManager.GoToState(Header, "NormalMode", true);
        }

        private void MessageList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            foreach (var item in e.AddedItems.OfType<MessageViewModel>())
            {
                if (!item.DeleteCommand.CanExecute(null))
                {
                    MessageList.SelectedItems.Remove(item);
                }
            }
        }

        private void MessageList_Tapped(object sender, TappedRoutedEventArgs e)
        {
            if (e.OriginalSource is TextBlock quote && quote.Name == "BubbleReply" &&
                GetMessageBubble(quote)?.DataContext is MessageViewModel message &&
                _swipeTranslation == null)
            {
                e.Handled = true;
                OpenQuote(message);
                return;
            }

            if (Window.Current.CoreWindow.GetKeyState(VirtualKey.Control) == CoreVirtualKeyStates.Down)
            {
                _viewModel.EnterEditModeCommand?.Execute(null);
            }
        }

        private void EditMode_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
        {
            if (!_viewModel.IsEditMode)
            {
                _viewModel.EnterEditModeCommand?.Execute(null);
            }
        }

        private void Upload_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
        {
            if (ViewModel?.CanUpload == true)
            {
                args.Handled = true;
                uploadButton_Click(this, null);
            }
        }

        private void MessageTextBox_UploadInvoked(object sender, EventArgs e)
        {
            if (ViewModel?.CanUpload == true)
                uploadButton_Click(sender, null);
        }

        private async void MessageTextBox_ShouldSendTyping(object sender, EventArgs e)
        {
            await ViewModel.TriggerTypingAsync().ConfigureAwait(false);
        }

        private void MessageTextBox_EditInvoked(object sender, EventArgs e)
        {
            var lastMessage = _viewModel.Messages.LastOrDefault(m => m.Author.IsCurrent);
            if (lastMessage != null)
            {
                MessageList.ScrollIntoView(lastMessage, ScrollIntoViewAlignment.Leading);
                lastMessage.IsEditing = true;
            }
        }

        private async void MessageTextBox_SendInvoked(object sender, string e)
        {
            await SendAsync();
        }

        private Task<bool> SendVoiceAsync(VoiceMessageDraft draft)
        {
            var model = ViewModel;
            var client = DiscordManager.Discord;
            if (model == null || !model.IsVisible || !model.CanSend)
                return Task.FromResult(false);

            return draft.SendAsync(client, model.Id, async voice =>
            {
                await client.SendVoiceMessageAsync(voice.ChannelId, voice.Ogg, voice.Seconds, voice.Waveform);
                VoiceDiagnostics.Log($"Голосовое: отправлено, {voice.Seconds:0.0} с, {voice.Ogg.Length / 1024} КБ");
            });
        }

        private async void MessageTextBox_GifPicked(object sender, DiscordGifItem e)
        {
            try
            {
                await ViewModel.SendGifAsync(e);
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log("Отправка GIF", ex);
                await UIUtilities.ShowErrorDialogAsync(Loc.T("Picker_SendFailedTitle"), Loc.T("Picker_SendFailed"));
            }
        }

        private async void MessageTextBox_StickerPicked(object sender, DiscordMessageSticker e)
        {
            try
            {
                await ViewModel.SendStickerAsync(e);
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log("Отправка стикера", ex);
                await UIUtilities.ShowErrorDialogAsync(Loc.T("Picker_SendFailedTitle"), Loc.T("Picker_SendFailed"));
            }
        }

        private MessageViewModel _reactionModel;
        internal void ShowReactionPicker(MessageViewModel model)
        {
            var control = MessageList.ContainerFromItem(model);
            if (control is not FrameworkElement element) return;

            _reactionModel = model;
            EmoteFlyout.ShowAt(element);
        }

        private void EmotePicker_EmojiPicked(object sender, EmojiViewModel e)
        {
            if (_reactionModel != null)
            {
                _reactionModel.ReactCommand.Execute(e);
            }

            if (Window.Current.CoreWindow.GetKeyState(VirtualKey.Shift) != CoreVirtualKeyStates.Down)
            {
                _reactionModel = null;
                EmoteFlyout.Hide();
            }
        }
    }
}
