using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using DSharpPlus;
using DSharpPlus.Entities;
using Unicord.Universal.Dialogs;
using Unicord.Universal.Utilities;
using Windows.UI;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;

namespace Unicord.Universal.Services
{
    /// <summary>
    /// Group direct messages as the official clients have them: start one with friends, add people (a one-to-one
    /// chat becomes a new group with that person), rename it, leave it. A group holds at most 10 people, you included.
    /// </summary>
    internal static class GroupDmActions
    {
        public const int MaxMembers = 10;

        public static bool IsGroup(DiscordDmChannel dm)
            => dm != null && (dm.Type == ChannelType.Group || (dm.Recipients?.Count ?? 0) > 1);

        /// <summary>
        /// The menu of a direct chat, the same on the DM row of the hub and in the header of the open chat:
        /// add people (or a new group for a one-to-one chat); for a group also its members, rename and leave.
        /// </summary>
        public static void AddMenuItems(IList<MenuFlyoutItemBase> items, DiscordDmChannel dm, Action changed, Action left)
        {
            if (dm == null)
                return;
            var isGroup = IsGroup(dm);
            items.Add(MenuItem(isGroup ? "Group_AddMenu" : "Group_NewWithMenu", "\uE8FA", async () =>
            {
                await AddPeopleAsync(dm);
                changed?.Invoke();
            }));
            if (!isGroup)
                return;
            items.Add(MenuItem("Group_MembersMenu", "\uE716", async () =>
            {
                if (await ShowMembersAsync(dm))
                    changed?.Invoke();
            }));
            items.Add(MenuItem("Group_RenameMenu", "\uE8AC", async () =>
            {
                if (await RenameAsync(dm))
                    changed?.Invoke();
            }));
            items.Add(MenuItem("Group_LeaveMenu", "\uE89B", async () =>
            {
                if (await LeaveAsync(dm))
                    (left ?? changed)?.Invoke();
            }));
        }

        private static MenuFlyoutItem MenuItem(string key, string glyph, Func<Task> action)
        {
            var item = new MenuFlyoutItem
            {
                Text = Loc.T(key),
                Icon = new FontIcon { FontFamily = new FontFamily("Segoe MDL2 Assets"), Glyph = glyph },
            };
            item.Click += async (s, e) =>
            {
                try { await action(); }
                catch (Exception ex) { VoiceDiagnostics.Log("Группа: " + key, ex); }
            };
            return item;
        }

        /// <summary>
        /// Who is in the group: you first, the owner marked. The owner can remove people (a second tap confirms,
        /// a dialog cannot open another one). True when someone was removed.
        /// </summary>
        public static async Task<bool> ShowMembersAsync(DiscordDmChannel dm)
        {
            var client = DiscordManager.Discord;
            if (!IsGroup(dm) || client == null)
                return false;

            var me = client.CurrentUser;
            var isOwner = me != null && dm.OwnerId == me.Id;
            var people = new List<DiscordUser>();
            if (me != null)
                people.Add(me);
            people.AddRange((dm.Recipients ?? new List<DiscordUser>()).Where(u => u != null && u.Id != me?.Id));

            var dialog = new ContentDialog();
            UIUtilities.ApplyMetroDialogStyle(dialog, Loc.F("Group_MembersTitle", people.Count));
            var list = new StackPanel();
            var error = ErrorText();
            var removed = false;

            Grid Row(DiscordUser user)
            {
                var grid = new Grid { Padding = new Thickness(0, 8, 0, 8) };
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                string name = null, username = null;
                try { name = user.DisplayName; } catch (Exception) { }
                try { username = user.Username; } catch (Exception) { }
                var sub = string.IsNullOrEmpty(username) ? "" : "@" + username;
                if (user.Id == dm.OwnerId)
                    sub += (sub.Length > 0 ? " · " : "") + Loc.T("Group_Owner");
                if (user.Id == me?.Id)
                    sub += (sub.Length > 0 ? " · " : "") + Loc.T("Group_You");

                var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
                text.Children.Add(new TextBlock
                {
                    Text = string.IsNullOrWhiteSpace(name) ? (username ?? user.Id.ToString()) : name,
                    FontSize = 17,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                });
                text.Children.Add(new TextBlock { Text = sub, FontSize = 13, Opacity = 0.6, TextTrimming = TextTrimming.CharacterEllipsis });
                grid.Children.Add(text);

                if (isOwner && user.Id != me.Id)
                {
                    var kick = new Button
                    {
                        Content = Loc.T("Group_Remove"),
                        Margin = new Thickness(8, 0, 0, 0),
                        VerticalAlignment = VerticalAlignment.Center,
                    };
                    var armed = false;
                    kick.Click += async (s, e) =>
                    {
                        if (!armed)
                        {
                            armed = true;
                            kick.Content = Loc.T("Group_RemoveConfirm");
                            kick.Background = new SolidColorBrush(Color.FromArgb(255, 0xE8, 0x11, 0x23));
                            kick.Foreground = new SolidColorBrush(Colors.White);
                            return;
                        }
                        kick.IsEnabled = false;
                        error.Visibility = Visibility.Collapsed;
                        try
                        {
                            await client.RemoveGroupDmRecipientAsync(dm.Id, user.Id);
                            list.Children.Remove(grid);
                            removed = true;
                        }
                        catch (Exception ex)
                        {
                            VoiceDiagnostics.Log("Группа: исключить участника", ex);
                            error.Text = Loc.T("Group_RemoveFailed");
                            error.Visibility = Visibility.Visible;
                            kick.IsEnabled = true;
                        }
                    };
                    Grid.SetColumn(kick, 1);
                    grid.Children.Add(kick);
                }
                return grid;
            }

            foreach (var user in people)
                list.Children.Add(Row(user));

            var close = UIUtilities.CreateMetroDialogButton(Loc.T("Common_Close"), accent: false);
            close.HorizontalAlignment = HorizontalAlignment.Stretch;
            close.Margin = new Thickness(0, 18, 0, 4);
            close.Click += (s, e) => dialog.Hide();

            var panel = new StackPanel();
            panel.Children.Add(new ScrollViewer
            {
                Content = list,
                MaxHeight = 360,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            });
            panel.Children.Add(error);
            panel.Children.Add(close);
            dialog.Content = panel;

            try { await dialog.ShowAsync(); }
            catch (Exception ex) { VoiceDiagnostics.Log("Группа: окно участников", ex); }
            return removed;
        }

