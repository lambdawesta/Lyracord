using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using DSharpPlus.Entities;
using Unicord.Universal.Services;
using Unicord.Universal.Utilities;
using Windows.UI;
using Windows.UI.Text;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;

namespace Unicord.Universal.Dialogs
{
    /// <summary>
    /// "Apps" in a message's menu, as in the official clients: the commands apps put into a message's menu
    /// (run for that message) and into a user's menu (run for its author). The bot answers in the chat.
    /// </summary>
    internal static class AppCommandsDialog
    {
        private static bool _isOpen;

        public static async Task ShowAsync(DiscordChannel channel, DiscordMessage message)
        {
            if (_isOpen || channel == null || message == null)
                return;
            _isOpen = true;
            try
            {
                var dialog = new ContentDialog();
                UIUtilities.ApplyMetroDialogStyle(dialog, Loc.T("Apps_Title"));
                var panel = new StackPanel();
                var status = new TextBlock { Text = Loc.T("Apps_Loading"), FontSize = 14, Opacity = 0.7, TextWrapping = TextWrapping.Wrap };
                var list = new StackPanel();
                var error = new TextBlock
                {
                    Foreground = new SolidColorBrush(Color.FromArgb(255, 0xE8, 0x11, 0x23)),
                    FontSize = 13,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 8, 0, 0),
                    Visibility = Visibility.Collapsed,
                };
                var close = UIUtilities.CreateMetroDialogButton(Loc.T("Common_Close"), accent: false);
                close.HorizontalAlignment = HorizontalAlignment.Stretch;
                close.Margin = new Thickness(0, 14, 0, 4);
                close.Click += (s, e) => dialog.Hide();
                panel.Children.Add(status);
                panel.Children.Add(list);
                panel.Children.Add(error);
                panel.Children.Add(close);
                dialog.Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };

                var busy = false;
                void Section(string title, IReadOnlyList<SlashCommandInfo> commands, ulong targetId)
                {
                    if (commands.Count == 0)
                        return;
                    list.Children.Add(new TextBlock
                    {
                        Text = title,
                        FontWeight = FontWeights.SemiBold,
                        Margin = new Thickness(0, list.Children.Count == 0 ? 0 : 12, 0, 2),
                        TextWrapping = TextWrapping.Wrap,
                    });
                    foreach (var command in commands)
                    {
                        var row = new StackPanel { Padding = new Thickness(0, 8, 0, 8), Background = new SolidColorBrush(Colors.Transparent) };
                        row.Children.Add(new TextBlock { Text = command.DisplayName, FontSize = 17, TextTrimming = TextTrimming.CharacterEllipsis });
                        if (!string.IsNullOrWhiteSpace(command.ApplicationName))
                            row.Children.Add(new TextBlock { Text = command.ApplicationName, FontSize = 13, Opacity = 0.6, TextTrimming = TextTrimming.CharacterEllipsis });
                        row.Tapped += async (s, e) =>
                        {
                            if (busy)
                                return;
                            busy = true;
                            error.Visibility = Visibility.Collapsed;
                            status.Text = Loc.F("Apps_Running", command.DisplayName);
                            status.Visibility = Visibility.Visible;
                            try
                            {
                                if (await SlashCommandService.RunContextAsync(channel, command, targetId))
                                {
                                    dialog.Hide();
                                    return;
                                }
                                error.Text = Loc.T("Slash_Failed");
                                error.Visibility = Visibility.Visible;
                            }
                            catch (Exception ex)
                            {
                                VoiceDiagnostics.Log("Приложения: команда", ex);
                                error.Text = Loc.T("Slash_Failed");
                                error.Visibility = Visibility.Visible;
                            }
                            finally
                            {
                                busy = false;
                                status.Visibility = Visibility.Collapsed;
                            }
                        };
                        list.Children.Add(row);
                    }
                }

                async void Load()
                {
                    try
                    {
                        var forMessage = await SlashCommandService.GetContextCommandsAsync(channel, 3);
                        var forUser = message.Author == null || message.Author.Id == DiscordManager.Discord?.CurrentUser?.Id
                            ? (IReadOnlyList<SlashCommandInfo>)Array.Empty<SlashCommandInfo>()
                            : await SlashCommandService.GetContextCommandsAsync(channel, 2);
                        Section(Loc.T("Apps_ForMessage"), forMessage, message.Id);
                        if (message.Author != null)
                        {
                            string name = null;
                            try { name = message.Author.DisplayName; } catch (Exception) { }
                            Section(Loc.F("Apps_ForUser", name ?? message.Author.Username ?? ""), forUser, message.Author.Id);
                        }
                        status.Text = Loc.T("Apps_None");
                        status.Visibility = list.Children.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
                    }
                    catch (Exception ex)
                    {
                        VoiceDiagnostics.Log("Приложения: список", ex);
                        status.Text = Loc.T("Apps_None");
                    }
                }

                Load();
                await dialog.ShowAsync();
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log("Приложения: окно", ex);
            }
            finally
            {
                _isOpen = false;
            }
        }
    }
}
