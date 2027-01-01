using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DSharpPlus;
using DSharpPlus.Entities;
using Unicord.Universal.Extensions;
using Unicord.Universal.Models.Emoji;
using Unicord.Universal.Services;
using WamWooWam.Core;
using Windows.System;
using Windows.UI;
using Windows.UI.Core;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Controls.Primitives;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;

namespace Unicord.Universal.Controls
{
    public class DiscordEntityTemplateSelector : DataTemplateSelector
    {
        public DataTemplate UserTemplate { get; set; }
        public DataTemplate RoleTemplate { get; set; }
        public DataTemplate ChannelTemplate { get; set; }
        public DataTemplate EmojiTemplate { get; set; }
        public DataTemplate EmoteTemplate { get; set; }
        public DataTemplate SlashCommandTemplate { get; set; }

        protected override DataTemplate SelectTemplateCore(object item)
        {
            switch (item)
            {
                case DiscordUser user:
                    return UserTemplate;
                case DiscordRole role:
                    return RoleTemplate;
                case DiscordChannel channel:
                    return ChannelTemplate;
                case SlashCommandInfo _:
                    return SlashCommandTemplate;
                case DiscordEmoji emoji:
                    if (emoji.Id != 0)
                        return EmoteTemplate;
                    else
                        return EmojiTemplate;
                default:
                    return null;
            }
        }
    }

    public sealed class MessageTextBox : Control
    {
        private CoreWindow _coreWindow;
        private Border _inputBorder;
        private AutoSuggestBox _suggestBox;
        private TextBox _textBox;
        private Button _uploadButton;
        private ToggleButton _emoteButton;
        private Button _sendButton;
        private Button _submitButton;
        private Button _cancelButton;
        private Flyout _emoteFlyout;
        private EmotePicker _emotePicker;
        private List<DiscordEmoji> _emoji;
        private bool _shouldFixSelection;
        private bool _textBoxFocused;
        private int _index = -1;
        private int _length = -1;

        #region Depdendency Properties

        public string Text
        {
            get => (string)GetValue(TextProperty);
            set => SetValue(TextProperty, value);
        }

        public static readonly DependencyProperty TextProperty =
            DependencyProperty.Register("Text", typeof(string), typeof(MessageTextBox), new PropertyMetadata(null, OnTextChanged));

        public string PlaceholderText
        {
            get => (string)GetValue(PlaceholderTextProperty);
            set => SetValue(PlaceholderTextProperty, value);
        }

        public static readonly DependencyProperty PlaceholderTextProperty =
            DependencyProperty.Register("PlaceholderText", typeof(string), typeof(MessageTextBox), new PropertyMetadata(""));

        public DiscordChannel Channel
        {
            get => (DiscordChannel)GetValue(ChannelProperty);
            set => SetValue(ChannelProperty, value);
        }

        public static readonly DependencyProperty ChannelProperty =
            DependencyProperty.Register("Channel", typeof(DiscordChannel), typeof(MessageTextBox), new PropertyMetadata(null));

        public DiscordUser CurrentUser
        {
            get => (DiscordUser)GetValue(CurrentUserProperty);
            set => SetValue(CurrentUserProperty, value);
        }

        public static readonly DependencyProperty CurrentUserProperty =
            DependencyProperty.Register("CurrentUser", typeof(DiscordUser), typeof(MessageTextBox), new PropertyMetadata(null));

        public bool SendButtonEnabled
        {
            get => (bool)GetValue(SendButtonEnabledProperty);
            set => SetValue(SendButtonEnabledProperty, value);
        }

        public static readonly DependencyProperty SendButtonEnabledProperty =
            DependencyProperty.Register("SendButtonEnabled", typeof(bool), typeof(MessageTextBox), new PropertyMetadata(true));

        public Visibility SendButtonVisibility
        {
            get => (Visibility)GetValue(SendButtonVisibilityProperty);
            set => SetValue(SendButtonVisibilityProperty, value);
        }
        public static readonly DependencyProperty SendButtonVisibilityProperty =
            DependencyProperty.Register("SendButtonVisibility", typeof(Visibility), typeof(MessageTextBox), new PropertyMetadata(Visibility.Visible));

        public bool SubmitButtonEnabled
        {
            get => (bool)GetValue(SubmitButtonEnabledProperty);
            set => SetValue(SubmitButtonEnabledProperty, value);
        }

