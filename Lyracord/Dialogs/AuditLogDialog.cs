using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using DSharpPlus.Entities;
using Newtonsoft.Json.Linq;
using Unicord.Universal.Services;
using Unicord.Universal.Utilities;
using Windows.UI.Text;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;

namespace Unicord.Universal.Dialogs
{
    /// <summary>
    /// The server's audit log, newest first, 50 entries a page: what was done, to whom or what, the changes in
    /// short, who did it, when, and the reason. It is read as plain JSON, so actions and change keys newer than
    /// the app still show (by number or key) instead of breaking the list.
    /// </summary>
    internal sealed class AuditLogDialog
    {
        private const int PageSize = 50;
        private static bool _isOpen;

        /// <summary>Filter choices: everything, then the actions people look for most.</summary>
        private static readonly int?[] Filters = { null, 20, 22, 23, 24, 25, 72, 10, 11, 12, 30, 31, 32, 40, 1, 28 };

        private static readonly HashSet<int> UserTargets = new HashSet<int> { 20, 22, 23, 24, 25, 28, 72, 143, 144, 145 };

        private readonly DiscordGuild _guild;
        private readonly ContentDialog _dialog = new ContentDialog();
        private readonly ComboBox _filter;
        private readonly TextBlock _status;
        private readonly StackPanel _list = new StackPanel();
        private readonly Button _more;
        private ulong? _before;
        private int _request;
        private bool _closed;

        private AuditLogDialog(DiscordGuild guild)
        {
            _guild = guild;
            UIUtilities.ApplyMetroDialogStyle(_dialog, Loc.T("Audit_Title"));

            var panel = new StackPanel();
            _filter = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, 0, 0, 8) };
            foreach (var type in Filters)
                _filter.Items.Add(type == null ? Loc.T("Audit_FilterAll") : ActionName(type.Value));
            _filter.SelectedIndex = 0;
            _filter.SelectionChanged += (s, e) => Reload();
            panel.Children.Add(_filter);

