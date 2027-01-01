using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using DSharpPlus.Entities;
using Unicord.Universal.Extensions;
using Unicord.Universal.Services;
using Unicord.Universal.Utilities;
using Windows.UI.Input;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;

namespace Unicord.Universal.Pages
{
    internal static class ChatActions
    {
        internal static MenuFlyoutItem Item(string key, string glyph, Action action)
        {
            var item = new MenuFlyoutItem
            {
                Text = Loc.T(key),
                Icon = new FontIcon { FontFamily = new FontFamily("Segoe MDL2 Assets"), Glyph = glyph }
            };
            item.Click += (s, e) => action();
            return item;
        }

        internal static void Add(IList<MenuFlyoutItemBase> items, ulong id, Action changed = null)
        {
            var owner = ChatLibrary.Account;
            if (owner == 0 || id == 0)
                return;
            try
            {
                var shelf = ChatLibrary.Snapshot(owner);
                bool favorite = shelf.Favorites.Contains(id);
                bool pinned = shelf.Tiles.Contains(id);
                items.Add(Item(favorite ? "Activity_Remove" : "Activity_Add", favorite ? "\uE735" : "\uE734",
                    () => Apply(favorite ? ChatLibrary.Change.Remove : ChatLibrary.Change.Add)));
                if (favorite)
                    items.Add(Item(pinned ? "Activity_Unpin" : "Activity_Pin", pinned ? "\uE77A" : "\uE718",
                        () => Apply(pinned ? ChatLibrary.Change.Unpin : ChatLibrary.Change.Pin)));
            }
            catch (Exception ex) { VoiceDiagnostics.Log("Избранное: меню", ex); }

            async void Apply(ChatLibrary.Change change)
            {
                if (!ChatLibrary.IsCurrent(owner))
                    return;
                try
                {
                    if (ChatLibrary.Update(owner, id, change))
                        changed?.Invoke();
                    else if (ChatLibrary.IsCurrent(owner))
                        await ErrorAsync("Activity_Limit");
                }
                catch (Exception ex)
                {
                    VoiceDiagnostics.Log("Избранное: изменение", ex);
                    if (ChatLibrary.IsCurrent(owner))
                        await ErrorAsync("Activity_Failed");
                }
            }
        }

        internal static void Attach(FrameworkElement anchor, ulong id, Action changed = null)
        {
            var account = ChatLibrary.Account;
            MenuFlyout open = null;
            void Show()
            {
                if (open != null || !ChatLibrary.IsCurrent(account))
                    return;
                var menu = new MenuFlyout();
                Add(menu.Items, id, changed);
                if (menu.Items.Count == 0)
                    return;
                open = menu;
                menu.Closed += (s, e) => { if (open == menu) open = null; };
                menu.ShowAt(anchor);
            }
            anchor.Holding += (s, e) =>
            {
                if (e.HoldingState != HoldingState.Started)
                    return;
                e.Handled = true;
                Show();
            };
            anchor.RightTapped += (s, e) =>
            {
                e.Handled = true;
                Show();
            };
        }

        internal static Task ErrorAsync(string key)
            => UIUtilities.ShowErrorDialogAsync(Loc.T("Common_Error"), Loc.T(key));

        internal static async Task OpenAsync(Page page, ActivityChat item)
        {
            var client = DiscordManager.Discord;
            bool Active() => page.Frame?.Content == page && ReferenceEquals(client, DiscordManager.Discord)
                             && ChatLibrary.IsCurrent(item.Account);
            if (!Active())
                return;
            try
            {
                if (!client.TryGetCachedChannel(item.ChannelId, out var channel))
                    channel = await client.GetChannelAsync(item.ChannelId);
                if (!Active())
                    return;
                if (!ActivityIndex.CanOpen(channel))
                {
                    await ErrorAsync("Activity_Unavailable");
                    return;
                }
                // A saved voice channel is a text destination. It must not place a call.
                if (channel.IsVoice())
                    await DiscordNavigationService.OpenChatAsync(page.Frame, channel);
                else
                    await DiscordNavigationService.GetForCurrentView().NavigateAsync(channel);
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log("Активность: открыть чат", ex);
                if (Active())
                    await ErrorAsync("Activity_Unavailable");
            }
        }
    }
}
