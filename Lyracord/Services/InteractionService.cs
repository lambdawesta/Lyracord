using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Messaging;
using DSharpPlus;
using DSharpPlus.Entities;
using DSharpPlus.EventArgs;
using Newtonsoft.Json.Linq;
using Unicord.Universal.Utilities;
using Windows.ApplicationModel.Core;
using Windows.UI.Core;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;

namespace Unicord.Universal.Services
{
    /// <summary>A vote added to or removed from a poll (MESSAGE_POLL_VOTE_ADD / _REMOVE).</summary>
    internal sealed class PollVoteMessage
    {
        public ulong UserId;
        public ulong MessageId;
        public int AnswerId;
        public bool Added;
    }

    /// <summary>
    /// Bot components for a user account, as the official clients do them: a press or a select is sent with
    /// POST /interactions (type 3) and a nonce; Discord answers on the gateway with INTERACTION_SUCCESS or
    /// INTERACTION_FAILURE for that nonce, or INTERACTION_MODAL_CREATE when the bot asks for a form (shown here as a
    /// dialog and sent back as type 5). DSharpPlus does not know these events, so they arrive as UnknownEvent; poll
    /// vote events come the same way and go on to the polls through the messenger.
    /// </summary>
    internal static class InteractionService
    {
        private static readonly Dictionary<string, TaskCompletionSource<bool>> _pending = new Dictionary<string, TaskCompletionSource<bool>>();
        private static readonly Dictionary<string, TaskCompletionSource<JArray>> _suggestions = new Dictionary<string, TaskCompletionSource<JArray>>();

        /// <summary>
        /// Asks a bot for suggestions (interaction type 4); Discord passes its answer on as
        /// APPLICATION_COMMAND_AUTOCOMPLETE_RESPONSE with the same nonce. Null after 5 s or on failure.
        /// </summary>
        public static async Task<JArray> AutocompleteAsync(DiscordClient client, JObject payload)
        {
            if (client == null)
                return null;
            var nonce = DiscordClient.NewInteractionNonce();
            var done = new TaskCompletionSource<JArray>();
            lock (_suggestions)
                _suggestions[nonce] = done;
            try
            {
                await client.SendInteractionAsync(payload, nonce).ConfigureAwait(false);
                var first = await Task.WhenAny(done.Task, Task.Delay(TimeSpan.FromSeconds(5))).ConfigureAwait(false);
                return first == done.Task ? done.Task.Result : null;
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log("Боты: подсказки команды", ex);
                return null;
            }
            finally
            {
                lock (_suggestions)
                    _suggestions.Remove(nonce);
            }
        }

        public static void Attach(DiscordClient client)
        {
            client.UnknownEvent -= OnUnknownEvent;
            client.UnknownEvent += OnUnknownEvent;
        }

        /// <summary>A button press, or a select with its chosen values. True when the bot answered in time.</summary>
        public static Task<bool> PressAsync(DiscordMessage message, DiscordComponent component, string[] values = null)
        {
            var client = message.Discord as DiscordClient ?? DiscordManager.Discord;
            var data = new JObject
            {
                ["component_type"] = (int)component.Type,
                ["custom_id"] = component.CustomId,
            };
            if (values != null)
            {
                data["type"] = (int)component.Type;
                data["values"] = new JArray(values);
            }

            var payload = new JObject
            {
                ["type"] = 3,
                ["application_id"] = (message.ApplicationId ?? message.Author?.Id ?? 0).ToString(),
                ["channel_id"] = message.ChannelId.ToString(),
                ["message_id"] = message.Id.ToString(),
                ["message_flags"] = (int)(message.Flags ?? 0),
                ["data"] = data,
            };
            var guildId = message.Channel?.GuildId;
            if (guildId != null)
                payload["guild_id"] = guildId.Value.ToString();

            return RunAsync(client, payload, $"кнопка {component.CustomId}");
        }

        /// <summary>A slash command (type 2, built by SlashCommandService). True when Discord accepted it in time.</summary>
        public static Task<bool> RunCommandAsync(DiscordClient client, JObject payload, string name)
            => RunAsync(client, payload, $"команда {name}");

