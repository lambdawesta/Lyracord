using Unicord.Universal.Models.Guild;

namespace Unicord.Universal.Commands.Guild
{
    internal class MuteGuildCommand : DiscordCommand<GuildViewModel>
    {
        public MuteGuildCommand(GuildViewModel viewModel) : base(viewModel)
        {
        }

        public override bool CanExecute(object parameter)
        {
            return viewModel?.Guild != null;
        }

        public override async void Execute(object parameter)
        {
            if (viewModel?.Guild == null)
                return;

            if (await Dialogs.NotificationSettingsDialog.ShowForGuildAsync(viewModel.Guild))
                viewModel.NotifyMuteChanged();
        }
    }
}