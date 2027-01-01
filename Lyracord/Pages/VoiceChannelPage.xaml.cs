using System;
using System.Linq;
using DSharpPlus.Entities;
using Unicord.Universal.Extensions;
using Unicord.Universal.Models;
using Unicord.Universal.Models.Voice;
using Unicord.Universal.Pages.Subpages;
using Unicord.Universal.Services;
using Windows.UI.Core;
using Windows.UI.Input;
using Windows.UI.Popups;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Controls.Primitives;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Navigation;

namespace Unicord.Universal.Pages
{
    /// <summary>
    /// Voice and video call view: one tile per person (green frame while speaking, camera badge while streaming)
    /// plus a stage for remote/local H.264 video and its own toolbar.
    /// </summary>
    public sealed partial class VoiceChannelPage : Page
    {
        private VoiceCallViewModel _model;
        private VoiceConnectionModel _subscribedVoice;
        private RemoteVideoPlayer _remoteVideoPlayer;
        private CameraVideoSender _boundCameraSender;
        private ulong _focusedRemoteUserId;
        private ulong _volumeUserId;
        private bool _updatingVideoToggle;
        private bool _updatingScreenShareToggle;
        private int _screenShareHoldTick;
        private bool _updatingVolumeSlider;
        private bool _isVideoFullscreen;

        public VoiceChannelPage()
        {
            InitializeComponent();
            ToolTipService.SetToolTip(BackButton, Loc.T("Voice_Back"));
            ToolTipService.SetToolTip(FlipCameraButton, Loc.T("Voice_SwitchCamera"));
            ToolTipService.SetToolTip(CameraToggle, Loc.T("Voice_Camera"));
            ToolTipService.SetToolTip(ScreenShareToggle, Loc.T("Voice_ScreenShare"));
            ToolTipService.SetToolTip(MuteToggle, Loc.T("Voice_Microphone"));
            ToolTipService.SetToolTip(DeafenToggle, Loc.T("Voice_Sound"));
            ToolTipService.SetToolTip(VoiceSettingsButton, Loc.T("Voice_Settings"));
            ToolTipService.SetToolTip(DisconnectButton, Loc.T("Voice_Disconnect"));
            ToolTipService.SetToolTip(VideoFullscreenButton, Loc.T("Voice_VideoFullscreen"));
            RemoteVideoConnectingText.Text = Loc.T("Voice_VideoConnecting");
            ScreenShareLiveBadgeText.Text = Loc.T("Voice_ScreenShareLive");
            StopScreenShareButton.Content = Loc.T("Voice_ScreenShareStop");
            ToolTipService.SetToolTip(ScreenShareRotateButton, Loc.T("Voice_ScreenShareRotate"));
            UserVolumeLabelText.Text = Loc.T("Voice_UserVolume");
            UserVolumeMuteButton.Content = Loc.T("Voice_UserVolumeMute");
            UserVolumeResetButton.Content = Loc.T("Voice_UserVolumeReset");
        }

        private static VoiceConnectionModel CurrentVoice =>
            (Window.Current.Content.FindChild<DiscordPage>()?.DataContext as DiscordPageViewModel)?.VoiceModel;

        protected override void OnNavigatedTo(NavigationEventArgs e)
        {
            base.OnNavigatedTo(e);
            MetroTransitions.PageIn(this, e.NavigationMode);
            SystemNavigationManager.GetForCurrentView().BackRequested += OnBackRequested;
            if (!(e.Parameter is DiscordChannel channel))
                return;

            _model?.Dispose();
            _model = new VoiceCallViewModel(channel);
            _model.Tiles.CollectionChanged += OnTilesCollectionChanged;
            TitleText.Text = _model.Title;
            TilesView.ItemsSource = _model.Tiles;

            _remoteVideoPlayer?.Dispose();
            _remoteVideoPlayer = new RemoteVideoPlayer(Dispatcher, RemoteVideoElement);
            _remoteVideoPlayer.FirstFrameRendered += OnRemoteFirstFrameRendered;
            _focusedRemoteUserId = 0;
            _isVideoFullscreen = false;

            UpdateSubtitle();
            UpdateTileSize(TilesView.ActualWidth);
            SyncToggles();
            AttachVoiceSubscriptions();
            UpdateVideoStage();
        }

