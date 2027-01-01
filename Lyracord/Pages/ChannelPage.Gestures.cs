using System;
using Unicord.Universal.Controls.Flyouts;
using Unicord.Universal.Models.Messages;
using Unicord.Universal.Services;
using Windows.Devices.Input;
using Windows.Foundation;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Controls.Primitives;
using Windows.UI.Xaml.Documents;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;

namespace Unicord.Universal.Pages
{
    public sealed partial class ChannelPage
    {
        private const double SwipeStart = 14;
        private const double SwipeCommit = 56;
        private MessageMenuFlyout _quickReactions;
        private TranslateTransform _swipeTranslation;
        private ReplySwipe _swipe;

        private sealed class ReplySwipe
        {
            public Grid Bubble;
            public UIElement Source;
            public MessageViewModel Message;
            public int Version;
            public Pointer Pointer;
            public Point Start;
            public ulong Timestamp;
            public double Offset;
            public Transform OriginalTransform;
            public bool Capturing;
            public bool Captured;
        }

        private void AttachMessageGestures()
        {
            // Observe the list once, including events routed through recycled ListViewItems.
            // Leave taps, selection, long presses and vertical panning to XAML.
            MessageList.AddHandler(PointerPressedEvent, new PointerEventHandler(MessagePressed), true);
            MessageList.AddHandler(PointerMovedEvent, new PointerEventHandler(MessageMoved), true);
            MessageList.AddHandler(PointerReleasedEvent, new PointerEventHandler(MessageReleased), true);
            MessageList.AddHandler(PointerCanceledEvent, new PointerEventHandler(MessageCanceled), true);
            MessageList.AddHandler(PointerCaptureLostEvent, new PointerEventHandler((s, e) =>
            {
                if (_swipe?.Capturing != true)
                    MessageCanceled(s, e);
            }), true);
            MessageList.AddHandler(HoldingEvent, new HoldingEventHandler((s, e) => CancelReplySwipe()), true);
            MessageList.DoubleTapped += MessageDoubleTapped;
        }

        private static bool HasSelection(UIElement source)
            => (source is TextBlock text && !string.IsNullOrEmpty(text.SelectedText)) ||
               (source is RichTextBlock rich && !string.IsNullOrEmpty(rich.SelectedText));

        private static bool IsLink(RichTextBlock text, Point position)
        {
            // Inline links can be reported as their containing RichTextBlock.
            var parent = text.GetPositionFromPoint(position)?.Parent;
            while (parent is TextElement element)
            {
                if (element is Hyperlink)
                    return true;
                var outer = element.ElementStart?.Parent;
                if (ReferenceEquals(outer, parent))
                    break;
                parent = outer;
            }
            return false;
        }

        private Grid GetMessageBubble(UIElement source)
        {
            if (!_onPage || ViewModel?.IsVisible != true || ViewModel.IsEditMode ||
                _quickReactions != null || HasSelection(source))
                return null;

            // Only the Metro bubble itself, its ordinary text or its padding.
            // The profile, attachments, links, polls, reactions and embedded controls own their input.
            for (var element = source; element != null && element != MessageList;
                 element = VisualTreeHelper.GetParent(element) as UIElement)
            {
                if (element is Grid bubble && bubble.Name == "Bubble")
                {
                    if (bubble.DataContext is MessageViewModel message && ReferenceEquals(message.Parent, ViewModel)
                        && message.Message != null && message.Id != 0 && !message.IsSystemMessage)
                        return bubble;
                    return null;
                }
                if (element is ContentControl || element is ItemsControl || element is Image ||
                    element is RangeBase || element is TextBox || element is RichEditBox ||
                    element is ScrollViewer || element is MediaElement || element is WebView)
                    return null;
            }
            return null;
        }

        private void MessageDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
        {
            if (e.PointerDeviceType != PointerDeviceType.Touch || e.Handled || _swipeTranslation != null)
                return;
            CancelReplySwipe();
            var source = e.OriginalSource as UIElement;
            if (source is TextBlock quote && quote.Name == "BubbleReply")
                return;
            if (source is RichTextBlock rich && IsLink(rich, e.GetPosition(rich)))
                return;
            var bubble = GetMessageBubble(source);
            if (bubble == null)
                return;

            try
            {
                var menu = new MessageMenuFlyout { QuickOnly = true, Placement = FlyoutPlacementMode.Top };
                menu.Closed += (s, args) =>
                {
                    if (ReferenceEquals(_quickReactions, menu))
                        _quickReactions = null;
                };
                _quickReactions = menu;
                menu.ShowAt(bubble);
                e.Handled = true;
            }
            catch (Exception ex)
            {
                _quickReactions = null;
                VoiceDiagnostics.Log("Сообщение: быстрые реакции", ex);
            }
        }

        private bool CanSwipeReply => MessageTextBox?.IsVoiceBusy != true && ViewModel?.CanType == true
            && !ViewModel.IsSending && !ViewModel.IsTranscoding && !ViewModel.IsEditMode;

