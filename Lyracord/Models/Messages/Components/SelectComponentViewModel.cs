using System.Collections.Generic;
using System.Linq;
using DSharpPlus.Entities;
using Unicord.Universal.Models.Emoji;
using Unicord.Universal.Services;
using Windows.UI.Xaml.Controls;

namespace Unicord.Universal.Models.Messages.Components
{
    /// <summary>One choice of a bot's select menu.</summary>
    public sealed class SelectOptionViewModel
    {
        public SelectOptionViewModel(DiscordSelectComponentOption option)
        {
            Value = option.Value;
            Label = option.Label;
            Description = option.Description;
            Emoji = new EmojiViewModel(option.Emoji);
        }

        public string Value { get; }
        public string Label { get; }
        public string Description { get; }
        public bool HasDescription => !string.IsNullOrEmpty(Description);
        public EmojiViewModel Emoji { get; }
        public bool HasEmoji => Emoji.IsValid;
    }

    /// <summary>
    /// A bot's select menu (string select): a list of choices; picking one sends it to the bot like a button press.
    /// Multi-choice menus send the one picked choice (enough for nearly every bot, which accept one or more).
    /// </summary>
    public sealed class SelectComponentViewModel : ComponentViewModelBase
    {
        private readonly DiscordSelectComponent _select;
        private bool _busy;

        public SelectComponentViewModel(DiscordSelectComponent select, MessageViewModel messageViewModel)
            : base(select, messageViewModel)
        {
            _select = select;
            Options = select.Options.Select(o => new SelectOptionViewModel(o)).ToList();
            // a default choice is shown as the prompt, not selected: selecting it would send it at once
            Placeholder = select.Options.FirstOrDefault(o => o.Default)?.Label ?? select.Placeholder ?? Loc.T("Bot_SelectPlaceholder");
        }

        public List<SelectOptionViewModel> Options { get; }
        public string Placeholder { get; }

        public bool CanUse => !_select.Disabled && !_busy;

        public async void OnSelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_busy || !(sender is ComboBox box) || !(box.SelectedItem is SelectOptionViewModel option))
                return;
            _busy = true;
            InvokePropertyChanged(nameof(CanUse));
            var ok = await InteractionService.PressAsync(messageViewModel.Message, _select, new[] { option.Value });
            _busy = false;
            InvokePropertyChanged(nameof(CanUse));
            if (!ok)
            {
                box.SelectedItem = null;
                await InteractionService.ShowFailureAsync();
            }
        }
    }
}