        private static async Task<bool> RunAsync(DiscordClient client, JObject payload, string what)
        {
            var nonce = DiscordClient.NewInteractionNonce();
            var done = new TaskCompletionSource<bool>();
            lock (_pending)
                _pending[nonce] = done;
            try
            {
                await client.SendInteractionAsync(payload, nonce).ConfigureAwait(false);
                // the bot has 3 s to answer, Discord reports failure a little later; 15 s is the outer limit
                var first = await Task.WhenAny(done.Task, Task.Delay(TimeSpan.FromSeconds(15))).ConfigureAwait(false);
                var ok = first == done.Task && done.Task.Result;
                if (!ok)
                    VoiceDiagnostics.Log($"Боты: {what}: {(first == done.Task ? "бот ответил ошибкой" : "нет ответа")}");
                return ok;
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log($"Боты: {what}", ex);
                return false;
            }
            finally
            {
                lock (_pending)
                    _pending.Remove(nonce);
            }
        }

        private static void Complete(JObject json, bool ok)
        {
            var nonce = (string)json?["nonce"];
            if (nonce == null)
                return;
            TaskCompletionSource<bool> done;
            lock (_pending)
                _pending.TryGetValue(nonce, out done);
            done?.TrySetResult(ok);
        }

        public static async Task ShowFailureAsync()
        {
            try
            {
                await UIUtilities.ShowErrorDialogAsync(Loc.T("Bot_FailedTitle"), Loc.T("Bot_Failed"));
            }
            catch (Exception)
            {
            }
        }

        private static Task OnUnknownEvent(DiscordClient client, UnknownEventArgs e)
        {
            try
            {
                var name = e.EventName?.ToUpperInvariant();
                switch (name)
                {
                    case "INTERACTION_SUCCESS":
                        Complete(JObject.Parse(e.Json), true);
                        break;
                    case "INTERACTION_FAILURE":
                        {
                            var json = JObject.Parse(e.Json);
                            Complete(json, false);
                            var nonce = (string)json["nonce"];
                            TaskCompletionSource<JArray> wait = null;
                            if (nonce != null)
                                lock (_suggestions)
                                    _suggestions.TryGetValue(nonce, out wait);
                            wait?.TrySetResult(null);
                            break;
                        }
                    case "APPLICATION_COMMAND_AUTOCOMPLETE_RESPONSE":
                        {
                            var json = JObject.Parse(e.Json);
                            var nonce = (string)json["nonce"];
                            TaskCompletionSource<JArray> wait = null;
                            if (nonce != null)
                                lock (_suggestions)
                                    _suggestions.TryGetValue(nonce, out wait);
                            wait?.TrySetResult(json["choices"] as JArray ?? new JArray());
                            break;
                        }
                    case "INTERACTION_MODAL_CREATE":
                        {
                            var json = JObject.Parse(e.Json);
                            Complete(json, true);
                            // a slash command's dialog closes on this same success: let it go before the form opens,
                            // only one ContentDialog can be shown at a time
                            _ = CoreApplication.MainView.CoreWindow.Dispatcher.RunAsync(CoreDispatcherPriority.Normal,
                                async () =>
                                {
                                    await Task.Delay(400);
                                    await ShowModalAsync(client, json);
                                });
                            break;
                        }
                    case "MESSAGE_POLL_VOTE_ADD":
                    case "MESSAGE_POLL_VOTE_REMOVE":
                        {
                            var json = JObject.Parse(e.Json);
                            var vote = new PollVoteMessage
                            {
                                UserId = (ulong)json["user_id"],
                                MessageId = (ulong)json["message_id"],
                                AnswerId = (int)json["answer_id"],
                                Added = name == "MESSAGE_POLL_VOTE_ADD",
                            };
                            WeakReferenceMessenger.Default.Send(vote);
                            break;
                        }
                }
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log($"Боты: событие {e.EventName}", ex);
            }
            return Task.CompletedTask;
        }

