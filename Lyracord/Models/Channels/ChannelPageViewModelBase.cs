using System;
using System.Threading.Tasks;
using System.Windows.Input;
using CommunityToolkit.Mvvm.Input;
using DSharpPlus;
using DSharpPlus.Entities;
using Unicord.Universal.Pages.Subpages;
using Unicord.Universal.Services;
using Unicord.Universal.Utilities;

namespace Unicord.Universal.Models.Channels
{
    public class ChannelPageViewModelBase : ChannelViewModel
    {
        internal ChannelPageViewModelBase(DiscordChannel channel, bool isTransient = false, ViewModelBase parent = null) 
            : base(channel, isTransient, parent)
        {
            CreateCommands();
        }

        internal ChannelPageViewModelBase(ulong channelId, bool isTransient = false, ViewModelBase parent = null)
            : base(channelId, isTransient, parent)
        {
            CreateCommands();
        }

        private void CreateCommands()
        {
            LeftPaneCommand = new RelayCommand(() => SplitPaneService.GetForCurrentView().ToggleLeftPane());
            SearchCommand = new RelayCommand(() => SplitPaneService.GetForCurrentView().ToggleRightPane<SearchPage>(this));
            PinsCommand = new RelayCommand(() => SplitPaneService.GetForCurrentView().ToggleRightPane<PinsPage>(this));
            UserListCommand = new RelayCommand(() => SplitPaneService.GetForCurrentView().ToggleRightPane<UserListPage>(this));
            CallCommand = new AsyncRelayCommand(() => DiscordNavigationService.GetForCurrentView().NavigateToVoiceCallAsync(Channel));
            ThreadsCommand = new AsyncRelayCommand(() => Dialogs.ThreadsDialog.ShowAsync(Channel));
            InviteCommand = new AsyncRelayCommand(() => Dialogs.CreateInviteDialog.ShowForChannelAsync(Channel));
            ToggleJoinThreadCommand = new AsyncRelayCommand(ToggleJoinThreadAsync);
        }

        public bool ShowThreadsButton
            => Channel.Type == ChannelType.Text || Channel.Type == ChannelType.Announcement;

        public bool ShowInviteButton
            => Dialogs.CreateInviteDialog.CanCreateInvite(Channel);

        public bool IsThreadChannel
            => Channel is DiscordThreadChannel;

        public bool IsJoinedThread
            => Channel is DiscordThreadChannel t && t.CurrentMember != null;

        public string ThreadJoinGlyph
            => IsJoinedThread ? "\uE89B" : "\uE710";

        private async Task ToggleJoinThreadAsync()
        {
            if (Channel is not DiscordThreadChannel thread)
                return;

            try
            {
                if (thread.CurrentMember != null)
                    await thread.LeaveThreadAsync();
                else
                    await thread.JoinThreadAsync();

                InvokePropertyChanged(nameof(IsJoinedThread));
                InvokePropertyChanged(nameof(ThreadJoinGlyph));
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log("Ветка: вход/выход", ex);
                await UIUtilities.ShowErrorDialogAsync(Loc.T("Threads_JoinLeaveErrorTitle"), Loc.T("Threads_JoinLeaveError"));
            }
        }

        public ICommand LeftPaneCommand { get; private set; }
        public ICommand SearchCommand { get; private set; }            
        public ICommand PinsCommand { get; private set; }
        public ICommand UserListCommand { get; private set; }
        public ICommand CallCommand { get; private set; }
        public ICommand ThreadsCommand { get; private set; }
        public ICommand InviteCommand { get; private set; }
        public ICommand ToggleJoinThreadCommand { get; private set; }
    }
}
