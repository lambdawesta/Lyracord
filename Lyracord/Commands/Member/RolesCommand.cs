using Unicord.Universal.Dialogs;
using Unicord.Universal.Models.User;
using Unicord.Universal.Services;

namespace Unicord.Universal.Commands.Members
{
    /// <summary>"Roles" in a member's menu: the roles below yours can be given or taken.</summary>
    public class RolesCommand : DiscordCommand<UserViewModel>
    {
        public RolesCommand(UserViewModel viewModel) : base(viewModel)
        {
        }

        public override bool CanExecute(object parameter)
            => GuildManage.CanManageMemberRoles(viewModel.Member);

        public override async void Execute(object parameter)
        {
            var member = viewModel.Member;
            if (member != null)
                await RolesDialog.ShowForMemberAsync(member);
        }
    }
}