        public static readonly DependencyProperty SubmitButtonEnabledProperty =
            DependencyProperty.Register("SubmitButtonEnabled", typeof(bool), typeof(MessageTextBox), new PropertyMetadata(true));

        public Visibility SubmitButtonVisibility
        {
            get => (Visibility)GetValue(SubmitButtonVisibilityProperty);
            set => SetValue(SubmitButtonVisibilityProperty, value);
        }
        public static readonly DependencyProperty SubmitButtonVisibilityProperty =
            DependencyProperty.Register("SubmitButtonVisibility", typeof(Visibility), typeof(MessageTextBox), new PropertyMetadata(Visibility.Collapsed));

        public bool CancelButtonEnabled
        {
            get => (bool)GetValue(CancelButtonEnabledProperty);
            set => SetValue(CancelButtonEnabledProperty, value);
        }

        public static readonly DependencyProperty CancelButtonEnabledProperty =
            DependencyProperty.Register("CancelButtonEnabled", typeof(bool), typeof(MessageTextBox), new PropertyMetadata(true));

        public Visibility CancelButtonVisibility
        {
            get => (Visibility)GetValue(CancelButtonVisibilityProperty);
            set => SetValue(CancelButtonVisibilityProperty, value);
        }
        public static readonly DependencyProperty CancelButtonVisibilityProperty =
            DependencyProperty.Register("CancelButtonVisibility", typeof(Visibility), typeof(MessageTextBox), new PropertyMetadata(Visibility.Collapsed));

        public Visibility UploadButtonVisibility
        {
            get => (Visibility)GetValue(UploadButtonVisibilityProperty);
            set => SetValue(UploadButtonVisibilityProperty, value);
        }
        public static readonly DependencyProperty UploadButtonVisibilityProperty =
            DependencyProperty.Register("UploadButtonVisibility", typeof(Visibility), typeof(MessageTextBox), new PropertyMetadata(Visibility.Collapsed));

        private bool _hasLoaded = false;

        #endregion

        public event EventHandler<string> SendInvoked;
        public event EventHandler<string> SubmitInvoked;
        public event EventHandler CancelInvoked;
        public event EventHandler EditInvoked;
        public event EventHandler UploadInvoked;
        public event EventHandler ShouldSendTyping;
        public event EventHandler<DiscordGifItem> GifPicked;
        public event EventHandler<DiscordMessageSticker> StickerPicked;

        public event TextControlPasteEventHandler Paste;

        public MessageTextBox()
        {
            this.DefaultStyleKey = typeof(MessageTextBox);
            this.Loaded += OnLoaded;
            this.Unloaded += (sender, args) => { _ = CancelRecordingIfActiveAsync(); };
        }

        public void AppendText(string text, bool focus = true)
        {
            _shouldFixSelection = true;
            Text = AppendText(Text, text);

            if (focus)
            {
                Focus(FocusState.Programmatic);
            }
        }

        public void AppendObject(object item, bool focus = true)
        {
            _shouldFixSelection = true;
            Text = AppendObject(Text, item);

            if (focus)
            {
                Focus(FocusState.Programmatic);
            }
        }

        public new void Focus(FocusState state = FocusState.Keyboard)
        {
            if (_textBox != null)
            {
                _textBox.Focus(state);
                _textBox.SelectionStart = Text.Length;
            }
        }

        public void Clear()
        {
            if (_suggestBox != null)
            {
                _suggestBox.Text = "";
                _suggestBox.ItemsSource = null;
            }

            Text = "";
        }

        protected override void OnApplyTemplate()
        {
            _coreWindow = Window.Current.CoreWindow;
        }

        //
        // the fact i have to do this is fucking sickening microsoft
        //
        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            if (_hasLoaded)
                return;

            _hasLoaded = true;

            _emoji = null;

            _inputBorder = this.FindChild<Border>("PART_InputBorder");

            _suggestBox = this.FindChild<AutoSuggestBox>("PART_TextBox");
            _suggestBox.TextChanged += OnSuggestionBoxTextChanged;
            _suggestBox.SuggestionChosen += OnSuggestBoxSuggestionChosen;
            _suggestBox.QuerySubmitted += OnSuggestBoxQuerySubmitted;
            _suggestBox.ItemsSource = null;
            _suggestBox.Text = Text ?? ""; // ffs

