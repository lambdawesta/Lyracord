using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using DSharpPlus.Entities;
using Unicord.Universal.Models;
using Unicord.Universal.Models.Messages;
using Unicord.Universal.Services;
using Windows.Foundation;
using Windows.UI.Core;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;
using Mark = Unicord.Universal.Services.ChatLibrary.Mark;

namespace Unicord.Universal.Pages
{
    public sealed partial class ChannelPage
    {
        // Travel with this navigation, including an age gate. Never leave a static jump
        // pending for another window, a cancelled navigation or the next signed-in user.
        internal sealed class MessageTarget
        {
            internal DiscordChannel Channel { get; }
            internal ulong Account { get; } = ChatLibrary.Account;
            internal ulong MessageId { get; }
            internal MessageTarget(DiscordChannel channel, ulong id)
            {
                Channel = channel;
                MessageId = id;
            }
        }

        private readonly Stack<Mark> _quoteTrail = new Stack<Mark>();
        private ulong _openMessageId;
        private ulong _queuedMessageId;
        private Mark _settled;
        private MessageViewModel _acknowledging;
        private ulong _readingAccount;
        private bool _readingReady;
        private bool _moving;
        private bool _restored;
        private bool _savedLoadFailed;
        private int _highlightVersion;
        private MessageViewModel _highlighted;

        private void StartReading(ulong requested)
        {
            _readingAccount = ChatLibrary.Account;
            _openMessageId = requested;
            _queuedMessageId = 0;
            _settled = null;
            _acknowledging = null;
            _readingReady = _moving = _restored = _savedLoadFailed = false;
            _quoteTrail.Clear();
            ClearHighlight();
            UpdateReadingButtons();
        }

        private bool AtLiveEdge()
            => ViewModel != null && !ViewModel.IsViewingHistoricalWindow && _messageScrollViewer != null &&
                _messageScrollViewer.ViewportHeight > 0 && ViewModel.Messages.Count > 0 &&
                MessageList.ItemsPanelRoot is ItemsStackPanel panel && panel.LastVisibleIndex == ViewModel.Messages.Count - 1 &&
                _messageScrollViewer.ScrollableHeight - _messageScrollViewer.VerticalOffset <= 2;

        private Mark CaptureMark(MessageViewModel source = null)
        {
            var model = ViewModel;
            if (model == null || !model.IsVisible || model.Messages.Count == 0)
                return null;
            if (source == null)
            {
                if (!(MessageList.ItemsPanelRoot is ItemsStackPanel panel))
                    return null;
                int first = panel.FirstVisibleIndex;
                if (first < 0 || first >= model.Messages.Count)
                    return null;
                source = model.Messages[first];
            }

            var mark = new Mark { MessageId = source.Id };
            // Store how much of a tall message is above the viewport. For the reply trail
            // this can be negative, placing the tapped bubble back under the user's finger.
            if (!(MessageList.ContainerFromItem(source) is FrameworkElement row))
                return null;
            mark.Offset = (int)Math.Round(-row.TransformToVisual(MessageList).TransformPoint(new Point()).Y);
            return mark;
        }

        // Windowing can detach the list before OnNavigatedFrom. Keep the last
        // settled viewport in memory and only write it to disk when leaving.
        private void RememberViewport()
        {
            if (!_readingReady || _moving || _savedLoadFailed || ViewModel?.IsVisible != true || _messageScrollViewer == null ||
                _messageScrollViewer.ViewportHeight <= 0 || ViewModel.Messages.Count == 0)
                return;
            try
            {
                if (AtLiveEdge())
                    _settled = new Mark();
                else if (CaptureMark() is Mark mark)
                    _settled = mark;
            }
            catch (Exception ex) { VoiceDiagnostics.Log("Позиция чтения: список", ex); }
        }

