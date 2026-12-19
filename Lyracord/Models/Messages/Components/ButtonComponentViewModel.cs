using System;
using System.Windows.Input;
using DSharpPlus;
using DSharpPlus.Entities;
using CommunityToolkit.Mvvm.Input;
using Unicord.Universal.Models.Emoji;
using Windows.System;

namespace Unicord.Universal.Models.Messages.Components
{
    public class ButtonComponentViewModel : ComponentViewModelBase
    {
        public ButtonComponentViewModel(DiscordLinkButtonComponent component, MessageViewModel messageViewModel)
            : base(component, messageViewModel)
        {
            Style = ButtonStyle.Link;
            Emoji = new EmojiViewModel(component.Emoji);
            Label = component.Label;
            ShowExternalLinkIcon = true;
            Execute = new AsyncRelayCommand(async () => await Launcher.LaunchUriAsync(new Uri(component.Url)));
        }

        public ButtonComponentViewModel(DiscordButtonComponent component, MessageViewModel messageViewModel)
            : base(component, messageViewModel)
        {
            Style = component.Style;
            Emoji = new EmojiViewModel(component.Emoji);
            Label = component.Label;
            ShowExternalLinkIcon = false;
            // a press goes to the bot (POST /interactions); the button stays busy until the bot answers
            Execute = new AsyncRelayCommand(async () =>
            {
                if (!await Services.InteractionService.PressAsync(messageViewModel.Message, component))
                    await Services.InteractionService.ShowFailureAsync();
            }, () => !component.Disabled);
        }

        public ButtonStyle Style { get; }
        public EmojiViewModel Emoji { get; }
        public string Label { get; }
        public bool HasLabel
            => Label != null;
        public bool ShowExternalLinkIcon { get; }
        public ICommand Execute { get; }
    }
}