            _textBox = _suggestBox.FindChild<TextBox>();
            // with "Enter sends" off the inner box must accept line breaks, or an inserted one was not shown (and the
            // single-line box could cut the text at it)
            _textBox.AcceptsReturn = !App.EnterSendsMessage;
            _textBox.GotFocus += (s, e) =>
            {
                _textBox.AcceptsReturn = !App.EnterSendsMessage;
                _textBoxFocused = true;
                UpdateInputBorderBrush(recording: _recordPanel?.Visibility == Visibility.Visible);
            };
            _textBox.LostFocus += (s, e) =>
            {
                _textBoxFocused = false;
                UpdateInputBorderBrush(recording: _recordPanel?.Visibility == Visibility.Visible);
            };
            _textBox.Paste += OnTextBoxPaste;
            _textBox.KeyDown += OnTextBoxKeyDown;
            _textBox.TextChanged += OnTextChanged;

            _uploadButton = this.FindChild<Button>("PART_UploadButton");
            if (_uploadButton != null)
                _uploadButton.Click += (s, args) => UploadInvoked?.Invoke(this, EventArgs.Empty);

            _sendButton = this.FindChild<Button>("PART_SendButton");
            _sendButton.Click += OnSendButtonClick;

            _submitButton = this.FindChild<Button>("PART_SubmitButton");
            _submitButton.Click += OnSubmitButtonClick;

            _cancelButton = this.FindChild<Button>("PART_CancelButton");
            _cancelButton.Click += OnCancelButtonClick;

            _voiceButton = this.FindChild<Button>("PART_VoiceButton");
            _recordPanel = this.FindChild<Grid>("PART_RecordPanel");
            _recordTime = this.FindChild<TextBlock>("PART_RecordTime");
            _composeActions = this.FindChild<Grid>("PART_ComposeActions");
            _voiceActions = this.FindChild<Grid>("PART_VoiceActions");
            _previewPanel = this.FindChild<Grid>("PART_PreviewPanel");
            _previewTime = this.FindChild<TextBlock>("PART_PreviewTime");
            _previewProgress = this.FindChild<ProgressBar>("PART_PreviewProgress");
            _recordStopButton = this.FindChild<Button>("PART_RecordStop");
            _recordCancelButton = this.FindChild<Button>("PART_RecordCancel");
            _previewPlay = this.FindChild<Button>("PART_PreviewPlay");
            _previewSend = this.FindChild<Button>("PART_PreviewSend");
            if (_voiceButton != null && _recordStopButton != null && _recordCancelButton != null &&
                _previewPlay != null && _previewSend != null && _voiceActions != null && _composeActions != null &&
                _previewProgress != null && _previewPanel != null && _previewTime != null && _recordPanel != null && _recordTime != null)
            {
                _voiceButton.Click += OnVoiceButtonClick;
                _recordStopButton.Click += (s, a) => FinishRecording();
                _recordCancelButton.Click += OnRecordCancelClick;
                _previewPlay.Click += OnPreviewPlay;
                _previewSend.Click += OnPreviewSend;
            }

            _emoteButton = this.FindChild<ToggleButton>("PART_EmoteButton");
            _emoteButton.Checked += OnShowEmotePicker;
        }

        private void OnTextChanged(object sender, TextChangedEventArgs e)
        {
            if (_shouldFixSelection)
            {
                _textBox.SelectionStart = _textBox.Text.Length;
                _shouldFixSelection = false;
            }
        }

        // A recording stays local until a tap on the preview's dedicated send button.
        internal Func<VoiceMessageDraft, Task<bool>> SendVoiceAsync { get; set; }
        internal bool IsVoiceBusy => _recordStop != null || _preview != null;
        private VoiceMessageDraft _preview;
        private Grid _composeActions, _voiceActions, _previewPanel;
        private Button _recordStopButton, _recordCancelButton, _previewPlay, _previewSend;
        private ProgressBar _previewProgress;
        private TextBlock _previewTime;

        private Button _voiceButton;
        private Grid _recordPanel;
        private TextBlock _recordTime;
        private DispatcherTimer _recordTimer;
        private DateTimeOffset _recordStart;
        private TaskCompletionSource<bool> _recordStop;
        private CancellationTokenSource _recordCancel;
        private Task _recordTask;