        /// <summary>A bot's form: its text fields in a dialog; "send" posts the values back (type 5).</summary>
        private static async Task ShowModalAsync(DiscordClient client, JObject modal)
        {
            try
            {
                var panel = new StackPanel();
                var fields = new List<(string CustomId, TextBox Box, bool Required, bool IsLabelRow, string RowId)>();
                foreach (var row in modal["components"] as JArray ?? new JArray())
                {
                    var rowType = (int?)row["type"] ?? 1;
                    if (rowType == 18 && row["component"] is JObject labeledInput && (int?)labeledInput["type"] == 4)
                    {
                        var labelText = (string)row["label"] ?? (string)labeledInput["label"];
                        var paragraph = (int?)labeledInput["style"] == 2;
                        var box = new TextBox
                        {
                            Header = labelText,
                            PlaceholderText = (string)labeledInput["placeholder"] ?? "",
                            Text = (string)labeledInput["value"] ?? "",
                            AcceptsReturn = paragraph,
                            TextWrapping = paragraph ? TextWrapping.Wrap : TextWrapping.NoWrap,
                            MinHeight = paragraph ? 96 : 0,
                            Margin = new Thickness(0, 0, 0, 12),
                        };
                        if ((int?)labeledInput["max_length"] is int max && max > 0)
                            box.MaxLength = max;
                        panel.Children.Add(box);
                        fields.Add(((string)labeledInput["custom_id"], box, (bool?)labeledInput["required"] ?? true, true, (string)row["id"]));
                        continue;
                    }

                    foreach (var input in row["components"] as JArray ?? new JArray())
                    {
                        if ((int?)input["type"] != 4)
                            continue;
                        var paragraph = (int?)input["style"] == 2;
                        var box = new TextBox
                        {
                            Header = (string)input["label"],
                            PlaceholderText = (string)input["placeholder"] ?? "",
                            Text = (string)input["value"] ?? "",
                            AcceptsReturn = paragraph,
                            TextWrapping = paragraph ? TextWrapping.Wrap : TextWrapping.NoWrap,
                            MinHeight = paragraph ? 96 : 0,
                            Margin = new Thickness(0, 0, 0, 12),
                        };
                        if ((int?)input["max_length"] is int max && max > 0)
                            box.MaxLength = max;
                        panel.Children.Add(box);
                        fields.Add(((string)input["custom_id"], box, (bool?)input["required"] ?? true, false, null));
                    }
                }

                var dialog = new ContentDialog
                {
                    Title = (string)modal["title"],
                    Content = new ScrollViewer { Content = panel, MaxHeight = 360 },
                    PrimaryButtonText = Loc.T("Bot_ModalSend"),
                    CloseButtonText = Loc.T("Bot_ModalCancel"),
                };
                UIUtilities.KeepClearOfSystemBars(dialog);
                dialog.PrimaryButtonClick += (s, a) =>
                {
                    foreach (var field in fields)
                    {
                        if (field.Required && string.IsNullOrWhiteSpace(field.Box.Text))
                        {
                            a.Cancel = true;
                            field.Box.Focus(FocusState.Programmatic);
                            return;
                        }
                    }
                };
                if (await dialog.ShowAsync() != ContentDialogResult.Primary)
                    return;

                var rows = new JArray();
                foreach (var field in fields)
                {
                    var textInput = new JObject
                    {
                        ["type"] = 4,
                        ["custom_id"] = field.CustomId,
                        ["value"] = field.Box.Text ?? "",
                    };
                    if (field.IsLabelRow)
                    {
                        var labelObj = new JObject
                        {
                            ["type"] = 18,
                            ["component"] = textInput,
                        };
                        if (!string.IsNullOrEmpty(field.RowId) && int.TryParse(field.RowId, out var numericId))
                            labelObj["id"] = numericId;
                        rows.Add(labelObj);
                    }
                    else
                    {
                        rows.Add(new JObject
                        {
                            ["type"] = 1,
                            ["components"] = new JArray(textInput),
                        });
                    }
                }

                var channelId = (ulong)modal["channel_id"];
                var payload = new JObject
                {
                    ["type"] = 5,
                    ["application_id"] = (string)modal["application"]?["id"],
                    ["channel_id"] = channelId.ToString(),
                    ["data"] = new JObject
                    {
                        ["id"] = (string)modal["id"],
                        ["custom_id"] = (string)modal["custom_id"],
                        ["components"] = rows,
                    },
                };
                if (client.TryGetCachedChannel(channelId, out var channel) && channel?.GuildId is ulong guildId)
                    payload["guild_id"] = guildId.ToString();

                if (!await RunAsync(client, payload, $"форма {(string)modal["custom_id"]}"))
                    await ShowFailureAsync();
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log("Боты: форма", ex);
            }
        }
    }
}
