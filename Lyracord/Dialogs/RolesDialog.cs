using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using DSharpPlus;
using DSharpPlus.Entities;
using Unicord.Universal.Services;
using Unicord.Universal.Utilities;
using Windows.UI;
using Windows.UI.Text;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;

namespace Unicord.Universal.Dialogs
{
    /// <summary>
    /// Server roles as in the official clients: the list (highest first), a new role, and per role its name, colour,
    /// "shown apart", "anyone can mention", permissions, place in the list and deletion. Plus the roles of one member.
    /// A dialog cannot open another one, so the list closes while a role is edited and opens again after.
    /// </summary>
    internal static class RolesDialog
    {
        private static bool _isOpen;

        private static readonly SolidColorBrush Danger = new SolidColorBrush(Color.FromArgb(255, 0xE8, 0x11, 0x23));

        /// <summary>Discord's own role colours; 0 = no colour.</summary>
        private static readonly int[] Swatches =
        {
            0, 0x1ABC9C, 0x2ECC71, 0x3498DB, 0x9B59B6, 0xE91E63, 0xF1C40F, 0xE67E22, 0xE74C3C, 0x95A5A6, 0x607D8B,
            0x11806A, 0x1F8B4C, 0x206694, 0x71368A, 0xAD1457, 0xC27C0E, 0xA84300, 0x992D22, 0x979C9F, 0x546E7A,
        };

        private sealed class Perm
        {
            public ulong Bit;
            public string Key;
            public Perm(int bit, string key) { Bit = 1UL << bit; Key = key; }
        }

        /// <summary>The permissions people change, grouped as in the official clients (names in Perm_* strings).</summary>
        private static readonly (string Group, Perm[] Perms)[] PermGroups =
        {
            ("PermGroup_General", new[]
            {
                new Perm(10, "Perm_ViewChannel"), new Perm(4, "Perm_ManageChannels"), new Perm(28, "Perm_ManageRoles"),
                new Perm(30, "Perm_ManageExpressions"), new Perm(7, "Perm_ViewAuditLog"), new Perm(29, "Perm_ManageWebhooks"),
                new Perm(5, "Perm_ManageGuild"),
            }),
            ("PermGroup_Members", new[]
            {
                new Perm(0, "Perm_CreateInvite"), new Perm(26, "Perm_ChangeNickname"), new Perm(27, "Perm_ManageNicknames"),
                new Perm(1, "Perm_KickMembers"), new Perm(2, "Perm_BanMembers"), new Perm(40, "Perm_ModerateMembers"),
            }),
            ("PermGroup_Text", new[]
            {
                new Perm(11, "Perm_SendMessages"), new Perm(38, "Perm_SendInThreads"), new Perm(35, "Perm_CreatePublicThreads"),
                new Perm(36, "Perm_CreatePrivateThreads"), new Perm(14, "Perm_EmbedLinks"), new Perm(15, "Perm_AttachFiles"),
                new Perm(6, "Perm_AddReactions"), new Perm(18, "Perm_ExternalEmojis"), new Perm(37, "Perm_ExternalStickers"),
                new Perm(17, "Perm_MentionEveryone"), new Perm(13, "Perm_ManageMessages"), new Perm(34, "Perm_ManageThreads"),
                new Perm(16, "Perm_ReadHistory"), new Perm(31, "Perm_UseCommands"), new Perm(46, "Perm_VoiceMessages"),
                new Perm(49, "Perm_SendPolls"),
            }),
            ("PermGroup_Voice", new[]
            {
                new Perm(20, "Perm_Connect"), new Perm(21, "Perm_Speak"), new Perm(9, "Perm_Stream"),
                new Perm(42, "Perm_Soundboard"), new Perm(25, "Perm_VoiceActivity"), new Perm(8, "Perm_PrioritySpeaker"),
                new Perm(22, "Perm_MuteMembers"), new Perm(23, "Perm_DeafenMembers"), new Perm(24, "Perm_MoveMembers"),
            }),
            ("PermGroup_Events", new[]
            {
                new Perm(44, "Perm_CreateEvents"), new Perm(33, "Perm_ManageEvents"),
            }),
            ("PermGroup_Advanced", new[]
            {
                new Perm(3, "Perm_Administrator"),
            }),
        };

