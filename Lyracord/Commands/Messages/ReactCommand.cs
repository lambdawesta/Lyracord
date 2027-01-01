using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading.Tasks;
using Unicord.Universal.Models.Emoji;
using Unicord.Universal.Models.Messages;
using Unicord.Universal.Services;
using Unicord.Universal.Utilities;

namespace Unicord.Universal.Commands.Messages
{
    internal class ReactCommand : DiscordCommand<MessageViewModel>
    {
        // The same message can be open in more than one window.
        private static readonly ConcurrentDictionary<(ulong user, ulong message, string emoji), byte> Pending =
            new ConcurrentDictionary<(ulong, ulong, string), byte>();

        public ReactCommand(MessageViewModel message)
            : base(message)
        {
        }

        internal static string NormalizeUnicode(string name) => name?.Replace("\uFE0F", "");

        public override bool CanExecute(object parameter)
            => parameter is EmojiViewModel;

        public override async void Execute(object parameter)
        {
            if (parameter is not EmojiViewModel emoji || discord == null ||
                !ReferenceEquals(discord, DiscordManager.Discord) || viewModel.Parent?.IsVisible == false)
                return;

            var version = viewModel.Parent?.ViewVersion ?? 0;
            try
            {
                var requested = emoji.DiscordEmoji;
                var message = viewModel.Message;
                if (requested == null || message == null)
                    return;

                var name = requested.Id == 0 ? NormalizeUnicode(requested.Name) : requested.Id.ToString();
                var key = (discord.CurrentUser.Id, message.Id, name);
                if (!Pending.TryAdd(key, 0))
                    return;

                try
                {
                    var mine = message.Reactions?.FirstOrDefault(r => r.IsMe && r.Emoji != null &&
                        r.Emoji.Id == requested.Id && (requested.Id != 0 || NormalizeUnicode(r.Emoji.Name) == name));
                    if (mine != null)
                        await message.DeleteOwnReactionAsync(mine.Emoji);
                    else
                        await message.CreateReactionAsync(requested);

                    // A second tap can arrive between REST completion and the gateway echo.
                    await Task.Delay(450);
                }
                finally
                {
                    Pending.TryRemove(key, out _);
                }
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log("Сообщение: реакция", ex);
                if (ReferenceEquals(discord, DiscordManager.Discord) && viewModel.Parent?.IsCurrentView(version) != false)
                    await UIUtilities.ShowErrorDialogAsync(Loc.T("Common_Error"), Loc.T("Reaction_Failed"));
            }
        }
    }
}