        private void MessagePressed(object sender, PointerRoutedEventArgs e)
        {
            CancelReplySwipe();
            if (e.Pointer.PointerDeviceType != PointerDeviceType.Touch)
                return;
            var point = e.GetCurrentPoint(MessageList);
            if (!point.Properties.IsPrimary)
                return;

            var source = e.OriginalSource as UIElement;
            if (source is RichTextBlock rich && IsLink(rich, e.GetCurrentPoint(rich).Position))
                return;
            var bubble = GetMessageBubble(source);
            if (bubble == null || !CanSwipeReply)
                return;

            _swipe = new ReplySwipe
            {
                Bubble = bubble,
                Source = source,
                Message = (MessageViewModel)bubble.DataContext,
                Version = ViewModel.ViewVersion,
                Pointer = e.Pointer,
                Start = point.Position,
                Timestamp = point.Timestamp,
                Offset = _messageScrollViewer?.VerticalOffset ?? 0
            };
        }

        private static bool RejectSwipe(double dx, double dy, ulong elapsed, bool started)
            => dx < -8 || (Math.Abs(dy) > 10 && Math.Abs(dy) * 1.6 > dx)
                || Math.Abs(dy) > 40 || (!started && elapsed > 450000);

        private void MessageMoved(object sender, PointerRoutedEventArgs e)
        {
            var swipe = _swipe;
            if (swipe == null || swipe.Pointer.PointerId != e.Pointer.PointerId)
                return;
            var point = e.GetCurrentPoint(MessageList);
            var dx = point.Position.X - swipe.Start.X;
            var dy = point.Position.Y - swipe.Start.Y;
            if (RejectSwipe(dx, dy, point.Timestamp - swipe.Timestamp, _swipeTranslation != null) ||
                !ReferenceEquals(swipe.Bubble.DataContext, swipe.Message) || HasSelection(swipe.Source))
            {
                CancelReplySwipe();
                return;
            }

            if (_swipeTranslation == null)
            {
                if (dx < SwipeStart || dx < Math.Abs(dy) * 1.6)
                    return;
                // Capture only when the direction is unambiguous. XAML can cancel a
                // pointer at any time, including when a ScrollViewer takes over.
                swipe.Capturing = true;
                swipe.Captured = MessageList.CapturePointer(e.Pointer);
                swipe.Capturing = false;
                if (_swipe != swipe)
                    return;
                swipe.OriginalTransform = swipe.Bubble.RenderTransform;
                _swipeTranslation = new TranslateTransform();
                swipe.Bubble.RenderTransform = _swipeTranslation;
                Canvas.SetLeft(SwipeReplyHint, 6);
                Canvas.SetTop(SwipeReplyHint, Math.Max(0, Math.Min(MessageList.ActualHeight - 36, swipe.Start.Y - 18)));
                SwipeReplyHint.Visibility = Visibility.Visible;
            }

            _swipeTranslation.X = Math.Min(72, Math.Max(0, dx));
            SwipeReplyHint.Opacity = dx >= SwipeCommit ? 1 : Math.Max(0, dx / SwipeCommit) * 0.65;
            e.Handled = true;
        }

        private void MessageReleased(object sender, PointerRoutedEventArgs e)
        {
            var swipe = _swipe;
            if (swipe == null || swipe.Pointer.PointerId != e.Pointer.PointerId)
                return;

            var point = e.GetCurrentPoint(MessageList);
            var dx = point.Position.X - swipe.Start.X;
            var dy = point.Position.Y - swipe.Start.Y;
            var started = _swipeTranslation != null;
            CancelReplySwipe();
            if (!started)
                return;

            e.Handled = true;
            if (dx < SwipeCommit || RejectSwipe(dx, dy, 0, true) ||
                ViewModel?.IsCurrentView(swipe.Version) != true || !CanSwipeReply ||
                !ReferenceEquals(swipe.Message.Parent, ViewModel) ||
                !ReferenceEquals(swipe.Bubble.DataContext, swipe.Message) || HasSelection(swipe.Source) ||
                !ViewModel.Messages.Contains(swipe.Message) || !swipe.Message.ReplyCommand.CanExecute(null))
                return;

            // ReplyCommand.Execute would focus the composer and open the keyboard.
            ViewModel.ReplyTo = swipe.Message;
        }

        private void MessageCanceled(object sender, PointerRoutedEventArgs e)
        {
            if (_swipe?.Pointer.PointerId == e.Pointer.PointerId)
                CancelReplySwipe();
        }

        private void CancelReplySwipeIfScrolled(double offset)
        {
            if (_swipe != null && Math.Abs(_swipe.Offset - offset) > 1)
                CancelReplySwipe();
        }

        private void CancelReplySwipe()
        {
            var swipe = _swipe;
            if (swipe == null)
                return;
            _swipe = null;
            if (_swipeTranslation != null)
            {
                if (ReferenceEquals(swipe.Bubble.RenderTransform, _swipeTranslation))
                    swipe.Bubble.RenderTransform = swipe.OriginalTransform;
                _swipeTranslation = null;
                SwipeReplyHint.Visibility = Visibility.Collapsed;
            }
            if (swipe.Captured)
                MessageList.ReleasePointerCapture(swipe.Pointer);
        }

        private void CancelMessageGestures()
        {
            CancelReplySwipe();
            var menu = _quickReactions;
            _quickReactions = null;
            menu?.Hide();
        }
    }
}