        private void PauseReading()
        {
            if (_readingReady && ChatLibrary.IsCurrent(_readingAccount))
            {
                RememberViewport();
                if (_settled != null)
                    ChatLibrary.Remember(_readingAccount, ViewModel.Id, _settled.MessageId, _settled.Offset);
            }
            if (_queuedMessageId != 0)
            {
                _openMessageId = _queuedMessageId;
                _queuedMessageId = 0;
            }
            _settled = null;
            _acknowledging = null;
            _moving = false;
            _readingReady = false;
            ClearHighlight();
        }

        private void ReadingSettled()
        {
            _moving = false;
            if (_queuedMessageId != 0)
            {
                var id = _queuedMessageId;
                _queuedMessageId = 0;
                _ = JumpToMessageAsync(id);
                return;
            }
            UpdateScrollMode();
            UpdateReadingButtons();
            UpdateJumpToBottomVisibility();
            RememberViewport();
            _ = AcknowledgeVisibleEndAsync();
        }

        private async Task AcknowledgeVisibleEndAsync()
        {
            // ScrollIntoView and ChangeView can finish synchronously, before ViewChanged
            // is allowed to handle the event. Recheck after the movement as well.
            var model = ViewModel;
            if (model?.IsVisible != true || _moving || !_readingReady || _savedLoadFailed || !AtLiveEdge() || _acknowledging != null)
                return;
            var version = model.ViewVersion;
            var last = model.Messages.LastOrDefault();
            if (last == null || last.Id < model.Channel.LastMessageId.GetValueOrDefault() ||
                !IsChatActive())
                return;
            var state = model.Channel.ReadState;
            if (state == null || (state.MentionCount <= 0 && state.LastMessageId >= last.Id))
                return;
            _acknowledging = last;
            try
            {
                await last.Message.AcknowledgeAsync();
                if (model.IsCurrentView(version) && last == model.Messages.LastOrDefault() &&
                    last.Id >= model.Channel.LastMessageId.GetValueOrDefault())
                {
                    model.DismissUnreadBanner(clearDivider: false);
                    UpdateReadingButtons();
                }
            }
            catch (Exception ex) { VoiceDiagnostics.Log("Чат: отметка прочтения", ex); }
            finally
            {
                if (_acknowledging == last)
                {
                    _acknowledging = null;
                    if (model.IsCurrentView(version) && last != model.Messages.LastOrDefault())
                        _ = AcknowledgeVisibleEndAsync();
                }
            }
        }

        private void UpdateReadingButtons()
        {
            bool returning = _quoteTrail.Count > 0;
            ReturnButton.Visibility = returning ? Visibility.Visible : Visibility.Collapsed;
            bool showNew = false;
            if (!returning && _restored && ViewModel?.IsVisible == true)
            {
                var state = ViewModel.Channel.ReadState;
                showNew = state != null && (state.MentionCount > 0 || ViewModel.Channel.LastMessageId > state.LastMessageId)
                    && !AtLiveEdge();
            }
            ReadingNewButton.Visibility = showNew ? Visibility.Visible : Visibility.Collapsed;
        }

        private void ClearHighlight()
        {
            _highlightVersion++;
            if (_highlighted != null)
                _highlighted.JumpHighlight = Visibility.Collapsed;
            _highlighted = null;
        }

        private async void Highlight(MessageViewModel message)
        {
            ClearHighlight();
            int version = _highlightVersion;
            _highlighted = message;
            message.JumpHighlight = Visibility.Visible;
            await Task.Delay(1300);
            if (version == _highlightVersion)
                ClearHighlight();
        }