        /// <summary>The name of a permission bit (for the audit log), or null when it is not one of the listed ones.</summary>
        internal static string PermissionName(int bit)
        {
            foreach (var (_, perms) in PermGroups)
                foreach (var p in perms)
                    if (p.Bit == 1UL << bit)
                        return Loc.T(p.Key);
            return null;
        }

        internal static Color RoleColor(DiscordRole role)
        {
            var v = role?.Color.Value ?? 0;
            return v == 0 ? Color.FromArgb(255, 0x99, 0xAA, 0xB5) : Color.FromArgb(255, (byte)(v >> 16), (byte)(v >> 8), (byte)v);
        }

        private static List<DiscordRole> SortedRoles(DiscordGuild guild)
        {
            try
            {
                return guild.Roles.Values.Where(r => r != null)
                    .OrderByDescending(r => r.Position).ThenBy(r => r.Id).ToList();
            }
            catch (Exception)
            {
                return new List<DiscordRole>();
            }
        }

        // ------------------------------------------------------------------ the list

        public static async Task ShowAsync(DiscordGuild guild)
        {
            if (_isOpen || guild == null)
                return;
            _isOpen = true;
            try
            {
                while (true)
                {
                    var (role, create) = await PickRoleAsync(guild);
                    if (create)
                        role = await CreateRoleAsync(guild);
                    if (role == null)
                        break;
                    await EditRoleAsync(guild, role);
                    // the gateway brings the change a moment later
                    await Task.Delay(400);
                }
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log("Роли сервера", ex);
            }
            finally
            {
                _isOpen = false;
            }
        }