        protected override void OnNavigatedFrom(NavigationEventArgs e)
        {
            base.OnNavigatedFrom(e);
            SystemNavigationManager.GetForCurrentView().BackRequested -= OnBackRequested;
            CloseUserVolumeOverlay();
            DetachVoiceSubscriptions();

            var cam = _boundCameraSender;
            _boundCameraSender = null;
            if (cam != null)
            {
                cam.PreviewStateChanged -= OnCameraPreviewStateChanged;
                _ = cam.DetachPreviewAsync(LocalPreviewElement);
            }

            if (_remoteVideoPlayer != null)
            {
                _remoteVideoPlayer.FirstFrameRendered -= OnRemoteFirstFrameRendered;
                _remoteVideoPlayer.Dispose();
                _remoteVideoPlayer = null;
            }

            if (_model != null)
            {
                _model.Tiles.CollectionChanged -= OnTilesCollectionChanged;
                _model.Dispose();
                _model = null;
            }
        }

        private void OnTilesCollectionChanged(object sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
        {
            UpdateSubtitle();
            UpdateVideoStage();
        }

        private void UpdateSubtitle()
        {
            var channel = _model?.Channel;
            if (channel == null)
            {
                SubtitleText.Visibility = Visibility.Collapsed;
                return;
            }

            var personCount = 0;
            foreach (var tile in _model.Tiles)
            {
                if (!tile.IsStream)
                    personCount++;
            }

            if (channel.Guild == null)
            {
                SubtitleText.Text = personCount <= 1
                    ? Loc.T("Voice_WaitingForPeer")
                    : Loc.Plural("People", personCount);
                SubtitleText.Visibility = Visibility.Visible;
            }
            else
            {
                SubtitleText.Text = Loc.Plural("People", Math.Max(1, personCount));
                SubtitleText.Visibility = Visibility.Visible;
            }
        }

        private void AttachVoiceSubscriptions()
        {
            DetachVoiceSubscriptions();
            AudioRouteButton.Visibility = VoiceConnectionModel.IsAudioRoutingSupported
                ? Visibility.Visible
                : Visibility.Collapsed;

            _subscribedVoice = CurrentVoice;
            if (_subscribedVoice != null)
            {
                _subscribedVoice.AudioRoutingChanged += OnAudioRoutingChanged;
                _subscribedVoice.VideoStateChanged += OnVoiceVideoStateChanged;
                _subscribedVoice.RemoteVideoChanged += OnVoiceRemoteVideoChanged;
                _subscribedVoice.ScreenShareStateChanged += OnVoiceScreenShareStateChanged;
            }
            UpdateAudioRouteButton();
            UpdateScreenShareBanner();
        }

        private void DetachVoiceSubscriptions()
        {
            if (_subscribedVoice != null)
            {
                _subscribedVoice.AudioRoutingChanged -= OnAudioRoutingChanged;
                _subscribedVoice.VideoStateChanged -= OnVoiceVideoStateChanged;
                _subscribedVoice.RemoteVideoChanged -= OnVoiceRemoteVideoChanged;
                _subscribedVoice.ScreenShareStateChanged -= OnVoiceScreenShareStateChanged;
                _subscribedVoice = null;
            }
        }

        private void OnAudioRoutingChanged(object sender, EventArgs e)
        {
            _ = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, UpdateAudioRouteButton);
        }

        private void OnVoiceVideoStateChanged(object sender, EventArgs e)
        {
            _ = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, UpdateVideoStage);
        }