        private void OnVoiceButtonClick(object sender, RoutedEventArgs e)
        {
            var client = DiscordManager.Discord;
            var accountId = client?.CurrentUser?.Id ?? 0;
            var channelId = Channel?.Id ?? 0;
            if (IsVoiceBusy || SendVoiceAsync == null || !SendButtonEnabled || channelId == 0 || accountId == 0 || CurrentUser?.Id != accountId)
                return;

            _recordStop = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _recordCancel = new CancellationTokenSource();
            _recordStopButton.Content = Loc.T("Voice_Stop");
            _recordStopButton.IsEnabled = false;
            _recordTime.Text = "…";
            UpdateVoiceUi();
            _recordTask = RecordVoiceAsync(client, accountId, channelId);
        }

        private async Task RecordVoiceAsync(DiscordClient client, ulong accountId, ulong channelId)
        {
            var cancellation = _recordCancel.Token;
            try
            {
                var result = await VoiceMessages.RecordAsync(BeginRecordingUi, _recordStop.Task, cancellation);
                if (!result.HasValue || cancellation.IsCancellationRequested || !SendButtonEnabled ||
                    Channel?.Id != channelId || CurrentUser?.Id != accountId ||
                    !ReferenceEquals(client, DiscordManager.Discord) || client.CurrentUser?.Id != accountId)
                    return;

                var voice = result.Value;
                _preview = new VoiceMessageDraft(client, accountId, channelId, voice.Ogg, voice.Seconds, voice.Waveform);
                _previewProgress.Value = 0;
                _previewPlay.Content = Loc.T("Voice_Listen");
                _previewTime.Text = Duration(voice.Seconds);
            }
            catch (Exception ex)
            {
                if (cancellation.IsCancellationRequested)
                    return;
                VoiceDiagnostics.Log("Голосовое: запись или кодирование", ex);
                await Utilities.UIUtilities.ShowErrorDialogAsync(Loc.T("Voice_RecordFailedTitle"), Loc.T("Voice_RecordFailed"));
            }
            finally
            {
                _recordCancel.Dispose();
                _recordCancel = null;
                _recordStop = null;
                _recordTask = null;
                _recordTimer?.Stop();
                UpdateVoiceUi();
            }
        }

        private void BeginRecordingUi()
        {
            _recordStart = DateTimeOffset.UtcNow;
            _recordStopButton.IsEnabled = true;
            _recordTime.Text = "0:00";
            _recordTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
            _recordTimer.Tick -= OnRecordTick;
            _recordTimer.Tick += OnRecordTick;
            _recordTimer.Start();
        }

        private void OnRecordTick(object sender, object e)
        {
            var t = DateTimeOffset.UtcNow - _recordStart;
            _recordTime.Text = $"{(int)t.TotalMinutes}:{t.Seconds:00}";
            if (t.TotalMinutes >= 10)
                FinishRecording();
        }

        private async void OnRecordCancelClick(object sender, RoutedEventArgs e)
            => await CancelRecordingIfActiveAsync();

        public Task CancelRecordingIfActiveAsync(bool keepPreview = false)
        {
            if (_preview != null)
            {
                if (keepPreview)
                    VoiceMessages.StopPreview(_preview);
                else
                    DiscardPreview();
            }
            var stop = _recordStop;
            if (stop == null)
                return Task.CompletedTask;

            // Cancellation can finish the encoder and clear the fields before Cancel returns.
            var task = _recordTask;
            _recordTimer?.Stop();
            _recordCancel.Cancel();
            stop.TrySetResult(false);
            return task ?? Task.CompletedTask;
        }

        private void DiscardPreview()
        {
            var draft = _preview;
            if (draft == null)
                return;
            _preview = null;
            draft.Discard();
            VoiceMessages.StopPreview(draft);
            UpdateVoiceUi();
        }

        private void UpdateVoiceUi()
        {
            bool review = _preview != null;
            bool busy = IsVoiceBusy;
            bool recording = busy && !review;
            bool sending = review && !_preview.IsPending;
            _suggestBox.Visibility = _composeActions.Visibility = busy ? Visibility.Collapsed : Visibility.Visible;
            _voiceActions.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
            _recordPanel.Visibility = recording ? Visibility.Visible : Visibility.Collapsed;
            _previewPanel.Visibility = _previewSend.Visibility = review ? Visibility.Visible : Visibility.Collapsed;
            _recordCancelButton.Content = Loc.T(review ? "Voice_Delete" : "Common_Cancel");
            _recordCancelButton.IsEnabled = !sending;
            _previewPlay.IsEnabled = !sending;
            _previewSend.IsEnabled = !sending;
            _previewSend.Content = Loc.T(sending ? "Voice_Sending" : "Voice_Send");
            UpdateInputBorderBrush(recording);
        }