        private static async Task<(DiscordRole role, bool create)> PickRoleAsync(DiscordGuild guild)
        {
            var dialog = new ContentDialog();
            UIUtilities.ApplyMetroDialogStyle(dialog, Loc.T("Roles_Title"));
            DiscordRole picked = null;
            var create = false;

            var panel = new StackPanel();
            var canManage = GuildManage.Has(guild, GuildManage.ManageRoles);
            if (canManage)
            {
                var add = UIUtilities.CreateMetroDialogButton(Loc.T("Roles_Create"), accent: true);
                add.HorizontalAlignment = HorizontalAlignment.Stretch;
                add.Margin = new Thickness(0, 0, 0, 10);
                add.Click += (s, e) => { create = true; dialog.Hide(); };
                panel.Children.Add(add);
            }

            var roles = SortedRoles(guild);
            panel.Children.Add(new TextBlock
            {
                Text = Loc.F("Roles_Count", roles.Count),
                FontSize = 13,
                Opacity = 0.6,
                Margin = new Thickness(0, 0, 0, 4),
            });

            foreach (var role in roles)
            {
                var editable = GuildManage.CanEditRole(guild, role);
                var row = new Grid { Padding = new Thickness(0, 9, 0, 9), Background = new SolidColorBrush(Colors.Transparent) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                row.Children.Add(new Windows.UI.Xaml.Shapes.Ellipse
                {
                    Width = 14,
                    Height = 14,
                    Fill = new SolidColorBrush(RoleColor(role)),
                    Margin = new Thickness(0, 0, 12, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                });
                var name = new TextBlock
                {
                    Text = GuildManage.IsEveryone(guild, role) ? "@everyone" : role.Name ?? "",
                    FontSize = 17,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                Grid.SetColumn(name, 1);
                row.Children.Add(name);

                var note = role.IsManaged ? Loc.T("Roles_Bot") : !editable && canManage ? Loc.T("Roles_Above") : null;
                if (note != null)
                {
                    var noteText = new TextBlock
                    {
                        Text = note,
                        FontSize = 13,
                        Opacity = 0.6,
                        Margin = new Thickness(8, 0, 0, 0),
                        VerticalAlignment = VerticalAlignment.Center,
                    };
                    Grid.SetColumn(noteText, 2);
                    row.Children.Add(noteText);
                }

                if (editable)
                {
                    row.Tapped += (s, e) => { picked = role; dialog.Hide(); };
                }
                else
                {
                    row.Opacity = 0.55;
                }
                panel.Children.Add(row);
            }

            if (!canManage)
            {
                panel.Children.Add(new TextBlock
                {
                    Text = Loc.T("Roles_NoPermission"),
                    FontSize = 13,
                    Opacity = 0.7,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 10, 0, 0),
                });
            }

            var close = UIUtilities.CreateMetroDialogButton(Loc.T("Common_Close"), accent: false);
            close.HorizontalAlignment = HorizontalAlignment.Stretch;
            close.Margin = new Thickness(0, 16, 0, 4);
            close.Click += (s, e) => dialog.Hide();
            panel.Children.Add(close);

            dialog.Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            await dialog.ShowAsync();
            return (picked, create);
        }

        private static async Task<DiscordRole> CreateRoleAsync(DiscordGuild guild)
        {
            try
            {
                return await guild.CreateRoleAsync(Loc.T("Roles_NewName"));
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log("Роли: создание", ex);
                await UIUtilities.ShowErrorDialogAsync(Loc.T("Roles_FailedTitle"), Loc.T("Roles_CreateFailed"));
                return null;
            }
        }

        // ------------------------------------------------------------------ one role

        private static async Task EditRoleAsync(DiscordGuild guild, DiscordRole role)
        {
            var client = DiscordManager.Discord;
            var everyone = GuildManage.IsEveryone(guild, role);
            var mine = GuildManage.MyPermissions(guild);
            var bits = unchecked((ulong)(long)role.Permissions);
            var color = role.Color.Value;

            var dialog = new ContentDialog();
            UIUtilities.ApplyMetroDialogStyle(dialog, everyone ? "@everyone" : Loc.T("Roles_EditTitle"));
            var panel = new StackPanel();

            // name
            var nameBox = new TextBox
            {
                Header = Loc.T("Roles_Name"),
                Text = role.Name ?? "",
                MaxLength = 100,
                IsEnabled = !everyone,
                Margin = new Thickness(0, 0, 0, 12),
            };
            if (!everyone)
                panel.Children.Add(nameBox);

            // colour
            var swatchButtons = new List<(Button button, int value)>();
            var hexBox = new TextBox { Width = 110, HorizontalAlignment = HorizontalAlignment.Left, MaxLength = 7 };
            var colorPreview = new Windows.UI.Xaml.Shapes.Ellipse { Width = 22, Height = 22, Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            var settingHex = false;
            void ShowColor()
            {
                foreach (var (button, value) in swatchButtons)
                    button.BorderBrush = new SolidColorBrush(value == color ? Colors.White : Colors.Transparent);
                colorPreview.Fill = new SolidColorBrush(color == 0 ? Color.FromArgb(255, 0x99, 0xAA, 0xB5)
                    : Color.FromArgb(255, (byte)(color >> 16), (byte)(color >> 8), (byte)color));
                settingHex = true;
                hexBox.Text = color == 0 ? "" : "#" + color.ToString("X6", CultureInfo.InvariantCulture);
                settingHex = false;
            }
            if (!everyone)
            {
                panel.Children.Add(new TextBlock { Text = Loc.T("Roles_Color"), Margin = new Thickness(0, 0, 0, 6) });
                var grid = new VariableSizedWrapGrid { Orientation = Orientation.Horizontal, ItemWidth = 42, ItemHeight = 42 };
                foreach (var value in Swatches)
                {
                    var button = new Button
                    {
                        Width = 36,
                        Height = 36,
                        Padding = new Thickness(0),
                        BorderThickness = new Thickness(3),
                        Background = new SolidColorBrush(value == 0 ? Color.FromArgb(255, 0x99, 0xAA, 0xB5)
                            : Color.FromArgb(255, (byte)(value >> 16), (byte)(value >> 8), (byte)value)),
                        Content = value == 0 ? new TextBlock { Text = "∅", Foreground = new SolidColorBrush(Colors.White) } : null,
                    };
                    var v = value;
                    button.Click += (s, e) => { color = v; ShowColor(); };
                    swatchButtons.Add((button, value));
                    grid.Children.Add(button);
                }
                panel.Children.Add(grid);

                var hexRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 12) };
                hexBox.PlaceholderText = "#RRGGBB";
                hexBox.TextChanged += (s, e) =>
                {
                    if (settingHex)
                        return;
                    var t = (hexBox.Text ?? "").Trim().TrimStart('#');
                    if (t.Length == 6 && int.TryParse(t, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var parsed))
                    {
                        color = parsed;
                        foreach (var (button, value) in swatchButtons)
                            button.BorderBrush = new SolidColorBrush(value == color ? Colors.White : Colors.Transparent);
                        colorPreview.Fill = new SolidColorBrush(Color.FromArgb(255, (byte)(color >> 16), (byte)(color >> 8), (byte)color));
                    }
                };
                hexRow.Children.Add(hexBox);
                hexRow.Children.Add(colorPreview);
                panel.Children.Add(hexRow);
                ShowColor();
            }

            // flags
            var hoist = new CheckBox { Content = Wrap(Loc.T("Roles_Hoist")), IsChecked = role.IsHoisted };
            var mentionable = new CheckBox { Content = Wrap(Loc.T("Roles_Mentionable")), IsChecked = role.IsMentionable };
            if (!everyone)
            {
                panel.Children.Add(hoist);
                panel.Children.Add(mentionable);
            }

            // permissions, folded so that a quick rename does not need scrolling past forty switches
            var permBoxes = new List<(CheckBox box, ulong bit)>();
            var permPanel = new StackPanel { Visibility = Visibility.Collapsed };
            foreach (var (group, perms) in PermGroups)
            {
                permPanel.Children.Add(new TextBlock
                {
                    Text = Loc.T(group),
                    FontWeight = FontWeights.SemiBold,
                    Margin = new Thickness(0, 12, 0, 2),
                });
                foreach (var p in perms)
                {
                    var box = new CheckBox
                    {
                        Content = Wrap(Loc.T(p.Key)),
                        IsChecked = (bits & p.Bit) != 0,
                        // Discord does not let anyone hand out a permission they do not have
                        IsEnabled = (mine & p.Bit) != 0,
                    };
                    permBoxes.Add((box, p.Bit));
                    permPanel.Children.Add(box);
                }
            }
            permPanel.Children.Add(new TextBlock
            {
                Text = Loc.T("Roles_PermNote"),
                FontSize = 13,
                Opacity = 0.6,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 8, 0, 0),
            });
            string PermSummary() => Loc.F("Roles_Permissions", permBoxes.Count(x => x.box.IsChecked == true), permBoxes.Count);
            var permToggle = new Button
            {
                Content = PermSummary() + "  ▾",
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(0, 12, 0, 0),
            };
            permToggle.Click += (s, e) =>
            {
                var open = permPanel.Visibility != Visibility.Visible;
                permPanel.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
                permToggle.Content = PermSummary() + (open ? "  ▴" : "  ▾");
            };
            panel.Children.Add(permToggle);
            panel.Children.Add(permPanel);

            // place in the list
            var error = new TextBlock
            {
                Foreground = Danger,
                FontSize = 13,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 10, 0, 0),
                Visibility = Visibility.Collapsed,
            };
            if (!everyone)
            {
                var moveRow = new Grid { Margin = new Thickness(0, 14, 0, 0) };
                moveRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                moveRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                var up = new Button { Content = Loc.T("Roles_MoveUp"), HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, 0, 4, 0) };
                var down = new Button { Content = Loc.T("Roles_MoveDown"), HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(4, 0, 0, 0) };
                Grid.SetColumn(down, 1);
                moveRow.Children.Add(up);
                moveRow.Children.Add(down);
                async void Move(bool upwards)
                {
                    up.IsEnabled = down.IsEnabled = false;
                    error.Visibility = Visibility.Collapsed;
                    try
                    {
                        if (!await MoveAsync(client, guild, role, upwards))
                        {
                            error.Text = Loc.T(upwards ? "Roles_CantMoveUp" : "Roles_CantMoveDown");
                            error.Visibility = Visibility.Visible;
                        }
                    }
                    catch (Exception ex)
                    {
                        VoiceDiagnostics.Log("Роли: порядок", ex);
                        error.Text = Loc.T("Roles_MoveFailed");
                        error.Visibility = Visibility.Visible;
                    }
                    finally
                    {
                        up.IsEnabled = down.IsEnabled = true;
                    }
                }
                up.Click += (s, e) => Move(true);
                down.Click += (s, e) => Move(false);
                panel.Children.Add(moveRow);
            }

