using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using DSharpPlus;
using DSharpPlus.Entities;
using Newtonsoft.Json.Linq;
using Unicord.Universal.Extensions;
using Unicord.Universal.Services;
using Unicord.Universal.Utilities;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.UI;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;

namespace Unicord.Universal.Dialogs
{
    /// <summary>
    /// Metro dialog for filling in a bot slash command's parameters and sending it via SlashCommandService.
    /// When the command has no options, displays its description and acts as a confirmation dialog.
    /// </summary>
    internal sealed class SlashCommandDialog : ContentDialog
    {
        private const int MaxSuggestions = 20;
        private static bool _isOpen;

        private sealed class OptionField
        {
            public int Type;
            public string RawName;
            public Control FocusControl;
            public Func<(bool Ok, JToken Value, string Error)> Collect;
            /// <summary>The file picked for an attachment parameter (uploaded when the command is sent).</summary>
            public StorageFile File;
            /// <summary>What was typed in a field the bot suggests values for (sent while typing, "focused").</summary>
            public Func<string> TypedText;
        }

        /// <summary>Discord's own limit is 10 MB without Nitro; more is not read into the phone's memory.</summary>
        private const ulong MaxFileBytes = 50UL * 1024 * 1024;

        private sealed class PickerEntry
        {
            public ulong Id;
            public string Display;
            public string ExactName;
            public string SearchText;

            public override string ToString() => Display;
        }

        private readonly DiscordChannel _channel;
        private readonly SlashCommandInfo _command;
        private readonly List<OptionField> _fields = new List<OptionField>();
        private readonly List<Control> _inputControls = new List<Control>();
        private readonly TextBlock _statusText;
        private readonly TextBlock _errorText;
        private readonly Button _sendButton;
        private readonly Button _cancelButton;

        private List<PickerEntry> _cachedUsers;
        private List<PickerEntry> _cachedMentionables;
        private bool _busy;
        private bool _sent;

        private SlashCommandDialog(DiscordChannel channel, SlashCommandInfo command)
        {
            _channel = channel;
            _command = command;

            UIUtilities.ApplyMetroDialogStyle(this, command.DisplayName ?? "");

            var panel = new StackPanel();

            var hasDesc = !string.IsNullOrWhiteSpace(command.Description);
            var hasApp = !string.IsNullOrWhiteSpace(command.ApplicationName);

            if (hasDesc)
            {
                panel.Children.Add(new TextBlock
                {
                    Text = command.Description,
                    FontSize = 14,
                    Opacity = 0.75,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 0, 0, hasApp ? 4 : 12),
                });
            }

            if (hasApp)
            {
                panel.Children.Add(new TextBlock
                {
                    Text = command.ApplicationName,
                    FontSize = 12,
                    Opacity = 0.6,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 0, 0, 12),
                });
            }

            if (command.HasOptions)
            {
                foreach (var option in command.Options.OfType<JObject>())
                {
                    AddOptionInput(panel, option);
                }
            }

