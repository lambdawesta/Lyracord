using Unicord.Universal.Models.Channels;

namespace Unicord.Universal.Commands.Channels
{
    internal class MuteChannelCommand : DiscordCommand<ChannelViewModel>
    {
        public MuteChannelCommand(ChannelViewModel viewModel) : base(viewModel)
        {
        }

        public override bool CanExecute(object parameter)
        {
            return viewModel?.Channel != null;
        }

        public override async void Execute(object parameter)
        {
            if (viewModel?.Channel == null)
                return;

            if (await Dialogs.NotificationSettingsDialog.ShowForChannelAsync(viewModel.Channel))
                viewModel.NotifyMuteChanged();
        }
    }
}
