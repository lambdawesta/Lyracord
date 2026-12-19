using System;
using DSharpPlus.Entities;
using Unicord.Universal.Models.Guild;

namespace Unicord.Universal.Commands.Guild
{
    /// <summary>Opens the server's name / icon / default notifications editor, for those allowed to manage it.</summary>
    internal class EditGuildCommand : DiscordCommand<GuildViewModel>
    {
        public EditGuildCommand(GuildViewModel viewModel) : base(viewModel)
        {
        }

        public override bool CanExecute(object parameter)
            => Dialogs.EditGuildDialog.CanEdit(TryGetGuild());

        public override async void Execute(object parameter)
        {
            var guild = TryGetGuild();
            if (Dialogs.EditGuildDialog.CanEdit(guild))
                await Dialogs.EditGuildDialog.ShowAsync(guild);
        }

        private DiscordGuild TryGetGuild()
        {
            try { return viewModel?.Guild; }
            catch (Exception) { return null; }
        }
    }
}