            panel.Children.Add(error);

            var save = UIUtilities.CreateMetroDialogButton(Loc.T("Common_Save"), accent: true);
            var cancel = UIUtilities.CreateMetroDialogButton(Loc.T("Common_Cancel"), accent: false);
            save.Margin = new Thickness(0, 0, 6, 0);
            cancel.Margin = new Thickness(6, 0, 0, 0);
            var buttons = new Grid { Margin = new Thickness(0, 16, 0, 4) };
            buttons.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            buttons.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Grid.SetColumn(cancel, 1);
            buttons.Children.Add(save);
            buttons.Children.Add(cancel);
            panel.Children.Add(buttons);

            if (!everyone && !role.IsManaged)
            {
                var delete = new Button
                {
                    Content = Loc.T("Roles_Delete"),
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    Margin = new Thickness(0, 10, 0, 4),
                    Foreground = Danger,
                };
                var armed = false;
                delete.Click += async (s, e) =>
                {
                    if (!armed)
                    {
                        armed = true;
                        delete.Content = Loc.T("Roles_DeleteConfirm");
                        delete.Background = Danger;
                        delete.Foreground = new SolidColorBrush(Colors.White);
                        return;
                    }
                    delete.IsEnabled = save.IsEnabled = false;
                    error.Visibility = Visibility.Collapsed;
                    try
                    {
                        await role.DeleteAsync();
                        dialog.Hide();
                    }
                    catch (Exception ex)
                    {
                        VoiceDiagnostics.Log("Роли: удаление", ex);
                        error.Text = Loc.T("Roles_DeleteFailed");
                        error.Visibility = Visibility.Visible;
                        delete.IsEnabled = save.IsEnabled = true;
                    }
                };
                panel.Children.Add(delete);
            }

