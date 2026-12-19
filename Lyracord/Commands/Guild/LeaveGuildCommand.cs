using System;
using System.Threading.Tasks;
using DSharpPlus.Entities;
using Unicord.Universal.Models.Guild;
using Unicord.Universal.Services;
using Unicord.Universal.Utilities;
using Windows.UI;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;

namespace Unicord.Universal.Commands.Guild
{
    /// <summary>
    /// Leaves a server after a confirmation. The owner cannot leave their own server (Discord refuses it),
    /// so the action is not offered to them.
    /// </summary>
    internal class LeaveGuildCommand : DiscordCommand<GuildViewModel>
    {
        public LeaveGuildCommand(GuildViewModel viewModel) : base(viewModel)
        {
        }

        public override bool CanExecute(object parameter)
            => CanLeave(TryGetGuild());

        public override async void Execute(object parameter)
        {
            var guild = TryGetGuild();
            if (CanLeave(guild))
                await ConfirmAndLeaveAsync(guild);
        }

        private DiscordGuild TryGetGuild()
        {
            try { return viewModel?.Guild; }
            catch (Exception) { return null; }
        }

        internal static bool CanLeave(DiscordGuild guild)
        {
            try { return guild != null && !guild.IsOwner; }
            catch (Exception) { return false; }
        }

        /// <summary>Asks first; returns true once the server has been left.</summary>
        internal static async Task<bool> ConfirmAndLeaveAsync(DiscordGuild guild)
        {
            if (!CanLeave(guild))
                return false;

            var dialog = new ContentDialog();
            UIUtilities.ApplyMetroDialogStyle(dialog, Loc.T("LeaveGuild_Title"));

            var panel = new StackPanel();
            panel.Children.Add(new TextBlock
            {
                Text = Loc.F("LeaveGuild_Text", guild.Name),
                TextWrapping = TextWrapping.Wrap,
                FontSize = 15,
            });

            var error = new TextBlock
            {
                Foreground = new SolidColorBrush(Color.FromArgb(255, 0xE8, 0x11, 0x23)),
                FontSize = 13,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 10, 0, 0),
                Visibility = Visibility.Collapsed,
            };
            panel.Children.Add(error);

            var leave = UIUtilities.CreateMetroDialogButton(Loc.T("LeaveGuild_Confirm"), accent: true);
            leave.Background = new SolidColorBrush(Color.FromArgb(255, 0xE8, 0x11, 0x23));
            leave.Margin = new Thickness(0, 0, 6, 0);
            var cancel = UIUtilities.CreateMetroDialogButton(Loc.T("Common_Cancel"), accent: false);
            cancel.Margin = new Thickness(6, 0, 0, 0);

            var buttons = new Grid { Margin = new Thickness(0, 18, 0, 4) };
            buttons.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            buttons.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            buttons.Children.Add(leave);
            Grid.SetColumn(cancel, 1);
            buttons.Children.Add(cancel);
            panel.Children.Add(buttons);
            dialog.Content = panel;

            var left = false;
            cancel.Click += (s, e) => dialog.Hide();
            leave.Click += async (s, e) =>
            {
                leave.IsEnabled = false;
                cancel.IsEnabled = false;
                error.Visibility = Visibility.Collapsed;
                try
                {
                    await guild.LeaveAsync();
                    left = true;
                    dialog.Hide();
                }
                catch (Exception ex)
                {
                    VoiceDiagnostics.Log("Покинуть сервер", ex);
                    error.Text = Loc.T("LeaveGuild_Failed");
                    error.Visibility = Visibility.Visible;
                }
                finally
                {
                    leave.IsEnabled = true;
                    cancel.IsEnabled = true;
                }
            };

            try { await dialog.ShowAsync(); }
            catch (Exception ex) { VoiceDiagnostics.Log("Покинуть сервер: окно", ex); }
            return left;
        }
    }
}