        private static string Duration(double seconds)
        {
            var t = TimeSpan.FromSeconds(Math.Max(0, Math.Round(seconds)));
            return $"{(int)t.TotalMinutes}:{t.Seconds:00}";
        }

        private async void OnPreviewPlay(object sender, RoutedEventArgs e)
        {
            var draft = _preview;
            if (draft == null || !draft.IsPending || !draft.Matches(DiscordManager.Discord, Channel?.Id ?? 0))
                return;
            _previewPlay.IsEnabled = false;
            try
            {
                await VoiceMessages.TogglePreviewAsync(draft, draft.Ogg, value =>
                {
                    _ = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
                    {
                        if (!ReferenceEquals(draft, _preview) || !draft.IsPending)
                            return;
                        _previewPlay.Content = Loc.T(VoiceMessages.IsPlaying(draft) ? "Voice_Pause" : "Voice_Listen");
                        if (double.IsNaN(value))
                            return;
                        _previewProgress.Value = Math.Max(0, Math.Min(1, value));
                        _previewTime.Text = Duration(draft.Seconds * (1 - _previewProgress.Value));
                    });
                });
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log("Голосовое: предпрослушивание", ex);
                if (ReferenceEquals(draft, _preview) && draft.IsPending)
                    await Utilities.UIUtilities.ShowErrorDialogAsync(Loc.T("Common_Error"), Loc.T("Voice_PreviewFailed"));
            }
            finally
            {
                if (ReferenceEquals(draft, _preview) && draft.IsPending)
                    _previewPlay.IsEnabled = true;
            }
        }

        private async void OnPreviewSend(object sender, RoutedEventArgs e)
        {
            var draft = _preview;
            if (draft == null || !draft.IsPending || SendVoiceAsync == null)
                return;
            if (!draft.Matches(DiscordManager.Discord, Channel?.Id ?? 0) || CurrentUser?.Id != DiscordManager.Discord?.CurrentUser?.Id)
            {
                DiscardPreview();
                return;
            }
            VoiceMessages.StopPreview(draft);
            _previewPlay.Content = Loc.T("Voice_Listen");
            _previewProgress.Value = 0;
            _previewTime.Text = Duration(draft.Seconds);
            try
            {
                var transfer = SendVoiceAsync(draft);
                UpdateVoiceUi();
                if (await transfer)
                {
                    if (ReferenceEquals(draft, _preview))
                        DiscardPreview();
                    return;
                }
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log("Голосовое: отправка", ex);
            }
            if (ReferenceEquals(draft, _preview))
            {
                UpdateVoiceUi();
                await Utilities.UIUtilities.ShowErrorDialogAsync(Loc.T("Voice_SendFailedTitle"), Loc.T("Voice_SendFailed"));
            }
        }

        private void UpdateInputBorderBrush(bool recording)
        {
            if (_inputBorder == null)
                return;

            if (recording)
            {
                _inputBorder.BorderBrush = new SolidColorBrush(Color.FromArgb(255, 0xE8, 0x11, 0x23));
                return;
            }

            var brush = _textBoxFocused
                ? (TryGetBrush("SystemControlBackgroundAccentBrush") ?? TryGetBrush("MetroInputBorderBrush"))
                : TryGetBrush("MetroInputBorderBrush");
            if (brush != null)
                _inputBorder.BorderBrush = brush;
        }

        private static Brush TryGetBrush(string key)
        {
            try
            {
                if (Application.Current?.Resources != null && Application.Current.Resources.TryGetValue(key, out var value))
                    return value as Brush;
            }
            catch (Exception) { }
            return null;
        }

        private void FinishRecording()
        {
            if (_recordTimer?.IsEnabled != true)
                return;
            _recordTimer.Stop();
            _recordStopButton.IsEnabled = false;
            _recordTime.Text = Loc.T("Voice_Encoding");
            _recordStop?.TrySetResult(true);
        }

        private void OnSendButtonClick(object sender, RoutedEventArgs e)
        {
            if (IsVoiceBusy)
                return;

            SendInvoked?.Invoke(this, DiscordLineEnds(_suggestBox.Text));
            Focus();
        }

        /// <summary>The text box keeps line breaks as "\r"; Discord wants "\n".</summary>
        private static string DiscordLineEnds(string text)
            => text?.Replace("\r\n", "\n").Replace('\r', '\n');

        private void OnSubmitButtonClick(object sender, RoutedEventArgs e)
        {
            SubmitInvoked?.Invoke(this, _suggestBox.Text);
        }

        private void OnCancelButtonClick(object sender, RoutedEventArgs e)
        {
            CancelInvoked?.Invoke(this, null);
        }

        private void OnTextBoxPaste(object sender, TextControlPasteEventArgs e)
        {
            Paste?.Invoke(sender, e);
        }

        private static void OnTextChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if ((d as MessageTextBox)._suggestBox is AutoSuggestBox box)
            {
                var next = e.NewValue as string ?? "";
                if (box.Text != next)
                    box.Text = next;
            }
        }

        private void OnShowEmotePicker(object sender, RoutedEventArgs e)
        {
            if (_emoteFlyout == null || _emotePicker == null)
            {
                _emoteFlyout = FlyoutBase.GetAttachedFlyout(_emoteButton) as Flyout;
                _emoteFlyout.Closed += OnEmoteFlyoutClosed;

                _emotePicker = _emoteFlyout.Content as EmotePicker;
                _emotePicker.EmojiPicked += OnEmotePicked;
                _emotePicker.GifPicked += OnGifPicked;
                _emotePicker.StickerPicked += OnStickerPicked;
            }

            FlyoutBase.ShowAttachedFlyout(_emoteButton);
        }

        private void OnEmoteFlyoutClosed(object sender, object e)
        {
            _emoteButton.IsChecked = false;
            Focus();
        }

        private void OnEmotePicked(object sender, EmojiViewModel e)
        {
            if (e.IsValid)
            {
                AppendText(e.ToString());
            }
        }

        private void OnGifPicked(object sender, DiscordGifItem e)
        {
            _emoteFlyout?.Hide();
            if (e != null)
                GifPicked?.Invoke(this, e);
        }

        private void OnStickerPicked(object sender, DiscordMessageSticker e)
        {
            _emoteFlyout?.Hide();
            if (e != null)
                StickerPicked?.Invoke(this, e);
        }

        private void OnTextBoxKeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (e.Key == VirtualKey.Up && string.IsNullOrWhiteSpace(_suggestBox.Text))
            {
                EditInvoked?.Invoke(this, null);
            }
        }

        private void OnSuggestionBoxTextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs e)
        {
            if (e.Reason != AutoSuggestionBoxTextChangeReason.UserInput)
                return;

            Text = _suggestBox.Text; // fuck you

            if (!string.IsNullOrWhiteSpace(_suggestBox.Text))
            {
                ShouldSendTyping?.Invoke(this, null);
            }

            UpdateAutoSuggestBoxSource(sender);
        }

        public void OnSuggestBoxSuggestionChosen(AutoSuggestBox sender, AutoSuggestBoxSuggestionChosenEventArgs args)
        {
            //sender.Text = Text;
        }

        private void OnSuggestBoxQuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
        {
            if (IsVoiceBusy)
                return;
            // Text = _suggestBox.Text; // fuck you 2

            if (args.ChosenSuggestion is SlashCommandInfo chosenCommand)
            {
                _index = -1;
                _length = -1;
                _ = OpenSlashCommandAsync(chosenCommand);
                return;
            }

            if (args.ChosenSuggestion != null)
            {
                if (_index != -1 && _length != -1)
                {
                    Text = Text.Remove(_index, _length);

                    _index = -1;
                    _length = -1;
                }

                AppendObject(args.ChosenSuggestion);
                return;
            }

            // Shift+Enter always makes a new line; with "Enter sends" off (settings, messages) plain Enter does too and
            // the send button sends: the phone's touch keyboard has no Shift+Enter, so multi-line messages were impossible
            var shift = _coreWindow.GetKeyState(VirtualKey.Shift);
            var enterSends = App.EnterSendsMessage;
            if (shift.HasFlag(CoreVirtualKeyStates.Down) || !enterSends)
            {
                // the multi-line box may add the line break itself after this event: add one only if it did not
                var box = _textBox;
                box.AcceptsReturn = true;
                var lengthBefore = box.Text.Length;
                var caret = box.SelectionStart;
                _ = Dispatcher.RunAsync(CoreDispatcherPriority.Low, () =>
                {
                    try
                    {
                        if (box.Text.Length != lengthBefore)
                            return;
                        var at = Math.Max(0, Math.Min(caret, box.Text.Length));
                        box.Text = box.Text.Insert(at, "\r");
                        Text = box.Text; // the view model only hears typed text, not this
                        box.SelectionStart = at + 1;
                    }
                    catch (Exception)
                    {
                    }
                });
            }
            else
            {
                // "/name" of a known command, sent with Enter: run the command instead of posting the text
                var typedCommand = FindTypedSlashCommand(args.QueryText);
                if (typedCommand != null)
                {
                    _ = OpenSlashCommandAsync(typedCommand);
                    return;
                }

                Text = args.QueryText;
                SendInvoked?.Invoke(this, DiscordLineEnds(args.QueryText));
            }
        }

        // ------------------------------------------------------------------ slash commands

        private int _slashLoadToken;

        /// <summary>
        /// "/..." at the start of the box: the bots' commands matching it. The list is loaded once per server
        /// (or direct message) and kept for a while; while it loads, nothing is shown.
        /// </summary>
        private bool TryUpdateSlashCommandSource(AutoSuggestBox sender)
        {
            var text = Text ?? "";
            var channel = Channel;
            if (channel == null || text.Length == 0 || text[0] != '/' || text.Length > 80
                || text.IndexOf('\r') >= 0 || text.IndexOf('\n') >= 0)
                return false;

            _index = -1;
            _length = -1;
            var commands = SlashCommandService.TryGetCached(channel);
            if (commands == null)
            {
                sender.ItemsSource = null;
                _ = LoadSlashCommandsAsync(sender, channel, ++_slashLoadToken);
                return true;
            }

            var matches = SlashCommandService.Filter(commands, text).ToList();
            sender.ItemsSource = matches.Count > 0 ? matches : null;
            return true;
        }

        private async Task LoadSlashCommandsAsync(AutoSuggestBox sender, DiscordChannel channel, int token)
        {
            try
            {
                await SlashCommandService.GetCommandsAsync(channel);
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log("Slash-команды: загрузка", ex);
                return;
            }

            // still the same box, channel and typing session
            if (token != _slashLoadToken || Channel != channel || SlashCommandService.TryGetCached(channel) == null)
                return;
            TryUpdateSlashCommandSource(sender);
        }

        private SlashCommandInfo FindTypedSlashCommand(string text)
        {
            var typed = (text ?? "").Trim();
            if (typed.Length < 2 || typed[0] != '/')
                return null;
            var commands = SlashCommandService.TryGetCached(Channel);
            return commands?.FirstOrDefault(c => string.Equals(c.DisplayName, typed, StringComparison.OrdinalIgnoreCase));
        }

        private async Task OpenSlashCommandAsync(SlashCommandInfo command)
        {
            var channel = Channel;
            if (channel == null || command == null)
                return;

            var typed = Text;
            if (_suggestBox != null)
                _suggestBox.ItemsSource = null;
            Text = "";
            try
            {
                var sent = await Dialogs.SlashCommandDialog.ShowAsync(channel, command);
                // cancelled: give the typed "/..." back, unless something new was typed meanwhile
                if (!sent && string.IsNullOrEmpty(Text))
                    Text = typed;
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log("Slash-команда: окно", ex);
            }
        }

        private void UpdateAutoSuggestBoxSource(AutoSuggestBox sender)
        {
            // don't ya just love off by one?
            var position = _textBox.SelectionStart.Clamp(0, Text.Length - 1);
            var i = position;
            for (; i >= 0; i--)
            {
                if (char.IsWhiteSpace(Text[i]))
                {
                    break; // return the last "word"
                }
            }

            // i understand this code is probably overly verbose but i want it to like, actualy work
            // and be somewhat understandable if it ever turns out to not work

            if (TryUpdateSlashCommandSource(sender))
                return;

            _index = i + 1;
            _length = position - i;
            if (_length == 0)
            {
                sender.ItemsSource = null;
                return;
            }

            var text = Text.Substring(_index, _length)
                           .Trim(':', '@', '#')
                           .ToLowerInvariant();

            var cult = CultureInfo.InvariantCulture.CompareInfo;

            // LINQ Fuckery: The Movie: The Video Game: The Novelisation
            // TODO: Commands?

            if (Text[_index] == '@')
            {
                UpdateSourceForUserRoleMentions(sender, text, cult);
                return;
            }

            if (Text[_index] == '#' && Channel.Guild != null)
            {
                UpdateSourceForChannelMentions(sender, text, cult);
                return;
            }

            if (Text[_index] == ':' && _length > 2)
            {
                UpdateSourceForEmojiMentions(sender, text, cult);
                return;
            }

            sender.ItemsSource = null;
            _index = -1;
            _length = -1;
        }

        private void UpdateSourceForUserRoleMentions(AutoSuggestBox sender, string text, CompareInfo cult)
        {
            var users = (Channel is DiscordDmChannel dm) ? dm.Recipients : Channel.Users.Cast<DiscordUser>();
            var roles = Channel.Guild?.Roles.Values.Where(r => r.IsMentionable) ?? Enumerable.Empty<DiscordRole>();

            var filteredUsers = users.Where(u => u != null && !string.IsNullOrWhiteSpace(u.Username) && !string.IsNullOrWhiteSpace(u.Discriminator))
                                     .Select(u => (user: u, index: cult.IndexOf($"{u.Username}#{u.Discriminator}", text, CompareOptions.IgnoreCase)))
                                     .Where(x => x.index != -1)
                                     .OrderBy(x => x.user.Username)
                                     .ThenByDescending(x => x.index)
                                     .Select(x => x.user)
                                     .Cast<object>();

            var filteredRoles = roles.Where(r => r != null && !string.IsNullOrWhiteSpace(r.Name))
                                     .Where(r => cult.IndexOf(r.Name, text, CompareOptions.IgnoreCase) != -1)
                                     .Cast<object>();

            sender.ItemsSource = filteredUsers.Concat(filteredRoles);
        }

        private void UpdateSourceForChannelMentions(AutoSuggestBox sender, string text, CompareInfo cult)
        {
            var channels = Channel.Guild.Channels.Values;
            sender.ItemsSource = channels.Where(c => c != null && c.Type != ChannelType.Voice && c.Type != ChannelType.Category && !string.IsNullOrWhiteSpace(c.Name))
                                         .Where(c => c.CurrentPermissions.HasPermission(Permissions.AccessChannels))
                                         .Select(c => (channel: c, index: cult.IndexOf(c.Name, text, CompareOptions.IgnoreCase)))
                                         .Where(x => x.index != -1)
                                         .OrderByDescending(x => x.index)
                                         .Select(x => x.channel);
        }

        private void UpdateSourceForEmojiMentions(AutoSuggestBox sender, string text, CompareInfo cult)
        {
            //if (_emoji == null)
            //{
            //    _emoji = Tools.GetEmoji(Channel);
            //}

            //sender.ItemsSource = _emoji.Select(e => (emoji: e, index: cult.IndexOf(e.SearchName, text, CompareOptions.IgnoreCase)))
            //                           .Where(x => x.index != -1)
            //                           .OrderBy(x => x.index)
            //                           .Select(x => x.emoji);
        }

        private string AppendText(string target, string text)
        {
            if (target.Length > 0 && !char.IsWhiteSpace(target[target.Length - 1]))
            {
                target += " ";
            }

            target += $"{text} ";

            return target;
        }

        private string AppendObject(string target, object item)
        {
            switch (item)
            {
                case DiscordUser user:
                    //return AppendText(target, $"@{user.Username}#{user.Discriminator}");
                    return AppendText(target, user.Mention);
                case DiscordChannel channel:
                    //return AppendText(target, $"#{channel.Name}");
                    return AppendText(target, channel.Mention);
                case DiscordRole role:
                    //return AppendText(target, $"@{role.Name}");
                    return AppendText(target, role.Mention);
                case DiscordEmoji emoji:
                    //return AppendText(target, emoji.RequiresColons ? emoji.Name : $":{emoji.Name}:");
                    return AppendText(target, emoji.ToString());
                default:
                    return AppendText(target, item.ToString());
            }
        }
    }
}