            cancel.Click += (s, e) => dialog.Hide();
            save.Click += async (s, e) =>
            {
                var name = (nameBox.Text ?? "").Trim();
                if (!everyone && name.Length == 0)
                {
                    error.Text = Loc.T("Roles_NameEmpty");
                    error.Visibility = Visibility.Visible;
                    return;
                }
                // bits the dialog does not show (newer or rare ones) stay as they were
                var newBits = bits;
                foreach (var (box, bit) in permBoxes)
                    newBits = box.IsChecked == true ? newBits | bit : newBits & ~bit;

                save.IsEnabled = cancel.IsEnabled = false;
                error.Visibility = Visibility.Collapsed;
                try
                {
                    await role.ModifyAsync(
                        name: everyone || name == role.Name ? null : name,
                        permissions: newBits == bits ? (Permissions?)null : (Permissions)unchecked((long)newBits),
                        color: everyone || color == role.Color.Value ? (DiscordColor?)null : new DiscordColor(color),
                        hoist: everyone || hoist.IsChecked == role.IsHoisted ? null : hoist.IsChecked,
                        mentionable: everyone || mentionable.IsChecked == role.IsMentionable ? null : mentionable.IsChecked);
                    dialog.Hide();
                }
                catch (Exception ex)
                {
                    VoiceDiagnostics.Log("Роли: сохранение", ex);
                    error.Text = Loc.T("Roles_SaveFailed");
                    error.Visibility = Visibility.Visible;
                }
                finally
                {
                    save.IsEnabled = cancel.IsEnabled = true;
                }
            };

