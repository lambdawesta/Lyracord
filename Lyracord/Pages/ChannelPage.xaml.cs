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

        public ChannelPageViewModel ViewModel
        {
            get => _viewModel;
            private set
            {
                _viewModel = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ViewModel)));
            }
        }

        public bool IsPaneOpen { get; private set; }

        private ChannelPageViewModel _viewModel;
        private System.Diagnostics.Stopwatch _openWatch; // opening a chat, for the speed report
        private bool _scrollHandlerAdded;
        private ScrollViewer _messageScrollViewer;

        public event PropertyChangedEventHandler PropertyChanged;

        public static (ulong ChannelId, ulong MessageId)? PendingJumpTarget { get; internal set; }

        public ChannelPage()
        {
            InitializeComponent();
            NavigationCacheMode = NavigationCacheMode.Enabled;

            if (ApiInformation.IsApiContractPresent(typeof(UniversalApiContract).FullName, 5))
            {
                if (ApiInformation.IsApiContractPresent(typeof(UniversalApiContract).FullName, 6))
                    KeyboardAcceleratorPlacementMode = KeyboardAcceleratorPlacementMode.Hidden;

                this.AddAccelerator(VirtualKey.D, VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift, EditMode_Invoked);
                this.AddAccelerator(VirtualKey.U, VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift, Upload_Invoked);
            }

            UploadItems.IsEnabledChanged += UploadItems_IsEnabledChanged;
            MessageList.AddHandler(TappedEvent, new TappedEventHandler(MessageList_Tapped), true);
            MarkReadBannerLabel.Text = Loc.T("Unread_MarkRead");
            ToolTipService.SetToolTip(JumpToBottomButton, Loc.T("Channel_JumpToBottom"));
            ToolTipService.SetToolTip(CreatePollButton, Loc.T("Poll_CreateTitle"));

            VisualStateManager.GoToState(this, "NormalMode", false);
            VisualStateManager.GoToState(Header, "NormalMode", true);
        }

        private void OnSuspending(object sender, SuspendingEventArgs e)
        {
            ChannelDrafts.Flush();

            foreach (var item in _channelHistory)
            {
                if (_viewModel != item)
                    item.Dispose();
            }

            _channelHistory.RemoveAll(m => m != _viewModel);
        }

        protected override async void OnNavigatedTo(NavigationEventArgs e)
        {
            if (e.Parameter is not DiscordChannel chan)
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
            Application.Current.Suspending += OnSuspending;

            var navigation = SystemNavigationManager.GetForCurrentView();
            navigation.BackRequested += Navigation_BackRequested;

            var enterEditMode = new RelayCommand<MessageViewModel>(EnterEditMode);
            var exitEditMode = new RelayCommand(LeaveEditMode);

            if (_viewModel?.IsEditMode == true)
            {
                LeaveEditMode();
            }

            var model = _channelHistory.FirstOrDefault(c => c.Channel.Id == chan.Id && !c.IsDisposed);
            if (ViewModel != null)
            {
                await ViewModel.TruncateMessagesAsync();
                _channelHistory.Add(ViewModel);
            }

            var windowHandle = WindowingService.Current.GetHandle(this);
            if (model != null)
            {
                _channelHistory.Remove(model);
            }
            else
            {
                model = new ChannelPageViewModel(chan, windowHandle, enterEditMode, exitEditMode);
                model.TrySeedFromCache();
            }

            WindowingService.Current.SetWindowChannel(windowHandle, chan.Id);
            await model.TruncateMessagesAsync();

            ViewModel = model;
            DataContext = ViewModel;

            // TODO: this check should be for the input method, not platform
            if (SystemPlatform.Desktop)
                MessageTextBox.Focus(FocusState.Keyboard);

            while (_channelHistory.Count > 10)
            {
                var oldModel = _channelHistory.ElementAt(0);
                oldModel.Dispose();
                _channelHistory.RemoveAt(0);
            }

            await Load().ConfigureAwait(false);
        }

        internal void FocusTextBox()
        {
            MessageTextBox.Focus();
        }

        protected override void OnNavigatedFrom(NavigationEventArgs e)
        {
            ChannelDrafts.Flush();
            _ = MessageTextBox?.CancelRecordingIfActiveAsync();
            Application.Current.Suspending -= OnSuspending;
            var navigation = SystemNavigationManager.GetForCurrentView();
            navigation.BackRequested -= Navigation_BackRequested;
        }

        private void Page_Loaded(object sender, RoutedEventArgs e)
        {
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

        private async void Navigation_BackRequested(object sender, BackRequestedEventArgs e)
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

                old.Dispose();

                await Load().ConfigureAwait(false);
            }
        }

        private async Task Load()
        {
            ViewModel.LastAccessed = DateTimeOffset.Now;
            ViewModel.CaptureInitialUnreadState();
            if (ViewModel.Messages.Count > 0)
                ViewModel.RefreshUnreadMarker();
            var jump = PendingJumpTarget;
            if (jump.HasValue && jump.Value.ChannelId == ViewModel.Channel.Id)
                PendingJumpTarget = null;
            else
                jump = null;

            var watch = _openWatch;
            _openWatch = null;
            var prepareMs = watch?.Elapsed.TotalMilliseconds ?? 0;
            double syncMs = 0, loadMs = 0;
            try
            {
                if (ViewModel.Channel.Guild?.IsSynced == false)
                    _ = ViewModel.Channel.Guild.SyncAsync();

                var loadStarted = watch?.Elapsed.TotalMilliseconds ?? 0;
                await ViewModel.LoadMessagesAsync().ConfigureAwait(false);
                loadMs = (watch?.Elapsed.TotalMilliseconds ?? 0) - loadStarted;
            }
            catch (Exception ex)
            {
                // TODO: port
                Logger.LogError(ex);
            }

            MessageViewModel jumpTargetVm = null;
            if (jump.HasValue)
            {
                try
                {
                    jumpTargetVm = await ViewModel.LoadAroundMessageAsync(jump.Value.MessageId).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    VoiceDiagnostics.Log("Упоминания: переход к сообщению", ex);
                }
            }

            if (watch != null)
            {
                // the list is drawn once the dispatcher gets to low-priority work: that is when the chat is on screen
                var kind = ViewModel.Channel.Guild == null ? "личный" : "сервер";
                var vm = ViewModel;
                VoiceDiagnostics.SetMemoryContext($"чат {kind} {vm.Channel.Id % 100000}");
                _ = Dispatcher.RunAsync(CoreDispatcherPriority.Low, () =>
                {
                    PerfTimings.Add($"чат ({kind}, {vm.Messages.Count} сообщ.): подготовка {prepareMs:0} мс" +
                                    (syncMs > 0 ? $", синхронизация сервера {syncMs:0} мс" : "") +
                                    $", загрузка сообщений {loadMs:0} мс, память {VoiceDiagnostics.MemoryText()}, до показа", watch.Elapsed.TotalMilliseconds);
                    VoiceDiagnostics.Log("Чат: состав " + DescribeMessages(vm));
                });
            }

            await Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
            {
                ViewModel.RefreshUnreadMarker();
                if (jumpTargetVm != null)
                {
                    MessageList.ScrollIntoView(jumpTargetVm, ScrollIntoViewAlignment.Leading);
                }
                else if (ViewModel.FirstUnreadMessage != null)
                {
                    MessageList.ScrollIntoView(ViewModel.FirstUnreadMessage, ScrollIntoViewAlignment.Leading);
                }
                UpdateJumpToBottomVisibility();
            });

            await JumpListManager.AddToListAsync(_viewModel);
        }

        private void UpdateJumpToBottomVisibility()
        {
            var show = ViewModel?.IsViewingHistoricalWindow == true
                || (_messageScrollViewer != null && (_messageScrollViewer.ScrollableHeight - _messageScrollViewer.VerticalOffset) > 280);
            var next = show ? Visibility.Visible : Visibility.Collapsed;
            if (JumpToBottomButton.Visibility != next)
                JumpToBottomButton.Visibility = next;
        }

        private async void ScrollViewer_ViewChanged(object sender, ScrollViewerViewChangedEventArgs e)
        {
            var scroll = sender as ScrollViewer;
            if (scroll == null)
                return;

            _messageScrollViewer = scroll;
            UpdateJumpToBottomVisibility();

            var window = WindowingService.Current.GetHandle(this);
            if (!WindowingService.Current.IsActive(window))
                return;

            if (!e.IsIntermediate)
            {
                if (scroll.VerticalOffset >= (scroll.ScrollableHeight - scroll.ViewportHeight) && ViewModel.ReadState.Unread != false)
                {
                    var message = ViewModel.Messages.LastOrDefault();
                    if (message != null)
                    {
                        await message.Message.AcknowledgeAsync().ConfigureAwait(false);
                        _ = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () => ViewModel?.DismissUnreadBanner(clearDivider: false));
                    }
                }
                else if (scroll.VerticalOffset <= 150)
                {
                    await ViewModel.LoadMessagesBeforeAsync().ConfigureAwait(false);
                }
            }
        }

        private async void JumpToUnread_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var target = await ViewModel.JumpToUnreadWindowAsync();
                if (target != null)
                    MessageList.ScrollIntoView(target, ScrollIntoViewAlignment.Leading);
                UpdateJumpToBottomVisibility();
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log("Непрочитанное: переход", ex);
            }
        }

        private async void JumpToBottom_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (ViewModel == null)
                    return;

                MessageViewModel target = ViewModel.Messages.LastOrDefault();
                if (ViewModel.IsViewingHistoricalWindow)
                    target = await ViewModel.JumpToLatestAsync();

                if (target != null)
                {
                    MessageList.ScrollIntoView(target, ScrollIntoViewAlignment.Default);
                    if (_messageScrollViewer != null)
                        _messageScrollViewer.ChangeView(null, _messageScrollViewer.ScrollableHeight, null, false);
                }

                JumpToBottomButton.Visibility = Visibility.Collapsed;
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log("Чат: вниз", ex);
            }
        }

        private async void MarkChannelRead_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var last = ViewModel.Messages.LastOrDefault();
                ViewModel.DismissUnreadBanner(clearDivider: true);
                if (last != null)
                    await last.Message.AcknowledgeAsync();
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
            try
            {
                await ViewModel.SendMessageAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // just in case, should realistically never happen
                Logger.LogError(ex);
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
            //var page = this.FindParent<DiscordPage>();
            //if (page != null)
            //{
            //    page.CloseSplitPane();
            //}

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

        private async void MessageTextBox_VoiceMessageRecorded(object sender, (byte[] Ogg, double Seconds, string Waveform) e)
        {
            try
            {
                var client = DiscordManager.Discord;
                await client.SendVoiceMessageAsync(ViewModel.Channel.Id, e.Ogg, e.Seconds, e.Waveform);
                VoiceDiagnostics.Log($"Голосовое: отправлено, {e.Seconds:0.0} с, {e.Ogg.Length / 1024} КБ");
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log("Голосовое: отправка", ex);
                await UIUtilities.ShowErrorDialogAsync(Loc.T("Voice_SendFailedTitle"), Loc.T("Voice_SendFailed"));
            }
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