            _status = new TextBlock { FontSize = 14, Opacity = 0.7, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 4) };
            panel.Children.Add(_status);
            panel.Children.Add(_list);

            _more = UIUtilities.CreateMetroDialogButton(Loc.T("Audit_More"), accent: false);
            _more.HorizontalAlignment = HorizontalAlignment.Stretch;
            _more.Margin = new Thickness(0, 10, 0, 0);
            _more.Visibility = Visibility.Collapsed;
            _more.Click += (s, e) => _ = LoadAsync();
            panel.Children.Add(_more);

            var close = UIUtilities.CreateMetroDialogButton(Loc.T("Common_Close"), accent: false);
            close.HorizontalAlignment = HorizontalAlignment.Stretch;
            close.Margin = new Thickness(0, 12, 0, 4);
            close.Click += (s, e) => _dialog.Hide();
            panel.Children.Add(close);

            _dialog.Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            _dialog.Closed += (s, e) => _closed = true;
        }

        public static bool CanView(DiscordGuild guild)
            => GuildManage.Has(guild, GuildManage.ViewAuditLog);

        public static async Task ShowAsync(DiscordGuild guild)
        {
            if (_isOpen || guild == null)
                return;
            _isOpen = true;
            try
            {
                var dialog = new AuditLogDialog(guild);
                dialog.Reload();
                await dialog._dialog.ShowAsync();
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log("Журнал аудита", ex);
            }
            finally
            {
                _isOpen = false;
            }
        }

        private void Reload()
        {
            _before = null;
            _list.Children.Clear();
            _ = LoadAsync();
        }

        private async Task LoadAsync()
        {
            var client = DiscordManager.Discord;
            if (client == null)
                return;
            var request = ++_request;
            var type = _filter.SelectedIndex >= 0 && _filter.SelectedIndex < Filters.Length ? Filters[_filter.SelectedIndex] : null;
            _more.IsEnabled = false;
            _status.Text = Loc.T("Audit_Loading");
            _status.Visibility = Visibility.Visible;
            try
            {
                var json = await client.GetAuditLogJsonAsync(_guild.Id, _before, PageSize, type);
                if (_closed || request != _request)
                    return;
                var root = JObject.Parse(json);
                var entries = root["audit_log_entries"] as JArray ?? new JArray();
                var names = new Names(root);

                foreach (var entry in entries.OfType<JObject>())
                {
                    try { _list.Children.Add(Row(entry, names)); }
                    catch (Exception ex) { VoiceDiagnostics.Log("Журнал аудита: запись", ex); }
                }
                if (entries.Count > 0 && ulong.TryParse((string)entries.Last["id"], out var last))
                    _before = last;

                _status.Visibility = _list.Children.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
                _status.Text = Loc.T("Audit_Empty");
                _more.Visibility = entries.Count >= PageSize ? Visibility.Visible : Visibility.Collapsed;
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log("Журнал аудита: загрузка", ex);
                if (!_closed && request == _request)
                {
                    _status.Text = Loc.T("Audit_LoadFailed");
                    _status.Visibility = Visibility.Visible;
                }
            }
            finally
            {
                _more.IsEnabled = true;
            }
        }

        /// <summary>Names of the people, webhooks, threads, events and rules the page refers to.</summary>
        private sealed class Names
        {
            public readonly Dictionary<string, string> Users = new Dictionary<string, string>();
            public readonly Dictionary<string, string> Other = new Dictionary<string, string>();

            public Names(JObject root)
            {
                foreach (var u in (root["users"] as JArray ?? new JArray()).OfType<JObject>())
                {
                    var id = (string)u["id"];
                    if (id != null)
                        Users[id] = (string)u["global_name"] ?? (string)u["username"] ?? id;
                }
                foreach (var list in new[] { "webhooks", "threads", "guild_scheduled_events", "auto_moderation_rules", "integrations", "application_commands" })
                {
                    foreach (var o in (root[list] as JArray ?? new JArray()).OfType<JObject>())
                    {
                        var id = (string)o["id"];
                        var name = (string)o["name"];
                        if (id != null && name != null)
                            Other[id] = name;
                    }
                }
            }
        }

        // ------------------------------------------------------------------ one entry

        private UIElement Row(JObject entry, Names names)
        {
            var type = (int?)entry["action_type"] ?? 0;
            var changes = (entry["changes"] as JArray ?? new JArray()).OfType<JObject>().ToList();
            var options = entry["options"] as JObject;

            var panel = new StackPanel { Padding = new Thickness(0, 10, 0, 10) };
            var title = ActionName(type);
            var target = TargetName(type, (string)entry["target_id"], changes, names);
            panel.Children.Add(new TextBlock
            {
                Text = string.IsNullOrEmpty(target) ? title : title + " · " + target,
                FontSize = 16,
                FontWeight = FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap,
            });

            var details = Details(type, changes, options, names);
            if (!string.IsNullOrEmpty(details))
            {
                panel.Children.Add(new TextBlock
                {
                    Text = details,
                    FontSize = 13,
                    Opacity = 0.85,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 2, 0, 0),
                });
            }

            var reason = (string)entry["reason"];
            if (!string.IsNullOrWhiteSpace(reason))
            {
                panel.Children.Add(new TextBlock
                {
                    Text = Loc.F("Audit_Reason", reason.Trim()),
                    FontSize = 13,
                    FontStyle = FontStyle.Italic,
                    Opacity = 0.85,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 2, 0, 0),
                });
            }

            var actorId = (string)entry["user_id"];
            var actor = actorId != null && names.Users.TryGetValue(actorId, out var a) ? a : Loc.T("Audit_System");
            panel.Children.Add(new TextBlock
            {
                Text = actor + " · " + When((string)entry["id"]),
                FontSize = 13,
                Opacity = 0.6,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 2, 0, 0),
            });
            return panel;
        }

        internal static string ActionName(int type)
        {
            var text = Loc.T("Audit_A" + type.ToString(CultureInfo.InvariantCulture));
            return string.IsNullOrEmpty(text) || text.StartsWith("Audit_A", StringComparison.Ordinal)
                ? Loc.F("Audit_Unknown", type)
                : text;
        }

        private static string When(string id)
        {
            if (!ulong.TryParse(id, out var snowflake))
                return "";
            var time = DateTimeOffset.FromUnixTimeMilliseconds((long)(snowflake >> 22) + 1420070400000L).ToLocalTime();
            var now = DateTimeOffset.Now;
            return time.Date == now.Date
                ? time.ToString("t", CultureInfo.CurrentCulture)
                : time.Year == now.Year
                    ? time.ToString("d MMM, HH:mm", CultureInfo.CurrentCulture)
                    : time.ToString("d MMM yyyy, HH:mm", CultureInfo.CurrentCulture);
        }

        private string TargetName(int type, string targetId, List<JObject> changes, Names names)
        {
            if (UserTargets.Contains(type))
                return targetId != null && names.Users.TryGetValue(targetId, out var user) ? user : null;

            var changedName = changes.Where(c => (string)c["key"] == "name")
                .Select(c => (string)c["new_value"] ?? (string)c["old_value"]).FirstOrDefault();

            if (type >= 30 && type <= 32)
                return RoleName(targetId) ?? changedName;
            if ((type >= 10 && type <= 15) || (type >= 110 && type <= 112))
            {
                var name = ChannelName(targetId);
                if (name != null)
                    return name;
                if (targetId != null && names.Other.TryGetValue(targetId, out var thread))
                    return "#" + thread;
                return changedName != null ? "#" + changedName : null;
            }
            if (type >= 40 && type <= 42)
                return changes.Where(c => (string)c["key"] == "code").Select(c => (string)c["new_value"] ?? (string)c["old_value"]).FirstOrDefault();
            if (type >= 60 && type <= 62)
                return changedName != null ? ":" + changedName + ":" : null;
            if (targetId != null && names.Other.TryGetValue(targetId, out var other))
                return other;
            return changedName;
        }

        private string RoleName(string id)
        {
            if (!ulong.TryParse(id, out var roleId))
                return null;
            try { return _guild.Roles.TryGetValue(roleId, out var role) ? role.Name : null; }
            catch (Exception) { return null; }
        }

        private string ChannelName(string id)
        {
            if (!ulong.TryParse(id, out var channelId))
                return null;
            try { return _guild.Channels.TryGetValue(channelId, out var channel) ? "#" + channel.Name : null; }
            catch (Exception) { return null; }
        }

        private string Details(int type, List<JObject> changes, JObject options, Names names)
        {
            var parts = new List<string>();
            if (options != null)
            {
                var count = (string)options["count"];
                var channel = ChannelName((string)options["channel_id"]);
                switch (type)
                {
                    case 72:
                        parts.Add(Loc.F("Audit_MsgDeleted", count ?? "1", channel ?? "?"));
                        break;
                    case 73:
                        parts.Add(Loc.F("Audit_MsgBulk", count ?? "?"));
                        break;
                    case 74:
                    case 75:
                        if (channel != null)
                            parts.Add(channel);
                        break;
                    case 21:
                        parts.Add(Loc.F("Audit_Prune", (string)options["members_removed"] ?? "?", (string)options["delete_member_days"] ?? "?"));
                        break;
                    case 26:
                        parts.Add(Loc.F("Audit_Moved", count ?? "?", channel ?? "?"));
                        break;
                    case 27:
                        parts.Add(Loc.F("Audit_Disconnected", count ?? "?"));
                        break;
                    case 13:
                    case 14:
                    case 15:
                        var who = (string)options["role_name"];
                        var id = (string)options["id"];
                        if (who == null && id != null)
                            who = (string)options["type"] == "1" && names.Users.TryGetValue(id, out var u) ? u : RoleName(id);
                        if (who != null)
                            parts.Add(Loc.F("Audit_Overwrite", who));
                        break;
                }
            }

            var shown = 0;
            foreach (var change in changes)
            {
                var text = Change(change, names);
                if (string.IsNullOrEmpty(text))
                    continue;
                if (shown == 5)
                {
                    parts.Add(Loc.F("Audit_MoreChanges", changes.Count - shown));
                    break;
                }
                parts.Add(text);
                shown++;
            }
            return string.Join("\n", parts);
        }

        private string Change(JObject change, Names names)
        {
            var key = (string)change["key"];
            var before = change["old_value"];
            var after = change["new_value"];
            switch (key)
            {
                case null:
                case "id":
                case "type":
                case "position":
                    return null;
                case "$add":
                case "$remove":
                    var sign = key == "$add" ? "+" : "−";
                    var roles = (after as JArray ?? new JArray()).OfType<JObject>().Select(r => sign + ((string)r["name"] ?? "?"));
                    return Loc.T("AuditKey_roles") + ": " + string.Join(", ", roles);
                case "permissions":
                case "allow":
                case "deny":
                    return Loc.T("AuditKey_" + key) + ": " + PermissionDiff(before, after);
                case "communication_disabled_until":
                    if (after == null || after.Type == JTokenType.Null)
                        return Loc.T("Audit_TimeoutEnded");
                    return DateTimeOffset.TryParse((string)after, CultureInfo.InvariantCulture, DateTimeStyles.None, out var until)
                        ? Loc.F("Audit_TimeoutUntil", until.ToLocalTime().ToString("g", CultureInfo.CurrentCulture))
                        : Loc.T("Audit_Timeout");
                case "icon_hash":
                case "avatar_hash":
                case "banner_hash":
                case "splash_hash":
                case "discovery_splash_hash":
                    return KeyName(key) + ": " + Loc.T("Audit_Changed");
            }

            var oldText = Value(key, before, names);
            var newText = Value(key, after, names);
            if (oldText == null && newText == null)
                return null;
            if (oldText == null)
                return KeyName(key) + ": " + newText;
            if (newText == null)
                return KeyName(key) + ": " + oldText + " → " + Loc.T("Audit_None");
            return KeyName(key) + ": " + oldText + " → " + newText;
        }

        private static string KeyName(string key)
        {
            var text = Loc.T("AuditKey_" + key);
            return string.IsNullOrEmpty(text) || text.StartsWith("AuditKey_", StringComparison.Ordinal) ? key : text;
        }

        private string Value(string key, JToken value, Names names)
        {
            if (value == null || value.Type == JTokenType.Null)
                return null;
            switch (value.Type)
            {
                case JTokenType.Boolean:
                    return Loc.T((bool)value ? "Audit_Yes" : "Audit_No");
                case JTokenType.Array:
                case JTokenType.Object:
                    return Loc.T("Audit_Changed");
            }
            var text = value.ToString();
            if (key == "color" && int.TryParse(text, out var color))
                return color == 0 ? Loc.T("Audit_None") : "#" + color.ToString("X6", CultureInfo.InvariantCulture);
            if (key.EndsWith("channel_id", StringComparison.Ordinal))
                return ChannelName(text) ?? text;
            if (key == "owner_id")
                return names.Users.TryGetValue(text, out var owner) ? owner : text;
            if (key == "rate_limit_per_user" || key == "afk_timeout" || key == "max_age")
                return int.TryParse(text, out var seconds) ? Seconds(seconds) : text;
            if (text.Length > 60)
                text = text.Substring(0, 60) + "…";
            return string.IsNullOrEmpty(text) ? null : text;
        }

        private static string Seconds(int seconds)
        {
            if (seconds == 0)
                return Loc.T("Audit_Off");
            if (seconds % 3600 == 0)
                return Loc.F("Audit_Hours", seconds / 3600);
            if (seconds % 60 == 0)
                return Loc.F("Audit_Minutes", seconds / 60);
            return Loc.F("Audit_Seconds", seconds);
        }

        /// <summary>Permissions given and taken, by name: "+Kick members, −Ban members".</summary>
        private static string PermissionDiff(JToken before, JToken after)
        {
            ulong.TryParse(before?.ToString() ?? "0", out var oldBits);
            ulong.TryParse(after?.ToString() ?? "0", out var newBits);
            var parts = new List<string>();
            for (var bit = 0; bit < 64; bit++)
            {
                var mask = 1UL << bit;
                var had = (oldBits & mask) != 0;
                var has = (newBits & mask) != 0;
                if (had == has)
                    continue;
                parts.Add((has ? "+" : "−") + (RolesDialog.PermissionName(bit) ?? "#" + bit.ToString(CultureInfo.InvariantCulture)));
            }
            if (parts.Count == 0)
                return Loc.T("Audit_Changed");
            return parts.Count > 6 ? string.Join(", ", parts.Take(6)) + " " + Loc.F("Audit_MoreChanges", parts.Count - 6) : string.Join(", ", parts);
        }
    }
}