        /// <summary>Friends picked → a new group (or the one-to-one chat when only one was picked), then opened.</summary>
        public static async Task NewGroupAsync()
        {
            var picked = await FriendPickerDialog.PickAsync(Loc.T("Group_NewTitle"), Loc.T("Group_Create"), MaxMembers - 1);
            if (picked == null || picked.Count == 0)
                return;
            await CreateAndOpenAsync(picked.Select(u => u.Id).ToList());
        }

        /// <summary>
        /// "Add people": into the group itself, or for a one-to-one chat a new group with that person and the
        /// ones picked (Discord does not turn a one-to-one chat into a group).
        /// </summary>
        public static async Task AddPeopleAsync(DiscordDmChannel dm)
        {
            var client = DiscordManager.Discord;
            if (dm == null || client == null)
                return;

            var members = (dm.Recipients ?? new List<DiscordUser>()).Where(u => u != null).Select(u => u.Id).ToList();
            var room = MaxMembers - 1 - members.Count;
            if (room <= 0)
            {
                await UIUtilities.ShowErrorDialogAsync(Loc.T("Group_FullTitle"), Loc.T("Group_Full"));
                return;
            }

            var picked = await FriendPickerDialog.PickAsync(Loc.T("Group_AddTitle"), Loc.T("Group_Add"), room, excludeIds: members);
            if (picked == null || picked.Count == 0)
                return;

            if (!IsGroup(dm))
            {
                await CreateAndOpenAsync(members.Concat(picked.Select(u => u.Id)).Distinct().ToList());
                return;
            }

            var failed = 0;
            foreach (var user in picked)
            {
                try
                {
                    await client.AddGroupDmRecipientAsync(dm.Id, user.Id);
                }
                catch (Exception ex)
                {
                    failed++;
                    VoiceDiagnostics.Log("Группа: добавить участника", ex);
                }
            }
            if (failed > 0)
                await UIUtilities.ShowErrorDialogAsync(Loc.T("Group_FailedTitle"), Loc.F("Group_AddFailed", failed));
        }

        private static async Task CreateAndOpenAsync(IReadOnlyList<ulong> ids)
        {
            var client = DiscordManager.Discord;
            if (client == null)
                return;
            try
            {
                var channel = await client.CreateGroupDmAsync(ids);
                await DiscordNavigationService.GetForCurrentView().NavigateAsync(channel);
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log("Группа: создание", ex);
                await UIUtilities.ShowErrorDialogAsync(Loc.T("Group_FailedTitle"), Loc.T("Group_CreateFailed"));
            }
        }

