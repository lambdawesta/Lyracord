using System;
using System.Linq;
using System.Windows.Input;
using DSharpPlus;
using DSharpPlus.Entities;
using Unicord.Universal.Extensions;
using Unicord.Universal.Models.Emoji;
using Unicord.Universal.Models.Messages;
using Unicord.Universal.Pages;
using Unicord.Universal.Services;
using Windows.UI.Core;
using Windows.UI.Text;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Controls.Primitives;
using Windows.UI.Xaml.Media;

namespace Unicord.Universal.Controls.Flyouts
{
    /// <summary>
    /// What a long press (or right click) on a message opens, in the Metro style and like the official mobile client:
    /// a row of quick reactions (your own ones highlighted, tap again to take one back) with "+" for every emoji,
    /// then the message's actions as a plain lower-case list. Only the actions you can use are listed.
    /// The menu is built for the pressed message each time it opens (its DataContext is the MessageViewModel).
    /// </summary>
    internal sealed class MessageMenuFlyout : Flyout
    {
        private static readonly string[] QuickReactions = { "👍", "❤️", "😂", "😮", "😢", "🔥" };

        public MessageMenuFlyout()
        {
            Placement = FlyoutPlacementMode.Bottom;
            var presenter = new Style(typeof(FlyoutPresenter));
            presenter.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(0)));
            presenter.Setters.Add(new Setter(FrameworkElement.MaxWidthProperty, 520.0));
            presenter.Setters.Add(new Setter(ScrollViewer.HorizontalScrollModeProperty, ScrollMode.Disabled));
            presenter.Setters.Add(new Setter(ScrollViewer.HorizontalScrollBarVisibilityProperty, ScrollBarVisibility.Disabled));
            FlyoutPresenterStyle = presenter;
            Opening += OnOpening;
        }

        private void OnOpening(object sender, object e)
        {
            var target = Target as FrameworkElement;
            var message = target?.DataContext as MessageViewModel;
            if (message == null)
            {
                Content = null;
                return;
            }

            try
            {
                Content = Build(message, target);
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log("Меню сообщения", ex);
                Content = null;
            }
        }

        private UIElement Build(MessageViewModel message, FrameworkElement target)
        {
            var width = Math.Min(Window.Current.Bounds.Width, 520);
            var root = new StackPanel { MinWidth = Math.Min(width, 360) };

            root.Children.Add(BuildReactions(message, target));
            root.Children.Add(new Border
            {
                Height = 1,
                Margin = new Thickness(12, 0, 12, 4),
                Background = (Brush)Application.Current.Resources["SystemControlForegroundBaseLowBrush"],
            });

            var author = message.Author;
            var msg = message.Message;
            var isSystem = msg.MessageType != MessageType.Default && msg.MessageType != MessageType.Reply;

            if (!isSystem)
                Add(root, "MsgMenu_Reply", message.ReplyCommand);
            Add(root, "MsgMenu_Forward", message.ForwardCommand);
            if (message.CanCreateThread)
                Add(root, "MsgMenu_CreateThread", message.CreateThreadCommand);
            if (!string.IsNullOrEmpty(msg.Content))
                Add(root, "MsgMenu_CopyText", message.CopyMessageCommand);
            Add(root, "MsgMenu_CopyLink", message.CopyUrlCommand);
            if (CanRun(message.PinCommand))
                Add(root, msg.Pinned ? "MsgMenu_Unpin" : "MsgMenu_Pin", message.PinCommand);
            if (author?.IsCurrent == true && !isSystem)
                Add(root, "MsgMenu_Edit", message.EditCommand);
            if (CanRun(message.DeleteCommand))
                Add(root, "MsgMenu_Delete", message.DeleteCommand);
            if (author != null)
            {
                Add(root, "MsgMenu_Profile", author.OpenOverlayCommand);
                if (CanRun(author.ChangeNicknameCommand))
                    Add(root, "MsgMenu_Nickname", author.ChangeNicknameCommand);
                if (CanRun(author.RolesCommand))
                    Add(root, "MsgMenu_Roles", author.RolesCommand);
                if (author.IsCurrent != true)
                {
                    if (CanRun(author.KickCommand))
                        Add(root, "MsgMenu_Kick", author.KickCommand);
                    if (CanRun(author.BanCommand))
                        Add(root, "MsgMenu_Ban", author.BanCommand);
                }
            }
            // apps' commands for this message and its author (the official clients' "Apps" submenu)
            if (msg.Channel != null && !isSystem)
                Add(root, "MsgMenu_Apps", new CommunityToolkit.Mvvm.Input.RelayCommand(
                    () => _ = Dialogs.AppCommandsDialog.ShowAsync(msg.Channel, msg)));
            Add(root, "MsgMenu_CopyId", message.CopyIdCommand);

            root.Children.Add(new Border { Height = 6 });
            return root;
        }

        private UIElement BuildReactions(MessageViewModel message, FrameworkElement target)
        {
            var grid = new Grid { Margin = new Thickness(6, 6, 6, 6) };
            var accent = (Brush)Application.Current.Resources["SystemControlBackgroundAccentBrush"];
            var mine = message.Message.Reactions?
                .Where(r => r.IsMe && r.Emoji != null && r.Emoji.Id == 0)
                .Select(r => r.Emoji.Name)
                .ToList();

            for (var i = 0; i <= QuickReactions.Length; i++)
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            for (var i = 0; i < QuickReactions.Length; i++)
            {
                var unicode = QuickReactions[i];
                var isMine = mine != null && mine.Any(n => SameEmoji(n, unicode));
                var button = new Button
                {
                    Content = new TextBlock
                    {
                        Text = unicode,
                        FontFamily = new FontFamily("Segoe UI Emoji"),
                        FontSize = 24,
                        IsColorFontEnabled = true,
                        HorizontalAlignment = HorizontalAlignment.Center,
                    },
                    Height = 52,
                    MinWidth = 0,
                    Padding = new Thickness(0),
                    Margin = new Thickness(1, 0, 1, 0),
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    BorderThickness = new Thickness(0),
                    Background = isMine ? accent : new SolidColorBrush(Windows.UI.Colors.Transparent),
                };
                button.Click += (s, e) =>
                {
                    Hide();
                    try
                    {
                        var emoji = new EmojiViewModel(DiscordEmoji.FromUnicode(unicode));
                        message.ReactCommand.Execute(emoji);
                    }
                    catch (Exception ex)
                    {
                        VoiceDiagnostics.Log("Меню сообщения: реакция", ex);
                    }
                };
                Grid.SetColumn(button, i);
                grid.Children.Add(button);
            }

            var more = new Button
            {
                Content = new FontIcon { Glyph = "", FontSize = 20 },
                Height = 52,
                MinWidth = 0,
                Padding = new Thickness(0),
                Margin = new Thickness(1, 0, 1, 0),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                BorderThickness = new Thickness(0),
                Background = new SolidColorBrush(Windows.UI.Colors.Transparent),
            };
            ToolTipService.SetToolTip(more, Loc.T("MsgMenu_MoreReactions"));
            var page = target.FindParent<ChannelPage>();
            more.Click += (s, e) =>
            {
                Hide();
                // the emoji picker is a flyout too: open it once this one has gone
                _ = Window.Current.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => page?.ShowReactionPicker(message));
            };
            more.IsEnabled = page != null;
            Grid.SetColumn(more, QuickReactions.Length);
            grid.Children.Add(more);
            return grid;
        }

        private static bool SameEmoji(string a, string b)
            => string.Equals(a?.Replace("️", ""), b?.Replace("️", ""), StringComparison.Ordinal);

        private static bool CanRun(ICommand command)
        {
            try { return command != null && command.CanExecute(null); }
            catch (Exception) { return false; }
        }

        private void Add(Panel root, string key, ICommand command)
        {
            if (command == null)
                return;

            var button = new Button
            {
                Content = new TextBlock
                {
                    Text = Loc.T(key),
                    FontSize = 17,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                },
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Padding = new Thickness(20, 9, 20, 9),
                BorderThickness = new Thickness(0),
                Background = new SolidColorBrush(Windows.UI.Colors.Transparent),
            };
            button.Click += (s, e) =>
            {
                Hide();
                try
                {
                    if (command.CanExecute(null))
                        command.Execute(null);
                }
                catch (Exception ex)
                {
                    VoiceDiagnostics.Log("Меню сообщения: " + key, ex);
                }
            };
            root.Children.Add(button);
        }
    }
}