            dialog.Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            try { await dialog.ShowAsync(); }
            catch (Exception ex) { VoiceDiagnostics.Log("Роли: окно роли", ex); }
        }

        /// <summary>
        /// Swaps the role with its neighbour above or below. False when that is not allowed: the top of what the
        /// user may move, or the bottom (just above @everyone).
        /// </summary>
        private static async Task<bool> MoveAsync(DiscordClient client, DiscordGuild guild, DiscordRole role, bool upwards)
        {
            if (client == null)
                return false;
            var roles = SortedRoles(guild).Where(r => !GuildManage.IsEveryone(guild, r)).ToList();
            var index = roles.FindIndex(r => r.Id == role.Id);
            var other = upwards ? index - 1 : index + 1;
            if (index < 0 || other < 0 || other >= roles.Count)
                return false;
            var neighbour = roles[other];
            if (!GuildManage.CanEditRole(guild, neighbour))
                return false;

            var a = role.Position;
            var b = neighbour.Position;
            if (a == b)
                b = upwards ? a + 1 : Math.Max(1, a - 1);
            await client.MoveRolesAsync(guild.Id, new[]
            {
                new KeyValuePair<ulong, int>(role.Id, b),
                new KeyValuePair<ulong, int>(neighbour.Id, a),
            });
            // the cached positions change only when the gateway reports it; until then a next move would send
            // the same swap again, so the buttons stay off a moment (Discord may renumber, hence the time limit)
            for (var wait = 0; wait < 30 && role.Position == a; wait++)
                await Task.Delay(100);
            return true;
        }

        // ------------------------------------------------------------------ roles of a member

        public static async Task ShowForMemberAsync(DiscordMember member)
        {
            var guild = member?.Guild;
            if (_isOpen || guild == null)
                return;
            _isOpen = true;
            try
            {
                var has = new HashSet<ulong>(member.RoleIds ?? (IReadOnlyList<ulong>)new List<ulong>());
                var dialog = new ContentDialog();
                string name = null;
                try { name = member.DisplayName; } catch (Exception) { }
                UIUtilities.ApplyMetroDialogStyle(dialog, Loc.F("Roles_MemberTitle", name ?? member.Username ?? ""));

                var panel = new StackPanel();
                var boxes = new List<(CheckBox box, DiscordRole role)>();
                foreach (var role in SortedRoles(guild).Where(r => !GuildManage.IsEveryone(guild, r) && !r.IsManaged))
                {
                    var dot = new Windows.UI.Xaml.Shapes.Ellipse
                    {
                        Width = 12,
                        Height = 12,
                        Fill = new SolidColorBrush(RoleColor(role)),
                        Margin = new Thickness(0, 0, 10, 0),
                        VerticalAlignment = VerticalAlignment.Center,
                    };
                    var content = new StackPanel { Orientation = Orientation.Horizontal };
                    content.Children.Add(dot);
                    content.Children.Add(new TextBlock { Text = role.Name ?? "", TextTrimming = TextTrimming.CharacterEllipsis });
                    var box = new CheckBox
                    {
                        Content = content,
                        IsChecked = has.Contains(role.Id),
                        IsEnabled = GuildManage.CanAssignRole(guild, role),
                    };
                    boxes.Add((box, role));
                    panel.Children.Add(box);
                }
                if (boxes.Count == 0)
                    panel.Children.Add(new TextBlock { Text = Loc.T("Roles_NoneToGive"), Opacity = 0.7, TextWrapping = TextWrapping.Wrap });

                var error = new TextBlock
                {
                    Foreground = Danger,
                    FontSize = 13,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 10, 0, 0),
                    Visibility = Visibility.Collapsed,
                };
                panel.Children.Add(error);

                var save = UIUtilities.CreateMetroDialogButton(Loc.T("Common_Save"), accent: true);
                var cancel = UIUtilities.CreateMetroDialogButton(Loc.T("Common_Cancel"), accent: false);
                save.Margin = new Thickness(0, 0, 6, 0);
                cancel.Margin = new Thickness(6, 0, 0, 0);
                var buttons = new Grid { Margin = new Thickness(0, 16, 0, 4) };
                buttons.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                buttons.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                Grid.SetColumn(cancel, 1);
                buttons.Children.Add(save);
                buttons.Children.Add(cancel);
                panel.Children.Add(buttons);

                cancel.Click += (s, e) => dialog.Hide();
                save.Click += async (s, e) =>
                {
                    save.IsEnabled = cancel.IsEnabled = false;
                    error.Visibility = Visibility.Collapsed;
                    var failed = 0;
                    foreach (var (box, role) in boxes)
                    {
                        if (!box.IsEnabled)
                            continue;
                        var want = box.IsChecked == true;
                        if (want == has.Contains(role.Id))
                            continue;
                        try
                        {
                            if (want)
                                await member.GrantRoleAsync(role);
                            else
                                await member.RevokeRoleAsync(role);
                            if (want) has.Add(role.Id); else has.Remove(role.Id);
                        }
                        catch (Exception ex)
                        {
                            failed++;
                            VoiceDiagnostics.Log("Роли участника", ex);
                        }
                    }
                    save.IsEnabled = cancel.IsEnabled = true;
                    if (failed == 0)
                    {
                        dialog.Hide();
                        return;
                    }
                    error.Text = Loc.F("Roles_MemberFailed", failed);
                    error.Visibility = Visibility.Visible;
                };

                dialog.Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
                await dialog.ShowAsync();
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log("Роли участника: окно", ex);
            }
            finally
            {
                _isOpen = false;
            }
        }

        private static TextBlock Wrap(string text) => new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap };
    }
}