        private void OnVoiceScreenShareStateChanged(object sender, EventArgs e)
        {
            _ = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
            {
                SyncToggles();
                UpdateScreenShareBanner();
            });
        }

        private void OnVoiceRemoteVideoChanged(object sender, ulong userId)
        {
            _ = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
            {
                if (_focusedRemoteUserId == 0 && (CurrentVoice?.GetRemoteVideoFeed(userId) != null))
                    _focusedRemoteUserId = userId;
                UpdateVideoStage();
            });
        }

        private void OnCameraPreviewStateChanged(object sender, EventArgs e)
        {
            _ = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, UpdateVideoStage);
        }

        private void OnRemoteFirstFrameRendered(object sender, ulong userId)
        {
            if (_focusedRemoteUserId == userId)
                RemoteVideoConnectingPanel.Visibility = Visibility.Collapsed;
        }

        private void UpdateAudioRouteButton()
        {
            if (!VoiceConnectionModel.IsAudioRoutingSupported)
                return;

            var voice = _subscribedVoice ?? CurrentVoice;
            var route = voice?.CurrentAudioRoute ?? CallAudioRoute.Speakerphone;
            switch (route)
            {
                case CallAudioRoute.Earpiece:
                    AudioRouteIcon.Glyph = "\uE717";
                    ToolTipService.SetToolTip(AudioRouteButton, Loc.T("Voice_AudioEarpiece"));
                    break;
                case CallAudioRoute.Headset:
                    AudioRouteIcon.Glyph = "\uE7F6";
                    ToolTipService.SetToolTip(AudioRouteButton, Loc.T("Voice_AudioHeadset"));
                    break;
                case CallAudioRoute.Bluetooth:
                    AudioRouteIcon.Glyph = "\uE702";
                    ToolTipService.SetToolTip(AudioRouteButton, Loc.T("Voice_AudioBluetooth"));
                    break;
                default:
                    AudioRouteIcon.Glyph = "\uE767";
                    ToolTipService.SetToolTip(AudioRouteButton, Loc.T("Voice_AudioSpeaker"));
                    break;
            }
        }

        private void AudioRoute_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var voice = CurrentVoice;
                if (voice != null && _subscribedVoice != voice)
                    AttachVoiceSubscriptions();
                voice?.CycleAudioRoute();
                UpdateAudioRouteButton();
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log("Плитки: переключение звука", ex);
            }
        }

        private void SyncToggles()
        {
            var voice = CurrentVoice;
            MuteToggle.IsChecked = voice?.Muted ?? false;
            DeafenToggle.IsChecked = voice?.Deafened ?? false;

            _updatingVideoToggle = true;
            try
            {
                CameraToggle.IsChecked = voice?.VideoEnabled ?? false;
            }
            finally
            {
                _updatingVideoToggle = false;
            }

            _updatingScreenShareToggle = true;
            try
            {
                ScreenShareToggle.IsChecked = voice?.ScreenShareEnabled ?? false;
            }
            finally
            {
                _updatingScreenShareToggle = false;
            }
        }

        private void UpdateScreenShareBanner()
        {
            var voice = CurrentVoice;
            if (voice?.ScreenShareEnabled == true)
            {
                var res = voice.ScreenShareResolution;
                ScreenShareBannerText.Text = string.IsNullOrEmpty(res)
                    ? Loc.T("Voice_ScreenShareActive")
                    : $"{Loc.T("Voice_ScreenShareActive")} · {res}";

                if (voice.ScreenShareAudioActive)
                {
                    ScreenShareAudioButton.Visibility = Visibility.Visible;
                    var muted = voice.ScreenShareAudioMuted;
                    ScreenShareAudioIcon.Glyph = muted ? "\uE74F" : "\uE767";
                    ToolTipService.SetToolTip(ScreenShareAudioButton,
                        Loc.T(muted ? "Voice_ScreenShareAudioUnmute" : "Voice_ScreenShareAudioMute"));
                }
                else
                {
                    ScreenShareAudioButton.Visibility = Visibility.Collapsed;
                }

                ScreenShareRotateButton.Visibility = Visibility.Visible;
                ScreenShareBanner.Visibility = Visibility.Visible;
            }
            else
            {
                ScreenShareRotateButton.Visibility = Visibility.Collapsed;
                ScreenShareAudioButton.Visibility = Visibility.Collapsed;
                ScreenShareBanner.Visibility = Visibility.Collapsed;
            }
        }

        private void UpdateVideoStage()
        {
            if (_model == null)
                return; // a queued native callback can arrive after OnNavigatedFrom
            var voice = CurrentVoice;
            if (voice != null && _subscribedVoice != voice)
                AttachVoiceSubscriptions();

            SyncToggles();

            var localOn = voice?.VideoEnabled == true;
            var camSender = localOn ? voice.CameraSender : null;

            if (!ReferenceEquals(camSender, _boundCameraSender))
            {
                var prev = _boundCameraSender;
                _boundCameraSender = camSender;
                if (prev != null)
                {
                    prev.PreviewStateChanged -= OnCameraPreviewStateChanged;
                    _ = prev.DetachPreviewAsync(LocalPreviewElement);
                }

                if (camSender != null)
                {
                    camSender.PreviewStateChanged += OnCameraPreviewStateChanged;
                    _ = camSender.AttachPreviewAsync(LocalPreviewElement);
                }
            }

            FlipCameraButton.Visibility = (localOn && camSender?.CanSwitchCamera == true)
                ? Visibility.Visible
                : Visibility.Collapsed;
            LocalPreviewMirror.ScaleX = (camSender?.IsFrontCamera == true) ? -1 : 1;

            var remoteIds = voice?.ActiveRemoteVideoUserIds;
            if (_focusedRemoteUserId != 0 && (remoteIds == null || !remoteIds.Contains(_focusedRemoteUserId)))
                _focusedRemoteUserId = 0;
            if (_focusedRemoteUserId == 0 && remoteIds != null && remoteIds.Count > 0)
                _focusedRemoteUserId = remoteIds.First();

            var remoteFeed = _focusedRemoteUserId != 0 ? voice.GetRemoteVideoFeed(_focusedRemoteUserId) : null;
            var hasRemote = remoteFeed != null;

            if (!localOn && !hasRemote)
            {
                _isVideoFullscreen = false;
                VideoStageRow.Height = GridLength.Auto;
                TilesRow.Height = new GridLength(1, GridUnitType.Star);
                VideoStage.Visibility = Visibility.Collapsed;
                LocalPreviewContainer.Visibility = Visibility.Collapsed;
                RemoteVideoElement.Visibility = Visibility.Collapsed;
                RemoteVideoConnectingPanel.Visibility = Visibility.Collapsed;
                RemoteVideoNameChip.Visibility = Visibility.Collapsed;
                _remoteVideoPlayer?.Detach();
                return;
            }

            VideoStage.Visibility = Visibility.Visible;
            VideoStageRow.Height = _isVideoFullscreen ? new GridLength(1, GridUnitType.Star) : GridLength.Auto;
            TilesRow.Height = _isVideoFullscreen ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
            VideoStage.Height = _isVideoFullscreen ? double.NaN : 260;
            VideoFullscreenIcon.Glyph = _isVideoFullscreen ? "\uE73F" : "\uE740";

            if (hasRemote)
            {
                RemoteVideoElement.Visibility = Visibility.Visible;
                if (_remoteVideoPlayer != null && !_remoteVideoPlayer.IsAttachedTo(remoteFeed))
                {
                    RemoteVideoConnectingPanel.Visibility = Visibility.Visible;
                    _remoteVideoPlayer.Attach(remoteFeed, voice.RequestRemoteVideoKeyFrame);
                }

                var tile = _model?.Tiles?.FirstOrDefault(t => !t.IsStream && t.Member.UserId == _focusedRemoteUserId);
                RemoteVideoNameText.Text = tile?.Member?.DisplayName ?? _focusedRemoteUserId.ToString();
                RemoteVideoNameChip.Visibility = Visibility.Visible;
            }
            else
            {
                _remoteVideoPlayer?.Detach();
                RemoteVideoElement.Visibility = Visibility.Collapsed;
                RemoteVideoConnectingPanel.Visibility = Visibility.Collapsed;
                RemoteVideoNameChip.Visibility = Visibility.Collapsed;
            }

            if (localOn)
            {
                LocalPreviewContainer.Visibility = Visibility.Visible;
                if (hasRemote)
                {
                    LocalPreviewContainer.Width = 108;
                    LocalPreviewContainer.Height = 144;
                    LocalPreviewContainer.HorizontalAlignment = HorizontalAlignment.Right;
                    LocalPreviewContainer.VerticalAlignment = VerticalAlignment.Bottom;
                    LocalPreviewContainer.Margin = new Thickness(0, 0, 8, 8);
                    LocalPreviewContainer.BorderThickness = new Thickness(2);
                }
                else
                {
                    LocalPreviewContainer.Width = double.NaN;
                    LocalPreviewContainer.Height = double.NaN;
                    LocalPreviewContainer.HorizontalAlignment = HorizontalAlignment.Stretch;
                    LocalPreviewContainer.VerticalAlignment = VerticalAlignment.Stretch;
                    LocalPreviewContainer.Margin = new Thickness(0);
                    LocalPreviewContainer.BorderThickness = new Thickness(0);
                }
            }
            else
            {
                LocalPreviewContainer.Visibility = Visibility.Collapsed;
            }
        }

        private async void Camera_Click(object sender, RoutedEventArgs e)
        {
            if (_updatingVideoToggle)
                return;

            var wantOn = CameraToggle.IsChecked == true;
            var voice = CurrentVoice;
            if (voice == null)
            {
                SyncToggles();
                return;
            }

            if (wantOn && !voice.IsInAppVoiceActive)
            {
                SyncToggles();
                try
                {
                    await new MessageDialog(Loc.T("Voice_VideoUnsupportedPc"), Loc.T("Voice_Camera")).ShowAsync();
                }
                catch { }
                return;
            }

            CameraToggle.IsEnabled = false;
            try
            {
                await voice.SetVideoEnabledAsync(wantOn);
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log("Видео: ошибка включения камеры", ex);
                try
                {
                    await new MessageDialog(string.Format(Loc.T("Voice_CameraError"), ex.Message), Loc.T("Voice_Camera")).ShowAsync();
                }
                catch { }
            }
            finally
            {
                CameraToggle.IsEnabled = true;
                UpdateVideoStage();
            }
        }

        private async void ScreenShare_Click(object sender, RoutedEventArgs e)
        {
            if (_updatingScreenShareToggle)
                return;

            if (_screenShareHoldTick != 0 && unchecked((uint)(Environment.TickCount - _screenShareHoldTick)) < 800u)
            {
                _screenShareHoldTick = 0;
                SyncToggles();
                return;
            }
            _screenShareHoldTick = 0;

            var wantOn = ScreenShareToggle.IsChecked == true;
            await ToggleScreenShareAsync(wantOn);
        }

        private void ScreenShare_Holding(object sender, HoldingRoutedEventArgs e)
        {
            if (e.HoldingState != HoldingState.Started)
                return;
            e.Handled = true;
            _screenShareHoldTick = Environment.TickCount;
            ShowScreenShareQualityFlyout(ScreenShareToggle);
        }

        private void ScreenShare_RightTapped(object sender, RightTappedRoutedEventArgs e)
        {
            e.Handled = true;
            ShowScreenShareQualityFlyout(ScreenShareToggle);
        }

        private void ShowScreenShareQualityFlyout(FrameworkElement anchor)
        {
            var flyout = new MenuFlyout();
            var curRes = ScreenShareSettings.MaxLongEdge;
            var curFps = ScreenShareSettings.Fps;

            void AddPreset(uint edge, uint fps, string label)
            {
                var selected = curRes == edge && curFps == fps;
                var item = new MenuFlyoutItem { Text = selected ? "● " + label : label };
                item.Click += (s, a) =>
                {
                    ScreenShareSettings.MaxLongEdge = edge;
                    ScreenShareSettings.Fps = fps;
                    VoiceDiagnostics.Log($"Экран LIVE: выбрано качество {edge}@{fps}fps");
                };
                flyout.Items.Add(item);
            }

            AddPreset(480u, 15u, "480 · 15 FPS");
            AddPreset(768u, 30u, "768 · 30 FPS");
            AddPreset(960u, 30u, "960 · 30 FPS");
            AddPreset(1280u, 15u, "720p (1280) · 15 FPS");
            AddPreset(1280u, 30u, "720p (1280) · 30 FPS");
            AddPreset(1920u, 15u, "1080p (1920) · 15 FPS");

            if (CurrentVoice?.ScreenShareEnabled == true)
            {
                flyout.Items.Add(new MenuFlyoutSeparator());
                flyout.Items.Add(new MenuFlyoutItem
                {
                    Text = Loc.T("Voice_ScreenShareQualityHint"),
                    IsEnabled = false
                });
            }

            flyout.ShowAt(anchor);
        }

        private async void StopScreenShare_Click(object sender, RoutedEventArgs e)
        {
            await ToggleScreenShareAsync(false);
        }

        private void ScreenShareAudio_Click(object sender, RoutedEventArgs e)
        {
            var voice = CurrentVoice;
            if (voice == null)
                return;
            voice.ScreenShareAudioMuted = !voice.ScreenShareAudioMuted;
            UpdateScreenShareBanner();
        }

        private void ScreenShareRotate_Click(object sender, RoutedEventArgs e)
        {
            var voice = CurrentVoice;
            if (voice == null)
                return;

            var flyout = new MenuFlyout();
            var current = voice.ScreenShareRotationMode;

            void AddOption(int mode, string label)
            {
                var item = new MenuFlyoutItem { Text = current == mode ? "● " + label : label };
                item.Click += (s, a) =>
                {
                    voice.ScreenShareRotationMode = mode;
                    UpdateScreenShareBanner();
                };
                flyout.Items.Add(item);
            }

            AddOption(-1, Loc.T("Voice_ScreenShareRotAuto"));
            AddOption(0, Loc.T("Voice_ScreenShareRotPortrait"));
            AddOption(270, Loc.T("Voice_ScreenShareRotLandLeft"));
            AddOption(90, Loc.T("Voice_ScreenShareRotLandRight"));

            flyout.ShowAt(ScreenShareRotateButton);
        }

        private async System.Threading.Tasks.Task ToggleScreenShareAsync(bool wantOn)
        {
            var voice = CurrentVoice;
            if (voice == null)
            {
                SyncToggles();
                UpdateScreenShareBanner();
                return;
            }

            ScreenShareToggle.IsEnabled = false;
            StopScreenShareButton.IsEnabled = false;
            try
            {
                await voice.SetScreenShareEnabledAsync(wantOn);
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log("Экран LIVE: ошибка переключения", ex);
                try
                {
                    await new MessageDialog(string.Format(Loc.T("Voice_ScreenShareError"), ex.Message), Loc.T("Voice_ScreenShare")).ShowAsync();
                }
                catch { }
            }
            finally
            {
                ScreenShareToggle.IsEnabled = true;
                StopScreenShareButton.IsEnabled = true;
                SyncToggles();
                UpdateScreenShareBanner();
            }
        }

        private async void FlipCamera_Click(object sender, RoutedEventArgs e)
        {
            var voice = CurrentVoice;
            if (voice == null)
                return;

            FlipCameraButton.IsEnabled = false;
            try
            {
                await voice.SwitchCameraAsync();
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log("Видео: переключение камеры", ex);
            }
            finally
            {
                FlipCameraButton.IsEnabled = true;
                UpdateVideoStage();
            }
        }

        private void LocalPreviewContainer_Tapped(object sender, TappedRoutedEventArgs e)
        {
            if (CurrentVoice?.CanSwitchCamera == true)
                FlipCamera_Click(sender, null);
        }

        private void VideoFullscreen_Click(object sender, RoutedEventArgs e)
        {
            _isVideoFullscreen = !_isVideoFullscreen;
            UpdateVideoStage();
        }

        // Hardware/system back must leave this page, not close the app (the navigation service's own stack
        // does not know about it).
        private void OnBackRequested(object sender, BackRequestedEventArgs e)
        {
            if (e.Handled)
                return;
            if (UserVolumeOverlay.Visibility == Visibility.Visible)
            {
                e.Handled = true;
                CloseUserVolumeOverlay();
                return;
            }
            e.Handled = true;
            GoBack();
        }

        private void Back_Click(object sender, RoutedEventArgs e) => GoBack();

        private void GoBack()
        {
            if (Frame == null)
                return;
            if (Frame.CanGoBack)
                Frame.GoBack();
            else if (Themes.ThemeResources.LoadedTheme == AppTheme.OLED)
                Frame.Navigate(typeof(HubPage));
            else
                Frame.Navigate(typeof(FriendsPage));
        }

        private void Mute_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var voice = CurrentVoice;
                VoiceDiagnostics.Log($"Плитки: нажат микрофон (подключение {(voice != null ? "есть" : "нет")})");
                if (voice != null)
                    voice.Muted = MuteToggle.IsChecked == true;
                SyncToggles();
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log("Плитки: микрофон", ex);
            }
        }

        private void Deafen_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var voice = CurrentVoice;
                VoiceDiagnostics.Log($"Плитки: нажат звук (подключение {(voice != null ? "есть" : "нет")})");
                if (voice != null)
                    voice.Deafened = DeafenToggle.IsChecked == true;
                SyncToggles();
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log("Плитки: звук", ex);
            }
        }

        /// <summary>
        /// The voice channel's own text chat: the channel list joins the call on tap and the navigation service turns
        /// voice channels away, so the chat was unreachable. The channel page reads and sends its messages as usual;
        /// Back returns to the call.
        /// </summary>
        private async void VoiceChat_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var channel = _model?.Channel;
                if (channel == null || Frame == null)
                    return;
                VoiceDiagnostics.Log("Плитки: открываю чат голосового канала");
                await DiscordNavigationService.OpenChatAsync(Frame, channel);
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log("Плитки: чат голосового канала", ex);
            }
        }

        private async void Settings_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                VoiceDiagnostics.Log("Плитки: открываю настройки голоса");
                await SettingsService.GetForCurrentView().OpenAsync(SettingsPageType.Voice);
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log("Плитки: настройки", ex);
            }
        }

        private async void Disconnect_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                DisconnectButton.IsEnabled = false;
                var voice = CurrentVoice;
                VoiceDiagnostics.Log($"Плитки: нажато отключение (подключение {(voice != null ? "есть" : "нет")})");
                if (voice != null)
                    await voice.DisconnectAsync();
                GoBack();
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log("Плитки: отключение", ex);
                DisconnectButton.IsEnabled = true;
            }
        }

        private void TilesView_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateTileSize(e.NewSize.Width);

        // Tapping a person opens their profile (banner, badges, bio); stream tiles have their own "watch" button.
        private async void TilesView_ItemClick(object sender, ItemClickEventArgs e)
        {
            try
            {
                if (UserVolumeOverlay.Visibility == Visibility.Visible)
                    return;
                if (!(e.ClickedItem is VoiceTile tile) || tile.IsStream || tile.Member.UserId == 0)
                    return;

                var voice = CurrentVoice;
                if (voice != null && voice.GetRemoteVideoFeed(tile.Member.UserId) != null)
                {
                    _focusedRemoteUserId = tile.Member.UserId;
                    UpdateVideoStage();
                    return;
                }

                var guildId = _model?.Channel?.Guild?.Id;
                var user = new Models.User.UserViewModel(tile.Member.UserId, guildId);
                await OverlayService.GetForCurrentView().ShowOverlayAsync<Overlay.UserInfoOverlayPage>(user);
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log("Плитки: профиль", ex);
            }
        }

        private void Tile_Holding(object sender, HoldingRoutedEventArgs e)
        {
            if (e.HoldingState != HoldingState.Started)
                return;
            e.Handled = true;
            if ((sender as FrameworkElement)?.DataContext is VoiceTile tile)
                OpenUserVolumeOverlay(tile);
        }

        private void Tile_RightTapped(object sender, RightTappedRoutedEventArgs e)
        {
            e.Handled = true;
            if ((sender as FrameworkElement)?.DataContext is VoiceTile tile)
                OpenUserVolumeOverlay(tile);
        }

        private void OpenUserVolumeOverlay(VoiceTile tile)
        {
            if (tile == null || tile.IsStream || tile.Member.UserId == 0)
                return;
            if (tile.Member.UserId == DiscordManager.Discord?.CurrentUser?.Id)
                return;

            var voice = CurrentVoice;
            if (voice == null)
                return;

            _volumeUserId = tile.Member.UserId;
            var pct = voice.GetUserVolumePercent(_volumeUserId);
            UserVolumeNameText.Text = tile.Member.DisplayName ?? _volumeUserId.ToString();
            UserVolumePercentText.Text = $"{pct}%";

            _updatingVolumeSlider = true;
            try
            {
                UserVolumeSlider.Value = pct;
            }
            finally
            {
                _updatingVolumeSlider = false;
            }

            UserVolumeOverlay.Visibility = Visibility.Visible;
        }

        private void CloseUserVolumeOverlay()
        {
            _volumeUserId = 0;
            UserVolumeOverlay.Visibility = Visibility.Collapsed;
        }

        private void UserVolumeSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
        {
            if (_updatingVolumeSlider || _volumeUserId == 0)
                return;

            var pct = (int)Math.Round(e.NewValue);
            UserVolumePercentText.Text = $"{pct}%";
            CurrentVoice?.SetUserVolumePercent(_volumeUserId, pct);
        }

        private void UserVolumeMute_Click(object sender, RoutedEventArgs e)
        {
            UserVolumeSlider.Value = 0;
        }

        private void UserVolumeReset_Click(object sender, RoutedEventArgs e)
        {
            UserVolumeSlider.Value = 100;
        }

        private void UserVolumeClose_Click(object sender, RoutedEventArgs e) => CloseUserVolumeOverlay();
        private void UserVolumeBackdrop_Tapped(object sender, TappedRoutedEventArgs e) => CloseUserVolumeOverlay();

        // As many 16:9 columns as fit at >= 300 px (one column on a phone), filling the width.
        private void UpdateTileSize(double width)
        {
            if (width <= 0 || !(TilesView.ItemsPanelRoot is ItemsWrapGrid grid))
                return;

            var available = width - 24 - 8; // view padding + scrollbar room
            var columns = Math.Max(1, (int)(available / 300));
            var tileWidth = Math.Floor(available / columns) - 8; // item margin
            grid.ItemWidth = tileWidth + 8;
            grid.ItemHeight = Math.Floor(tileWidth * 9 / 16) + 8;
        }
    }
}