        /// <summary>A new name for the group; an empty one goes back to the members' names.</summary>
        public static async Task<bool> RenameAsync(DiscordDmChannel dm)
        {
            var client = DiscordManager.Discord;
            if (!IsGroup(dm) || client == null)
                return false;

            var dialog = new ContentDialog();
            UIUtilities.ApplyMetroDialogStyle(dialog, Loc.T("Group_RenameTitle"));
            var box = new TextBox
            {
                Text = dm.Name ?? "",
                PlaceholderText = Loc.T("Group_RenamePlaceholder"),
                MaxLength = 100,
            };
            var error = ErrorText();
            var save = UIUtilities.CreateMetroDialogButton(Loc.T("Group_Save"), accent: true);
            var cancel = UIUtilities.CreateMetroDialogButton(Loc.T("Common_Cancel"), accent: false);
            dialog.Content = Panel(box, error, save, cancel);

            var saved = false;
            cancel.Click += (s, e) => dialog.Hide();
            save.Click += async (s, e) =>
            {
                save.IsEnabled = cancel.IsEnabled = box.IsEnabled = false;
                error.Visibility = Visibility.Collapsed;
                try
                {
                    await client.RenameGroupDmAsync(dm.Id, box.Text);
                    saved = true;
                    dialog.Hide();
                }
                catch (Exception ex)
                {
                    VoiceDiagnostics.Log("Группа: переименовать", ex);
                    error.Text = Loc.T("Group_RenameFailed");
                    error.Visibility = Visibility.Visible;
                }
                finally
                {
                    save.IsEnabled = cancel.IsEnabled = box.IsEnabled = true;
                }
            };

            try { await dialog.ShowAsync(); }
            catch (Exception ex) { VoiceDiagnostics.Log("Группа: окно имени", ex); }
            return saved;
        }

        /// <summary>Asks first; true once the group has been left.</summary>
        public static async Task<bool> LeaveAsync(DiscordDmChannel dm)
        {
            var client = DiscordManager.Discord;
            if (!IsGroup(dm) || client == null)
                return false;

            var dialog = new ContentDialog();
            UIUtilities.ApplyMetroDialogStyle(dialog, Loc.T("Group_LeaveTitle"));
            var text = new TextBlock { Text = Loc.T("Group_LeaveText"), TextWrapping = TextWrapping.Wrap, FontSize = 15 };
            var error = ErrorText();
            var leave = UIUtilities.CreateMetroDialogButton(Loc.T("Group_LeaveConfirm"), accent: true);
            leave.Background = new SolidColorBrush(Color.FromArgb(255, 0xE8, 0x11, 0x23));
            var cancel = UIUtilities.CreateMetroDialogButton(Loc.T("Common_Cancel"), accent: false);
            dialog.Content = Panel(text, error, leave, cancel);

            var left = false;
            cancel.Click += (s, e) => dialog.Hide();
            leave.Click += async (s, e) =>
            {
                leave.IsEnabled = cancel.IsEnabled = false;
                error.Visibility = Visibility.Collapsed;
                try
                {
                    await client.LeaveGroupDmAsync(dm.Id);
                    left = true;
                    dialog.Hide();
                }
                catch (Exception ex)
                {
                    VoiceDiagnostics.Log("Группа: покинуть", ex);
                    error.Text = Loc.T("Group_LeaveFailed");
                    error.Visibility = Visibility.Visible;
                }
                finally
                {
                    leave.IsEnabled = cancel.IsEnabled = true;
                }
            };

            try { await dialog.ShowAsync(); }
            catch (Exception ex) { VoiceDiagnostics.Log("Группа: окно выхода", ex); }
            return left;
        }

        private static TextBlock ErrorText() => new TextBlock
        {
            Foreground = new SolidColorBrush(Color.FromArgb(255, 0xE8, 0x11, 0x23)),
            FontSize = 13,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 10, 0, 0),
            Visibility = Visibility.Collapsed,
        };

        private static StackPanel Panel(FrameworkElement body, TextBlock error, Button primary, Button cancel)
        {
            var panel = new StackPanel();
            panel.Children.Add(body);
            panel.Children.Add(error);
            primary.Margin = new Thickness(0, 0, 6, 0);
            cancel.Margin = new Thickness(6, 0, 0, 0);
            var buttons = new Grid { Margin = new Thickness(0, 18, 0, 4) };
            buttons.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            buttons.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            buttons.Children.Add(primary);
            Grid.SetColumn(cancel, 1);
            buttons.Children.Add(cancel);
            panel.Children.Add(buttons);
            return panel;
        }
    }
}
