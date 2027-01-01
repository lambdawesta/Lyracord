using System;
using System.Collections.Generic;
using DSharpPlus.Entities;
using Unicord.Universal.Extensions;
using Unicord.Universal.Models.Channels;
using Unicord.Universal.Pages;
using Unicord.Universal.Services;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;

// The User Control item template is documented at https://go.microsoft.com/fwlink/?LinkId=234236

namespace Unicord.Universal.Controls.Channels
{
    public sealed partial class ChannelPageHeaderControl : UserControl
    {
        public ChannelPageViewModelBase ViewModel
        {
            get { return (ChannelPageViewModelBase)GetValue(ViewModelProperty); }
            set { SetValue(ViewModelProperty, value); }
        }

        public static readonly DependencyProperty ViewModelProperty =
            DependencyProperty.Register("ViewModel", typeof(ChannelPageViewModelBase), typeof(ChannelPageHeaderControl), new PropertyMetadata(null, OnViewModelChanged));

        private static void OnViewModelChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is ChannelPageHeaderControl control)
            {
                control.DataContext = e.NewValue;
                control.Bindings.Update();
                control.UpdateTooltips();
                control.HookWideMenu();
            }
        }

        public ChannelPageHeaderControl()
        {
            this.InitializeComponent();
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            var windowHandle = WindowingService.Current.GetHandle(this);
            //if (SystemPlatform.Mobile)
            //    WindowingService.Current.HandleTitleBarForControl(TopGrid);

            if (!WindowingService.Current.IsMainWindow(windowHandle))
            {
                IconGrid.Visibility = Visibility.Visible;
                WindowingService.Current.HandleTitleBarForWindowControls(TopGrid, TitleBarDrag, TitleBarControls, MainControls);
            }

            HookWideMenu();
            ShowSidebarButtonContainer.Visibility 
                = this.FindParent<DiscordPage>() == null ? Visibility.Collapsed : Visibility.Visible;
            UpdateTooltips();
        }

        private void UpdateTooltips()
        {
            if (ThreadsButton != null)
                ToolTipService.SetToolTip(ThreadsButton, Loc.T("Header_Threads"));
            if (InviteButton != null)
                ToolTipService.SetToolTip(InviteButton, Loc.T("Header_Invite"));
            if (ThreadJoinButton != null)
                ToolTipService.SetToolTip(ThreadJoinButton, Loc.T(ViewModel?.IsJoinedThread == true ? "Threads_Leave" : "Threads_Join"));
        }

        /// <summary>
        /// The title used to stop 220 px before the right edge whatever buttons were shown (three on a forum: the name
        /// was cut off by the empty header). Now the reserved space is the real width of the buttons, and the name
        /// gets what is left, with an ellipsis.
        /// </summary>
        private void OnHeaderLayoutChanged(object sender, SizeChangedEventArgs e)
        {
            try
            {
                // phones: the rarely used buttons go into one menu (the name of a DM was cut to two letters)
                var narrow = TopGrid.ActualWidth > 0 && TopGrid.ActualWidth < 600;
                var wideVisibility = narrow ? Visibility.Collapsed : Visibility.Visible;
                if (WideButtons.Visibility != wideVisibility)
                {
                    WideButtons.Visibility = wideVisibility;
                    NarrowMoreButton.Visibility = narrow ? Visibility.Visible : Visibility.Collapsed;
                    // phones: a taller header with a 40 px avatar and a 22 px name, in proportion with Metro titles
                    TopGrid.MinHeight = narrow ? 60 : 0;
                    UserImage.Width = UserImage.Height = narrow ? 40 : 32;
                    Header.FontSize = narrow ? 22 : 20;
                }

                var buttons = DefaultControls.ActualWidth;
                TitleBarContent.Padding = new Thickness(0, 0, buttons, 0);

                var total = TopGrid.ActualWidth;
                if (total <= 0 || Header.Visibility != Visibility.Visible)
                    return;
                var left = Header.TransformToVisual(TitleBarContent).TransformPoint(new Windows.Foundation.Point(0, 0)).X;
                // the header's own side margins are 8 + 8
                Header.MaxWidth = Math.Max(40, total - buttons - left - 16);
            }
            catch (Exception)
            {
                // layout not ready yet: the next size change sets it
            }
        }

        private void NarrowMenu_Opening(object sender, object e)
        {
            var vm = ViewModel;
            if (vm == null)
                return;
            NarrowMuteItem.Text = Loc.T(vm.Muted ? "Header_NotificationsMuted" : "Header_Notifications");
            NarrowThreadsItem.Text = Loc.T("Header_Threads");
            NarrowThreadsItem.Visibility = vm.ShowThreadsButton ? Visibility.Visible : Visibility.Collapsed;
            NarrowThreadJoinItem.Text = Loc.T(vm.IsJoinedThread ? "Threads_Leave" : "Threads_Join");
            NarrowThreadJoinItem.Visibility = vm.IsThreadChannel ? Visibility.Visible : Visibility.Collapsed;
            NarrowPinsItem.Text = Loc.T("Header_Pins");
            NarrowPinsItem.Visibility = vm.ShowPinsButton ? Visibility.Visible : Visibility.Collapsed;
            NarrowSearchItem.Text = Loc.T("Header_Search");
            NarrowInviteItem.Text = Loc.T("Header_Invite");
            NarrowInviteItem.Visibility = vm.ShowInviteButton ? Visibility.Visible : Visibility.Collapsed;
            NarrowPinStartItem.Text = Loc.T("Header_PinStart");
            NarrowPinStartItem.Visibility = vm.ShowExtendedItems && !vm.IsPinned ? Visibility.Visible : Visibility.Collapsed;
            AddChatItems(NarrowMenu);
        }

        private bool _wideMenuHooked;

        // the "…" menu of wider screens (it is loaded only for text channels) gets the same chat items
        private void HookWideMenu()
        {
            if (_wideMenuHooked || !(MoreOptionsButton?.Flyout is MenuFlyout menu))
                return;
            _wideMenuHooked = true;
            menu.Opening += (s, e) => AddChatItems(menu);
        }

        /// <summary>
        /// A direct chat gets its menu in the header too (until now only on the DM row of the hub): add people,
        /// and for a group its members, rename and leave.
        /// </summary>
        private void AddChatItems(MenuFlyout menu)
        {
            try
            {
                for (var i = menu.Items.Count - 1; i >= 0; i--)
                    if (menu.Items[i].Tag as string == "chat")
                        menu.Items.RemoveAt(i);

                var channel = ViewModel?.Channel;
                if (channel == null)
                    return;
                var items = new List<MenuFlyoutItemBase>();
                ChatActions.Add(items, channel.Id);
                if (channel is DiscordDmChannel dm)
                    GroupDmActions.AddMenuItems(items, dm, null, LeaveChat);
                if (items.Count == 0)
                    return;
                menu.Items.Add(new MenuFlyoutSeparator { Tag = "chat" });
                foreach (var item in items)
                {
                    item.Tag = "chat";
                    menu.Items.Add(item);
                }
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log("Шапка: меню чата", ex);
            }
        }

        // the group was left: back to where the chat was opened from
        private void LeaveChat()
        {
            var frame = this.FindParent<Frame>();
            if (frame == null)
                return;
            if (frame.CanGoBack)
                frame.GoBack();
            else
                frame.Navigate(typeof(HubPage));
        }

        private void ShowSidebarButton_Click(object sender, RoutedEventArgs e)
        {

        }
    }
}