        private async Task<bool> PlaceAsync(ChannelPageViewModel model, int version, MessageViewModel target, int offset, bool highlight)
        {
            if (target == null || !model.IsCurrentView(version))
                return false;
            // A replacement history has to reach the ListView before ScrollIntoView can realise its item.
            bool placed = false;
            await Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
            {
                if (!model.IsCurrentView(version) || !model.Messages.Contains(target))
                    return;
                MessageList.ScrollIntoView(target, ScrollIntoViewAlignment.Leading);
                placed = true;
            });
            if (!placed || !model.IsCurrentView(version))
                return false;
            await Dispatcher.RunAsync(CoreDispatcherPriority.Low, () =>
            {
                if (!model.IsCurrentView(version) || !model.Messages.Contains(target))
                {
                    placed = false;
                    return;
                }
                // Restore a partial top row too. Re-read the realised row rather than
                // assuming the requested alignment was possible near the list's end.
                if (offset != 0 && _messageScrollViewer != null && MessageList.ContainerFromItem(target) is FrameworkElement row)
                {
                    var top = row.TransformToVisual(MessageList).TransformPoint(new Point()).Y;
                    var delta = Math.Max(1 - MessageList.ActualHeight, Math.Min(offset, row.ActualHeight - 1));
                    var y = Math.Max(0, Math.Min(_messageScrollViewer.ScrollableHeight,
                        _messageScrollViewer.VerticalOffset + top + delta));
                    _messageScrollViewer.ChangeView(null, y, null, true);
                }
                if (highlight)
                    Highlight(target);
            });
            return placed && model.IsCurrentView(version);
        }

        private void OpenQuote(MessageViewModel message)
        {
            if (_moving || !_readingReady || message == null || message.Parent != ViewModel)
                return;
            try
            {
                var original = message.Message.ReferencedMessage ?? message.Message.Reference?.Message;
                if (original != null && original.Id != 0 &&
                    (original.ChannelId == 0 || original.ChannelId == ViewModel.Id))
                {
                    _ = JumpToMessageAsync(original.Id, message);
                    return;
                }
            }
            catch (Exception ex) { VoiceDiagnostics.Log("Цитата: ссылка", ex); }
            _ = ChatActions.ErrorAsync("Reading_Unavailable");
        }

        internal bool TryReturnFromQuote()
        {
            if (DismissChatGesture())
                return true;
            if (_quoteTrail.Count == 0 || ViewModel?.IsVisible != true)
                return false;
            if (!_moving && _readingReady)
                _ = JumpToMessageAsync(_quoteTrail.Peek().MessageId, returning: true);
            return true;
        }

        private void Return_Click(object sender, RoutedEventArgs e) => TryReturnFromQuote();

        internal async Task JumpToMessageAsync(ulong id, MessageViewModel source = null, bool returning = false)
        {
            var model = ViewModel;
            if (model?.IsVisible != true || id == 0)
                return;
            if (_moving || !_readingReady)
            {
                // A search or bookmark can arrive while a same-chat load is still running.
                if (source == null && !returning)
                    _queuedMessageId = id;
                return;
            }
            var version = model.ViewVersion;
            _moving = true;
            try
            {
                var from = source == null ? null : CaptureMark(source);
                int offset = returning ? _quoteTrail.Peek().Offset : 0;
                var target = await model.LoadAroundMessageAsync(id);
                if (!model.IsCurrentView(version))
                    return;
                if (!await PlaceAsync(model, version, target, offset, true))
                {
                    if (model.IsCurrentView(version))
                    {
                        if (returning && _quoteTrail.Count > 0)
                            _quoteTrail.Pop();
                        await ChatActions.ErrorAsync("Reading_Unavailable");
                    }
                    return;
                }
                if (!model.IsCurrentView(version))
                    return;
                _savedLoadFailed = false;
                if (returning)
                    _quoteTrail.Pop();
                else if (from != null)
                    _quoteTrail.Push(from);
                else
                    _quoteTrail.Clear();
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log("Чат: переход к сообщению", ex);
                if (model.IsCurrentView(version))
                {
                    if (returning && _quoteTrail.Count > 0)
                        _quoteTrail.Pop();
                    await ChatActions.ErrorAsync("Reading_Unavailable");
                }
            }
            finally
            {
                if (model.IsCurrentView(version))
                    ReadingSettled();
            }
        }
    }
}