            _statusText = new TextBlock
            {
                FontSize = 13,
                Opacity = 0.75,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 4, 0, 0),
                Visibility = Visibility.Collapsed,
            };
            panel.Children.Add(_statusText);

            _errorText = new TextBlock
            {
                Foreground = new SolidColorBrush(Color.FromArgb(255, 0xE8, 0x11, 0x23)),
                FontSize = 13,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 4, 0, 0),
                Visibility = Visibility.Collapsed,
            };
            panel.Children.Add(_errorText);

            var buttons = new Grid { Margin = new Thickness(0, 14, 0, 4) };
            _sendButton = UIUtilities.CreateMetroDialogButton(Loc.T("Slash_Send"), accent: true);
            _sendButton.Margin = new Thickness(0, 0, 6, 0);
            _sendButton.Click += async (s, e) => await RunSendAsync();
            AddButton(buttons, _sendButton);

            _cancelButton = UIUtilities.CreateMetroDialogButton(Loc.T("Slash_Cancel"), accent: false);
            _cancelButton.Margin = new Thickness(6, 0, 0, 0);
            _cancelButton.Click += (s, e) =>
            {
                if (!_busy)
                    Hide();
            };
            AddButton(buttons, _cancelButton);
            panel.Children.Add(buttons);

            Content = new ScrollViewer
            {
                Content = panel,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            };
        }

        private static void AddButton(Grid grid, Button button)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Grid.SetColumn(button, grid.ColumnDefinitions.Count - 1);
            grid.Children.Add(button);
        }

        private static string FirstNonEmpty(JObject obj, string primaryKey, string fallbackKey)
        {
            var primary = (string)obj?[primaryKey];
            if (!string.IsNullOrWhiteSpace(primary))
                return primary;
            return (string)obj?[fallbackKey] ?? "";
        }

        private static int? TryGetInt(JObject obj, string key)
        {
            var tok = obj?[key];
            if (tok == null || tok.Type == JTokenType.Null)
                return null;
            if (tok.Type == JTokenType.Integer)
                return (int)tok;
            if (int.TryParse((string)tok, NumberStyles.Integer, CultureInfo.InvariantCulture, out var val))
                return val;
            return null;
        }

        private static long? TryGetLong(JObject obj, string key)
        {
            var tok = obj?[key];
            if (tok == null || tok.Type == JTokenType.Null)
                return null;
            if (tok.Type == JTokenType.Integer)
                return (long)tok;
            if (tok.Type == JTokenType.Float)
                return (long)Math.Truncate((double)tok);
            if (long.TryParse((string)tok, NumberStyles.Integer, CultureInfo.InvariantCulture, out var val))
                return val;
            return null;
        }

        private static double? TryGetDouble(JObject obj, string key)
        {
            var tok = obj?[key];
            if (tok == null || tok.Type == JTokenType.Null)
                return null;
            if (tok.Type == JTokenType.Integer || tok.Type == JTokenType.Float)
                return (double)tok;
            if (double.TryParse((string)tok, NumberStyles.Float, CultureInfo.InvariantCulture, out var val))
                return val;
            return null;
        }

        private void AddOptionInput(StackPanel panel, JObject option)
        {
            var type = (int?)option["type"] ?? 0;
            var rawName = (string)option["name"] ?? "";
            var displayName = FirstNonEmpty(option, "name_localized", "name");
            var description = FirstNonEmpty(option, "description_localized", "description");
            var required = (bool?)option["required"] ?? false;
            var header = required ? displayName + " *" : displayName;

            if ((bool?)option["autocomplete"] == true
                && (type == SlashOptionType.String || type == SlashOptionType.Integer || type == SlashOptionType.Number))
            {
                AddAutocompleteField(panel, type, rawName, displayName, header, description, required);
                return;
            }

            var choices = option["choices"] as JArray;
            if (choices != null && choices.Count > 0
                && (type == SlashOptionType.String || type == SlashOptionType.Integer || type == SlashOptionType.Number))
            {
                AddChoicesField(panel, type, rawName, displayName, header, description, required, choices);
                return;
            }

            switch (type)
            {
                case SlashOptionType.String:
                    AddStringField(panel, rawName, displayName, header, description, required, option);
                    break;
                case SlashOptionType.Integer:
                    AddIntegerField(panel, rawName, displayName, header, description, required, option);
                    break;
                case SlashOptionType.Number:
                    AddNumberField(panel, rawName, displayName, header, description, required, option);
                    break;
                case SlashOptionType.Boolean:
                    AddBooleanField(panel, rawName, displayName, header, description, required);
                    break;
                case SlashOptionType.User:
                    AddPickerField(panel, type, rawName, displayName, header, description, required, GetUserEntries(), allowRoleMention: false);
                    break;
                case SlashOptionType.Channel:
                    AddChannelField(panel, rawName, displayName, header, description, required, option);
                    break;
                case SlashOptionType.Role:
                    AddRoleField(panel, rawName, displayName, header, description, required);
                    break;
                case SlashOptionType.Mentionable:
                    AddPickerField(panel, type, rawName, displayName, header, description, required, GetMentionableEntries(), allowRoleMention: true);
                    break;
                case SlashOptionType.Attachment:
                    AddAttachmentField(panel, rawName, displayName, header, description, required);
                    break;
            }
        }

        private void AddComboWithHint(StackPanel panel, ComboBox combo, string description)
        {
            var hasDesc = !string.IsNullOrWhiteSpace(description);
            combo.Margin = new Thickness(0, 0, 0, hasDesc ? 4 : 12);
            panel.Children.Add(combo);
            if (hasDesc)
            {
                panel.Children.Add(new TextBlock
                {
                    Text = description,
                    FontSize = 12,
                    Opacity = 0.65,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 0, 0, 12),
                });
            }
        }

        private void AddChoicesField(
            StackPanel panel,
            int type,
            string rawName,
            string displayName,
            string header,
            string description,
            bool required,
            JArray choices)
        {
            var labels = new List<string>();
            var tokens = new List<JToken>();

            if (!required)
            {
                labels.Add(Loc.T("Slash_NotSet"));
                tokens.Add(null);
            }

            foreach (var choice in choices.OfType<JObject>())
            {
                var choiceLabel = FirstNonEmpty(choice, "name_localized", "name");
                var choiceVal = choice["value"];
                if (choiceVal == null || choiceVal.Type == JTokenType.Null)
                    continue;
                labels.Add(choiceLabel);
                tokens.Add(choiceVal);
            }

            var combo = new ComboBox
            {
                Header = header,
                PlaceholderText = !string.IsNullOrWhiteSpace(description) ? description : Loc.T("Slash_Choose"),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                ItemsSource = labels,
                SelectedIndex = required ? -1 : 0,
            };
            AddComboWithHint(panel, combo, description);
            _inputControls.Add(combo);

            _fields.Add(new OptionField
            {
                Type = type,
                RawName = rawName,
                FocusControl = combo,
                Collect = () =>
                {
                    var idx = combo.SelectedIndex;
                    var tok = idx >= 0 && idx < tokens.Count ? tokens[idx] : null;
                    if (tok == null)
                    {
                        if (required)
                            return (false, null, Loc.F("Slash_Required", displayName));
                        return (true, null, null);
                    }
                    return (true, tok.DeepClone(), null);
                }
            });
        }

        private void AddStringField(
            StackPanel panel,
            string rawName,
            string displayName,
            string header,
            string description,
            bool required,
            JObject option)
        {
            var minLength = TryGetInt(option, "min_length");
            var maxLength = TryGetInt(option, "max_length");

            var box = new TextBox
            {
                Header = header,
                PlaceholderText = description ?? "",
                Margin = new Thickness(0, 0, 0, 12),
            };
            if (maxLength.HasValue && maxLength.Value > 0)
                box.MaxLength = maxLength.Value;

            panel.Children.Add(box);
            _inputControls.Add(box);

            _fields.Add(new OptionField
            {
                Type = SlashOptionType.String,
                RawName = rawName,
                FocusControl = box,
                Collect = () =>
                {
                    var text = box.Text ?? "";
                    if (text.Length == 0 || (required && string.IsNullOrWhiteSpace(text)))
                    {
                        if (required)
                            return (false, null, Loc.F("Slash_Required", displayName));
                        return (true, null, null);
                    }
                    if (minLength.HasValue && text.Length < minLength.Value)
                        return (false, null, Loc.F("Slash_TooShort", displayName, minLength.Value));
                    if (maxLength.HasValue && text.Length > maxLength.Value)
                        return (false, null, Loc.F("Slash_TooLong", displayName, maxLength.Value));
                    return (true, new JValue(text), null);
                }
            });
        }

        private static InputScope CreateNumberInputScope()
        {
            var scope = new InputScope();
            scope.Names.Add(new InputScopeName { NameValue = InputScopeNameValue.Number });
            return scope;
        }

        private void AddIntegerField(
            StackPanel panel,
            string rawName,
            string displayName,
            string header,
            string description,
            bool required,
            JObject option)
        {
            var minVal = TryGetLong(option, "min_value");
            var maxVal = TryGetLong(option, "max_value");

            var box = new TextBox
            {
                Header = header,
                PlaceholderText = description ?? "",
                InputScope = CreateNumberInputScope(),
                Margin = new Thickness(0, 0, 0, 12),
            };
            panel.Children.Add(box);
            _inputControls.Add(box);

            _fields.Add(new OptionField
            {
                Type = SlashOptionType.Integer,
                RawName = rawName,
                FocusControl = box,
                Collect = () =>
                {
                    var raw = (box.Text ?? "").Trim();
                    if (raw.Length == 0)
                    {
                        if (required)
                            return (false, null, Loc.F("Slash_Required", displayName));
                        return (true, null, null);
                    }
                    if (!long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
                        return (false, null, Loc.F("Slash_InvalidInteger", displayName));
                    if (minVal.HasValue && parsed < minVal.Value)
                        return (false, null, Loc.F("Slash_TooSmall", displayName, minVal.Value));
                    if (maxVal.HasValue && parsed > maxVal.Value)
                        return (false, null, Loc.F("Slash_TooLarge", displayName, maxVal.Value));
                    return (true, new JValue(parsed), null);
                }
            });
        }

        private void AddNumberField(
            StackPanel panel,
            string rawName,
            string displayName,
            string header,
            string description,
            bool required,
            JObject option)
        {
            var minVal = TryGetDouble(option, "min_value");
            var maxVal = TryGetDouble(option, "max_value");

            var box = new TextBox
            {
                Header = header,
                PlaceholderText = description ?? "",
                InputScope = CreateNumberInputScope(),
                Margin = new Thickness(0, 0, 0, 12),
            };
            panel.Children.Add(box);
            _inputControls.Add(box);

            _fields.Add(new OptionField
            {
                Type = SlashOptionType.Number,
                RawName = rawName,
                FocusControl = box,
                Collect = () =>
                {
                    var raw = (box.Text ?? "").Trim();
                    if (raw.Length == 0)
                    {
                        if (required)
                            return (false, null, Loc.F("Slash_Required", displayName));
                        return (true, null, null);
                    }
                    var normalized = raw.Replace(',', '.');
                    if (!double.TryParse(normalized, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
                        || double.IsNaN(parsed) || double.IsInfinity(parsed))
                        return (false, null, Loc.F("Slash_InvalidNumber", displayName));
                    if (minVal.HasValue && parsed < minVal.Value)
                        return (false, null, Loc.F("Slash_TooSmall", displayName, minVal.Value.ToString(CultureInfo.CurrentCulture)));
                    if (maxVal.HasValue && parsed > maxVal.Value)
                        return (false, null, Loc.F("Slash_TooLarge", displayName, maxVal.Value.ToString(CultureInfo.CurrentCulture)));
                    return (true, new JValue(parsed), null);
                }
            });
        }

        private void AddBooleanField(
            StackPanel panel,
            string rawName,
            string displayName,
            string header,
            string description,
            bool required)
        {
            var labels = new List<string>();
            var values = new List<bool?>();
            if (!required)
            {
                labels.Add(Loc.T("Slash_NotSet"));
                values.Add(null);
            }
            labels.Add(Loc.T("Slash_Yes"));
            values.Add(true);
            labels.Add(Loc.T("Slash_No"));
            values.Add(false);

            var combo = new ComboBox
            {
                Header = header,
                PlaceholderText = !string.IsNullOrWhiteSpace(description) ? description : Loc.T("Slash_Choose"),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                ItemsSource = labels,
                SelectedIndex = required ? -1 : 0,
            };
            AddComboWithHint(panel, combo, description);
            _inputControls.Add(combo);

            _fields.Add(new OptionField
            {
                Type = SlashOptionType.Boolean,
                RawName = rawName,
                FocusControl = combo,
                Collect = () =>
                {
                    var idx = combo.SelectedIndex;
                    var val = idx >= 0 && idx < values.Count ? values[idx] : null;
                    if (!val.HasValue)
                    {
                        if (required)
                            return (false, null, Loc.F("Slash_Required", displayName));
                        return (true, null, null);
                    }
                    return (true, new JValue(val.Value), null);
                }
            });
        }

        private void AddChannelField(
            StackPanel panel,
            string rawName,
            string displayName,
            string header,
            string description,
            bool required,
            JObject option)
        {
            HashSet<int> allowedTypes = null;
            if (option["channel_types"] is JArray ctArray && ctArray.Count > 0)
            {
                allowedTypes = new HashSet<int>();
                foreach (var tok in ctArray)
                {
                    if (tok != null && tok.Type == JTokenType.Integer)
                        allowedTypes.Add((int)tok);
                }
                if (allowedTypes.Count == 0)
                    allowedTypes = null;
            }

            var channels = new List<DiscordChannel>();
            if (_channel.Guild != null)
            {
                var allowCategory = allowedTypes != null && allowedTypes.Contains((int)ChannelType.Category);
                DiscordChannel[] guildChannels;
                try { guildChannels = _channel.Guild.Channels?.Values.ToArray() ?? Array.Empty<DiscordChannel>(); }
                catch (Exception) { guildChannels = Array.Empty<DiscordChannel>(); }

                foreach (var ch in guildChannels)
                {
                    if (ch == null)
                        continue;
                    if (!allowCategory && ch.Type == ChannelType.Category)
                        continue;
                    if (allowedTypes != null && !allowedTypes.Contains((int)ch.Type))
                        continue;
                    if (!CanSeeChannel(ch))
                        continue;
                    channels.Add(ch);
                }
                channels = channels
                    .OrderBy(c => c.Position)
                    .ThenBy(c => c.Name ?? "", StringComparer.CurrentCultureIgnoreCase)
                    .ToList();
            }
            else
            {
                channels.Add(_channel);
            }

            var labels = new List<string>();
            var ids = new List<ulong?>();
            if (!required)
            {
                labels.Add(Loc.T("Slash_NotSet"));
                ids.Add(null);
            }
            foreach (var ch in channels)
            {
                labels.Add(FormatChannelLabel(ch));
                ids.Add(ch.Id);
            }

            var combo = new ComboBox
            {
                Header = header,
                PlaceholderText = !string.IsNullOrWhiteSpace(description) ? description : Loc.T("Slash_Choose"),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                ItemsSource = labels,
                SelectedIndex = required ? -1 : 0,
            };
            AddComboWithHint(panel, combo, description);
            _inputControls.Add(combo);

            _fields.Add(new OptionField
            {
                Type = SlashOptionType.Channel,
                RawName = rawName,
                FocusControl = combo,
                Collect = () =>
                {
                    var idx = combo.SelectedIndex;
                    var id = idx >= 0 && idx < ids.Count ? ids[idx] : null;
                    if (!id.HasValue)
                    {
                        if (required)
                            return (false, null, Loc.F("Slash_Required", displayName));
                        return (true, null, null);
                    }
                    return (true, new JValue(id.Value.ToString(CultureInfo.InvariantCulture)), null);
                }
            });
        }

        private void AddRoleField(
            StackPanel panel,
            string rawName,
            string displayName,
            string header,
            string description,
            bool required)
        {
            DiscordRole[] guildRoles;
            try { guildRoles = _channel.Guild?.Roles?.Values.ToArray() ?? Array.Empty<DiscordRole>(); }
            catch (Exception) { guildRoles = Array.Empty<DiscordRole>(); }

            var roles = guildRoles
                .Where(r => r != null)
                .OrderByDescending(r => r.Position)
                .ThenBy(r => r.Name ?? "", StringComparer.CurrentCultureIgnoreCase)
                .ToList();

            var labels = new List<string>();
            var ids = new List<ulong?>();
            if (!required)
            {
                labels.Add(Loc.T("Slash_NotSet"));
                ids.Add(null);
            }
            foreach (var role in roles)
            {
                labels.Add(FormatRoleLabel(role));
                ids.Add(role.Id);
            }

            var combo = new ComboBox
            {
                Header = header,
                PlaceholderText = !string.IsNullOrWhiteSpace(description) ? description : Loc.T("Slash_Choose"),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                ItemsSource = labels,
                SelectedIndex = required ? -1 : 0,
            };
            AddComboWithHint(panel, combo, description);
            _inputControls.Add(combo);

            _fields.Add(new OptionField
            {
                Type = SlashOptionType.Role,
                RawName = rawName,
                FocusControl = combo,
                Collect = () =>
                {
                    var idx = combo.SelectedIndex;
                    var id = idx >= 0 && idx < ids.Count ? ids[idx] : null;
                    if (!id.HasValue)
                    {
                        if (required)
                            return (false, null, Loc.F("Slash_Required", displayName));
                        return (true, null, null);
                    }
                    return (true, new JValue(id.Value.ToString(CultureInfo.InvariantCulture)), null);
                }
            });
        }

        private void AddPickerField(
            StackPanel panel,
            int type,
            string rawName,
            string displayName,
            string header,
            string description,
            bool required,
            List<PickerEntry> entries,
            bool allowRoleMention)
        {
            ulong? selectedId = null;

            var box = new AutoSuggestBox
            {
                Header = header,
                PlaceholderText = !string.IsNullOrWhiteSpace(description)
                    ? description
                    : Loc.T(allowRoleMention ? "Slash_MentionablePlaceholder" : "Slash_UserPlaceholder"),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                ItemsSource = entries.Take(MaxSuggestions).ToList(),
                Margin = new Thickness(0, 0, 0, 12),
            };

            box.TextChanged += (s, e) =>
            {
                if (e.Reason == AutoSuggestionBoxTextChangeReason.UserInput)
                {
                    selectedId = null;
                    s.ItemsSource = FilterEntries(entries, s.Text);
                }
            };
            box.SuggestionChosen += (s, e) =>
            {
                if (e.SelectedItem is PickerEntry chosen)
                {
                    selectedId = chosen.Id;
                    s.Text = chosen.Display;
                }
            };
            box.QuerySubmitted += (s, e) =>
            {
                if (e.ChosenSuggestion is PickerEntry chosen)
                {
                    selectedId = chosen.Id;
                    s.Text = chosen.Display;
                }
            };
            box.GotFocus += (s, e) =>
            {
                if (string.IsNullOrEmpty(box.Text))
                    box.ItemsSource = entries.Take(MaxSuggestions).ToList();
            };

            panel.Children.Add(box);
            _inputControls.Add(box);

            _fields.Add(new OptionField
            {
                Type = type,
                RawName = rawName,
                FocusControl = box,
                Collect = () =>
                {
                    var text = (box.Text ?? "").Trim();
                    if (text.Length == 0)
                    {
                        if (required)
                            return (false, null, Loc.F("Slash_Required", displayName));
                        return (true, null, null);
                    }

                    if (selectedId.HasValue)
                        return (true, new JValue(selectedId.Value.ToString(CultureInfo.InvariantCulture)), null);

                    if (TryParseSnowflake(text, allowRoleMention, out var parsedId))
                        return (true, new JValue(parsedId.ToString(CultureInfo.InvariantCulture)), null);

                    var exact = entries.FirstOrDefault(e =>
                        string.Equals(e.Display, text, StringComparison.CurrentCultureIgnoreCase));
                    if (exact != null)
                        return (true, new JValue(exact.Id.ToString(CultureInfo.InvariantCulture)), null);

                    var stripped = text.StartsWith("@", StringComparison.Ordinal) ? text.Substring(1) : text;
                    if (stripped.Length > 0)
                    {
                        var matches = entries.Where(e =>
                                !string.IsNullOrEmpty(e.ExactName)
                                && (string.Equals(e.ExactName, stripped, StringComparison.CurrentCultureIgnoreCase)
                                    || string.Equals(e.ExactName, text, StringComparison.CurrentCultureIgnoreCase)))
                            .Take(2)
                            .ToList();
                        if (matches.Count == 1)
                            return (true, new JValue(matches[0].Id.ToString(CultureInfo.InvariantCulture)), null);
                    }

                    return (false, null, Loc.F(allowRoleMention ? "Slash_InvalidMentionable" : "Slash_InvalidUser", displayName));
                }
            });
        }

        /// <summary>
        /// A field the bot fills with suggestions as you type (autocomplete): the bot is asked a moment after each
        /// change, with what is typed and the other values so far; picking a suggestion sends its value.
        /// </summary>
        private void AddAutocompleteField(StackPanel panel, int type, string rawName, string displayName, string header, string description, bool required)
        {
            var box = new AutoSuggestBox
            {
                Header = header,
                PlaceholderText = description ?? "",
                Margin = new Thickness(0, 0, 0, 12),
            };
            if (type != SlashOptionType.String)
                box.Loaded += (s, e) =>
                {
                    var inner = box.FindChild<TextBox>();
                    if (inner != null)
                        inner.InputScope = CreateNumberInputScope();
                };
            panel.Children.Add(box);
            _inputControls.Add(box);

            var shown = new List<(string Name, JToken Value)>();
            (string Name, JToken Value)? chosen = null;
            var request = 0;
            var field = new OptionField { Type = type, RawName = rawName, FocusControl = box };
            field.TypedText = () => box.Text ?? "";

            async void AskBot()
            {
                var mine = ++request;
                await Task.Delay(350);
                if (mine != request || _sent)
                    return;
                var values = LooseValues(field);
                JArray choices = null;
                try { choices = await SlashCommandService.AutocompleteAsync(_channel, _command, values); }
                catch (Exception ex) { VoiceDiagnostics.Log("Slash-команда: подсказки", ex); }
                if (mine != request || choices == null)
                    return;
                shown.Clear();
                foreach (var c in choices.OfType<JObject>())
                {
                    var name = FirstNonEmpty(c, "name_localized", "name");
                    if (c["value"] != null && !string.IsNullOrEmpty(name))
                        shown.Add((name, c["value"]));
                }
                box.ItemsSource = shown.Select(x => x.Name).ToList();
                box.IsSuggestionListOpen = shown.Count > 0 && box.FocusState != FocusState.Unfocused;
            }

            box.TextChanged += (s, e) =>
            {
                if (e.Reason == AutoSuggestionBoxTextChangeReason.UserInput)
                {
                    chosen = null;
                    AskBot();
                }
            };
            box.GotFocus += (s, e) =>
            {
                if (shown.Count == 0)
                    AskBot();
            };
            box.SuggestionChosen += (s, e) =>
            {
                var name = e.SelectedItem as string;
                var hit = shown.FirstOrDefault(x => x.Name == name);
                if (hit.Name != null)
                    chosen = hit;
            };

            field.Collect = () =>
            {
                var text = (box.Text ?? "").Trim();
                if (chosen != null && text == chosen.Value.Name)
                    return (true, chosen.Value.Value.DeepClone(), null);
                if (text.Length == 0)
                {
                    if (required)
                        return (false, null, Loc.F("Slash_Required", displayName));
                    return (true, null, null);
                }
                if (type == SlashOptionType.Integer)
                {
                    if (long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var l))
                        return (true, new JValue(l), null);
                    return (false, null, Loc.F("Slash_InvalidInteger", displayName));
                }
                if (type == SlashOptionType.Number)
                {
                    if (double.TryParse(text.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var d))
                        return (true, new JValue(d), null);
                    return (false, null, Loc.F("Slash_InvalidNumber", displayName));
                }
                return (true, new JValue(text), null);
            };
            _fields.Add(field);
        }

        /// <summary>The values so far for a suggestion request: the typed field as text and "focused", the rest if valid.</summary>
        private JArray LooseValues(OptionField focused)
        {
            var values = new JArray();
            foreach (var f in _fields)
            {
                if (f == focused)
                {
                    values.Add(new JObject
                    {
                        ["type"] = f.Type,
                        ["name"] = f.RawName,
                        ["value"] = f.TypedText?.Invoke() ?? "",
                        ["focused"] = true,
                    });
                    continue;
                }
                if (f.Type == SlashOptionType.Attachment)
                    continue;
                try
                {
                    var (ok, val, _) = f.Collect();
                    if (ok && val != null)
                        values.Add(new JObject { ["type"] = f.Type, ["name"] = f.RawName, ["value"] = val });
                }
                catch (Exception)
                {
                }
            }
            return values;
        }

        /// <summary>A file parameter: pick a file now, it is uploaded when the command is sent.</summary>
        private void AddAttachmentField(StackPanel panel, string rawName, string displayName, string header, string description, bool required)
        {
            panel.Children.Add(new TextBlock { Text = header, Margin = new Thickness(0, 0, 0, 4) });
            var row = new Grid { Margin = new Thickness(0, 0, 0, string.IsNullOrWhiteSpace(description) ? 12 : 4) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var pick = new Button { Content = Loc.T("Slash_PickFile") };
            var name = new TextBlock
            {
                Text = Loc.T("Slash_NoFile"),
                Opacity = 0.7,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(10, 0, 6, 0),
            };
            var clear = new Button { Content = "✕", Visibility = Visibility.Collapsed, MinWidth = 40 };
            Grid.SetColumn(name, 1);
            Grid.SetColumn(clear, 2);
            row.Children.Add(pick);
            row.Children.Add(name);
            row.Children.Add(clear);
            panel.Children.Add(row);
            if (!string.IsNullOrWhiteSpace(description))
            {
                panel.Children.Add(new TextBlock
                {
                    Text = description,
                    FontSize = 12,
                    Opacity = 0.65,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 0, 0, 12),
                });
            }
            _inputControls.Add(pick);
            _inputControls.Add(clear);

            var field = new OptionField { Type = SlashOptionType.Attachment, RawName = rawName, FocusControl = pick };
            pick.Click += async (s, e) =>
            {
                try
                {
                    var picker = new FileOpenPicker { ViewMode = PickerViewMode.List, SuggestedStartLocation = PickerLocationId.PicturesLibrary };
                    picker.FileTypeFilter.Add("*");
                    var file = await picker.PickSingleFileAsync();
                    if (file == null)
                        return;
                    var size = (await file.GetBasicPropertiesAsync()).Size;
                    if (size > MaxFileBytes)
                    {
                        ShowError(Loc.F("Slash_FileTooBig", MaxFileBytes / (1024 * 1024)));
                        return;
                    }
                    ShowError(null);
                    field.File = file;
                    name.Text = $"{file.Name} · {(size >= 1024 * 1024 ? $"{size / 1048576.0:0.0} MB" : $"{Math.Max(1, size / 1024)} KB")}";
                    name.Opacity = 1;
                    clear.Visibility = Visibility.Visible;
                }
                catch (Exception ex)
                {
                    VoiceDiagnostics.Log("Slash-команда: выбор файла", ex);
                }
            };
            clear.Click += (s, e) =>
            {
                field.File = null;
                name.Text = Loc.T("Slash_NoFile");
                name.Opacity = 0.7;
                clear.Visibility = Visibility.Collapsed;
            };
            field.Collect = () =>
            {
                if (field.File != null)
                    return (true, new JValue(0), null);
                if (required)
                    return (false, null, Loc.F("Slash_Required", displayName));
                return (true, null, null);
            };
            _fields.Add(field);
        }

        private static void AddAttachmentNote(StackPanel panel, string header, string description)
        {
            panel.Children.Add(new TextBlock
            {
                Text = header,
                Margin = new Thickness(0, 0, 0, 2),
            });
            if (!string.IsNullOrWhiteSpace(description))
            {
                panel.Children.Add(new TextBlock
                {
                    Text = description,
                    FontSize = 12,
                    Opacity = 0.65,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 0, 0, 2),
                });
            }
            panel.Children.Add(new TextBlock
            {
                Text = Loc.T("Slash_AttachmentUnsupported"),
                FontSize = 13,
                Opacity = 0.75,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 12),
            });
        }

        private List<PickerEntry> GetUserEntries()
        {
            if (_cachedUsers != null)
                return _cachedUsers;

            var list = new List<PickerEntry>();
            var seen = new HashSet<ulong>();

            if (_channel.Guild != null)
            {
                DiscordMember[] guildMembers;
                try { guildMembers = _channel.Guild.Members?.Values.ToArray() ?? Array.Empty<DiscordMember>(); }
                catch (Exception) { guildMembers = Array.Empty<DiscordMember>(); }

                foreach (var member in guildMembers)
                {
                    var entry = MakeUserEntry(member);
                    if (entry != null && seen.Add(entry.Id))
                        list.Add(entry);
                }
            }
            else if (_channel is DiscordDmChannel dm)
            {
                if (dm.Recipients != null)
                {
                    foreach (var recipient in dm.Recipients)
                    {
                        var entry = MakeUserEntry(recipient);
                        if (entry != null && seen.Add(entry.Id))
                            list.Add(entry);
                    }
                }
            }

            var currentUser = (_channel.Discord as DiscordClient ?? DiscordManager.Discord)?.CurrentUser;
            var currentEntry = MakeUserEntry(currentUser);
            if (currentEntry != null && seen.Add(currentEntry.Id))
                list.Add(currentEntry);

            list.Sort((a, b) => string.Compare(a.Display, b.Display, StringComparison.CurrentCultureIgnoreCase));
            _cachedUsers = list;
            return _cachedUsers;
        }

        private List<PickerEntry> GetMentionableEntries()
        {
            if (_cachedMentionables != null)
                return _cachedMentionables;

            var list = new List<PickerEntry>(GetUserEntries());
            if (_channel.Guild != null)
            {
                DiscordRole[] guildRoles;
                try { guildRoles = _channel.Guild.Roles?.Values.ToArray() ?? Array.Empty<DiscordRole>(); }
                catch (Exception) { guildRoles = Array.Empty<DiscordRole>(); }

                foreach (var role in guildRoles
                    .Where(r => r != null)
                    .OrderByDescending(r => r.Position)
                    .ThenBy(r => r.Name ?? "", StringComparer.CurrentCultureIgnoreCase))
                {
                    var label = FormatRoleLabel(role);
                    var rawName = role.Name ?? "";
                    list.Add(new PickerEntry
                    {
                        Id = role.Id,
                        Display = label,
                        ExactName = rawName,
                        SearchText = $"{label} {rawName} {role.Id.ToString(CultureInfo.InvariantCulture)}",
                    });
                }
            }

            _cachedMentionables = list;
            return _cachedMentionables;
        }

        private static PickerEntry MakeUserEntry(DiscordUser user)
        {
            if (user == null || user.Id == 0)
                return null;

            string displayName = null;
            string username = null;
            string nickname = null;
            string globalName = null;
            try { displayName = user.DisplayName; } catch (Exception) { }
            try { username = user.Username; } catch (Exception) { }
            if (user is DiscordMember member)
            {
                try { nickname = member.Nickname; } catch (Exception) { }
            }
            try { globalName = user.GlobalName; } catch (Exception) { }

            if (string.IsNullOrWhiteSpace(displayName))
                displayName = username;
            if (string.IsNullOrWhiteSpace(displayName))
                displayName = user.Id.ToString(CultureInfo.InvariantCulture);

            string label;
            if (!string.IsNullOrWhiteSpace(username)
                && !string.Equals(displayName, username, StringComparison.OrdinalIgnoreCase))
            {
                label = $"{displayName} @{username}";
            }
            else if (!string.IsNullOrWhiteSpace(username))
            {
                label = "@" + username;
            }
            else
            {
                label = displayName;
            }

            return new PickerEntry
            {
                Id = user.Id,
                Display = label,
                ExactName = username ?? displayName,
                SearchText = $"{displayName} {username} @{username} {nickname} {globalName} {user.Id.ToString(CultureInfo.InvariantCulture)}",
            };
        }

        private static List<PickerEntry> FilterEntries(List<PickerEntry> entries, string query)
        {
            var q = (query ?? "").Trim();
            if (q.Length == 0)
                return entries.Take(MaxSuggestions).ToList();

            var starts = new List<PickerEntry>();
            var contains = new List<PickerEntry>();
            foreach (var entry in entries)
            {
                if (entry.Display.StartsWith(q, StringComparison.CurrentCultureIgnoreCase)
                    || (!string.IsNullOrEmpty(entry.ExactName)
                        && entry.ExactName.StartsWith(q, StringComparison.CurrentCultureIgnoreCase)))
                {
                    starts.Add(entry);
                    if (starts.Count >= MaxSuggestions)
                        break;
                }
                else if (entry.SearchText.IndexOf(q, StringComparison.CurrentCultureIgnoreCase) >= 0)
                {
                    if (contains.Count < MaxSuggestions)
                        contains.Add(entry);
                }
            }

            if (starts.Count >= MaxSuggestions)
                return starts;

            var remaining = MaxSuggestions - starts.Count;
            for (int i = 0; i < contains.Count && i < remaining; i++)
                starts.Add(contains[i]);
            return starts;
        }

        private static bool TryParseSnowflake(string text, bool allowRoleMention, out ulong id)
        {
            id = 0;
            if (string.IsNullOrWhiteSpace(text))
                return false;

            var s = text.Trim();
            if (s.StartsWith("<@", StringComparison.Ordinal) && s.EndsWith(">", StringComparison.Ordinal))
            {
                s = s.Substring(2, s.Length - 3);
                if (s.StartsWith("!", StringComparison.Ordinal))
                    s = s.Substring(1);
                else if (allowRoleMention && s.StartsWith("&", StringComparison.Ordinal))
                    s = s.Substring(1);
            }

            return s.Length > 0 && ulong.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out id) && id > 0;
        }

        private static bool CanSeeChannel(DiscordChannel ch)
        {
            try
            {
                return ch.CurrentPermissions.HasPermission(Permissions.AccessChannels);
            }
            catch (Exception)
            {
                return ch.Guild?.CurrentMember == null;
            }
        }

        private static string FormatChannelLabel(DiscordChannel ch)
        {
            if (ch is DiscordDmChannel dm)
            {
                if (!string.IsNullOrWhiteSpace(dm.Name))
                    return dm.Name;
                var names = dm.Recipients?
                    .Where(r => r != null)
                    .Select(r =>
                    {
                        try { return r.DisplayName ?? r.Username; }
                        catch (Exception) { return null; }
                    })
                    .Where(n => !string.IsNullOrWhiteSpace(n))
                    .ToList();
                if (names != null && names.Count > 0)
                    return "@" + string.Join(", ", names);
                return Loc.T("Slash_CurrentChannel");
            }

            var name = ch.Name ?? ch.Id.ToString(CultureInfo.InvariantCulture);
            return ch.Type == ChannelType.Category ? name : "#" + name;
        }

        private static string FormatRoleLabel(DiscordRole role)
        {
            var name = role.Name ?? "";
            if (string.IsNullOrWhiteSpace(name))
                return role.Id.ToString(CultureInfo.InvariantCulture);
            return name.StartsWith("@", StringComparison.Ordinal) ? name : "@" + name;
        }

        private void ShowError(string message)
        {
            _errorText.Text = message ?? "";
            _errorText.Visibility = string.IsNullOrEmpty(message) ? Visibility.Collapsed : Visibility.Visible;
        }

        private void SetControlsEnabled(bool enabled)
        {
            foreach (var ctrl in _inputControls)
                ctrl.IsEnabled = enabled;
            _sendButton.IsEnabled = enabled;
            _cancelButton.IsEnabled = enabled;
        }

        private async Task RunSendAsync()
        {
            if (_busy)
                return;

            ShowError(null);
            _statusText.Visibility = Visibility.Collapsed;

            var values = new JArray();
            var files = new List<(OptionField Field, JObject Option)>();
            foreach (var field in _fields)
            {
                var (ok, val, error) = field.Collect();
                if (!ok)
                {
                    ShowError(error);
                    field.FocusControl?.Focus(FocusState.Programmatic);
                    return;
                }
                if (val != null)
                {
                    var option = new JObject
                    {
                        ["type"] = field.Type,
                        ["name"] = field.RawName,
                        ["value"] = val,
                    };
                    values.Add(option);
                    if (field.Type == SlashOptionType.Attachment && field.File != null)
                        files.Add((field, option));
                }
            }

            _busy = true;
            SetControlsEnabled(false);
            _statusText.Text = Loc.T("Slash_Sending");
            _statusText.Visibility = Visibility.Visible;

            try
            {
                // files first, each into its upload slot; the option's value is the attachment's index
                JArray attachments = null;
                if (files.Count > 0)
                {
                    var client = _channel.Discord as DiscordClient ?? DiscordManager.Discord;
                    attachments = new JArray();
                    for (var i = 0; i < files.Count; i++)
                    {
                        var file = files[i].Field.File;
                        _statusText.Text = Loc.F("Slash_Uploading", file.Name);
                        byte[] bytes;
                        string uploaded;
                        try
                        {
                            bytes = (await FileIO.ReadBufferAsync(file)).ToArray();
                            uploaded = await client.UploadAttachmentAsync(_channel.Id, file.Name, bytes, file.ContentType);
                        }
                        catch (Exception ex)
                        {
                            VoiceDiagnostics.Log("Slash-команда: загрузка файла", ex);
                            ShowError(Loc.F("Slash_UploadFailed", file.Name));
                            return;
                        }
                        files[i].Option["value"] = i;
                        attachments.Add(new JObject
                        {
                            ["id"] = i.ToString(CultureInfo.InvariantCulture),
                            ["filename"] = file.Name,
                            ["uploaded_filename"] = uploaded,
                        });
                    }
                    _statusText.Text = Loc.T("Slash_Sending");
                }

                var accepted = await SlashCommandService.RunAsync(_channel, _command, values, attachments);
                if (accepted)
                {
                    _sent = true;
                    Hide();
                    return;
                }

                ShowError(Loc.T("Slash_Failed"));
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log("Slash-команда", ex);
                ShowError(Loc.T("Slash_Failed"));
            }
            finally
            {
                _busy = false;
                _statusText.Visibility = Visibility.Collapsed;
                if (!_sent)
                    SetControlsEnabled(true);
            }
        }

        internal static async Task<bool> ShowAsync(DiscordChannel channel, SlashCommandInfo command)
        {
            if (_isOpen || channel == null || command == null)
                return false;

            _isOpen = true;
            try
            {
                var dlg = new SlashCommandDialog(channel, command);
                await ((ContentDialog)dlg).ShowAsync();
                return dlg._sent;
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log("Slash-команда", ex);
                return false;
            }
            finally
            {
                _isOpen = false;
            }
        }
    }
}
