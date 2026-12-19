using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace DSharpPlus
{
    public sealed partial class DiscordClient
    {
        /// <summary>
        /// A nonce for user-side interactions: a snowflake of the current time (the official clients send one and get it
        /// back in INTERACTION_CREATE / INTERACTION_SUCCESS / INTERACTION_FAILURE).
        /// </summary>
        public static string NewInteractionNonce()
            => (((ulong)(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 1420070400000L)) << 22).ToString();

        /// <summary>
        /// Sends a user interaction (POST /interactions) as the official clients do: a component press or select
        /// (type 3) or a modal submit (type 5). The caller builds "data"; this adds session_id and the nonce.
        /// </summary>
        public Task SendInteractionAsync(JObject payload, string nonce)
        {
            payload["session_id"] = this.GatewaySessionId;
            payload["nonce"] = nonce;
            return this.ApiClient.PostInteractionAsync(payload.ToString(Formatting.None));
        }

        /// <summary>
        /// The slash commands a user can run, as the official clients load them: a server's index
        /// (GET /guilds/{id}/application-command-index), a direct message's (GET /channels/{id}/application-command-index)
        /// and the apps the user installed (GET /users/@me/application-command-index). Raw JSON with
        /// "applications" and "application_commands".
        /// </summary>
        public Task<string> GetGuildCommandIndexJsonAsync(ulong guildId)
            => this.ApiClient.GetRawJsonAsync($"{Net.Endpoints.GUILDS}/:guild_id/application-command-index", new { guild_id = guildId });

        public Task<string> GetChannelCommandIndexJsonAsync(ulong channelId)
            => this.ApiClient.GetRawJsonAsync($"{Net.Endpoints.CHANNELS}/:channel_id/application-command-index", new { channel_id = channelId });

        public Task<string> GetUserCommandIndexJsonAsync()
            => this.ApiClient.GetRawJsonAsync($"{Net.Endpoints.USERS}{Net.Endpoints.ME}/application-command-index", new { });

        /// <summary>
        /// Posts a poll (POST /channels/{id}/messages with "poll"): a question, 1..10 answers, how many hours it
        /// stays open (1..768) and whether several answers may be chosen.
        /// </summary>
        public async Task<Entities.DiscordMessage> SendPollAsync(ulong channelId, string question, IEnumerable<string> answers, int durationHours, bool allowMultiselect)
        {
            var poll = new JObject
            {
                ["question"] = new JObject { ["text"] = question },
                ["answers"] = new JArray(answers.Select(a => new JObject { ["poll_media"] = new JObject { ["text"] = a } })),
                ["duration"] = Math.Max(1, Math.Min(768, durationHours)),
                ["allow_multiselect"] = allowMultiselect,
                ["layout_type"] = 1,
            };
            var body = new JObject
            {
                ["content"] = "",
                ["poll"] = poll,
                ["nonce"] = NewInteractionNonce(),
            };
            var json = await this.ApiClient.PostChannelJsonAsync(channelId, Net.Endpoints.MESSAGES, body.ToString(Formatting.None)).ConfigureAwait(false);
            return this.ApiClient.PrepareMessageFromJson(json);
        }

        /// <summary>Starts a group direct message with these people (up to 9 others).</summary>
        public Task<Entities.DiscordDmChannel> CreateGroupDmAsync(IEnumerable<ulong> recipientIds)
            => this.ApiClient.CreateUserGroupDmAsync(recipientIds);

        /// <summary>Adds someone to a group direct message (PUT /channels/{id}/recipients/{user}).</summary>
        public Task AddGroupDmRecipientAsync(ulong channelId, ulong userId)
            => this.ApiClient.RawRequestAsync(Net.RestRequestMethod.PUT, $"{Net.Endpoints.CHANNELS}/:channel_id/recipients/:user_id",
                new { channel_id = channelId, user_id = userId });

        /// <summary>Removes someone from a group direct message (only its owner may).</summary>
        public Task RemoveGroupDmRecipientAsync(ulong channelId, ulong userId)
            => this.ApiClient.RawRequestAsync(Net.RestRequestMethod.DELETE, $"{Net.Endpoints.CHANNELS}/:channel_id/recipients/:user_id",
                new { channel_id = channelId, user_id = userId });

        /// <summary>Renames a group direct message; null or empty returns it to the members' names.</summary>
        public Task RenameGroupDmAsync(ulong channelId, string name)
        {
            var body = new JObject { ["name"] = string.IsNullOrWhiteSpace(name) ? JValue.CreateNull() : (JToken)name.Trim() };
            return this.ApiClient.RawRequestAsync(Net.RestRequestMethod.PATCH, $"{Net.Endpoints.CHANNELS}/:channel_id",
                new { channel_id = channelId }, body.ToString(Formatting.None));
        }

        /// <summary>Leaves a group direct message (DELETE /channels/{id}); it disappears from the list.</summary>
        public async Task LeaveGroupDmAsync(ulong channelId)
        {
            await this.ApiClient.RawRequestAsync(Net.RestRequestMethod.DELETE, $"{Net.Endpoints.CHANNELS}/:channel_id",
                new { channel_id = channelId }).ConfigureAwait(false);
            this._privateChannels.TryRemove(channelId, out _);
        }

        /// <summary>One page of a server's audit log (newest first), as JSON: audit_log_entries, users, webhooks...</summary>
        public Task<string> GetAuditLogJsonAsync(ulong guildId, ulong? before = null, int limit = 50, int? actionType = null)
            => this.ApiClient.GetAuditLogJsonAsync(guildId, before, Math.Max(1, Math.Min(100, limit)), actionType);

        /// <summary>New positions of some roles (PATCH /guilds/{id}/roles); the others keep theirs.</summary>
        public Task MoveRolesAsync(ulong guildId, IEnumerable<KeyValuePair<ulong, int>> positions)
        {
            var body = new JArray(positions.Select(p => new JObject
            {
                ["id"] = p.Key.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["position"] = p.Value,
            }));
            return this.ApiClient.RawRequestAsync(Net.RestRequestMethod.PATCH, $"{Net.Endpoints.GUILDS}/:guild_id{Net.Endpoints.ROLES}",
                new { guild_id = guildId }, body.ToString(Formatting.None));
        }

        /// <summary>A server's events with how many people are interested (fresh from Discord, not the cache).</summary>
        public async Task<IReadOnlyList<Entities.DiscordScheduledGuildEvent>> GetGuildEventsAsync(ulong guildId)
        {
            var events = await this.ApiClient.GetScheduledGuildEventsAsync(guildId, true).ConfigureAwait(false);
            if (this._guilds.TryGetValue(guildId, out var guild))
            {
                foreach (var evt in events)
                    guild._scheduledEvents[evt.Id] = evt;
            }
            return events;
        }

        /// <summary>The ids of the server's events the current user marked "interested".</summary>
        public async Task<HashSet<ulong>> GetMyGuildEventInterestsAsync(ulong guildId)
        {
            var json = await this.ApiClient.GetMyScheduledEventsJsonAsync(guildId).ConfigureAwait(false);
            var ids = new HashSet<ulong>();
            if (string.IsNullOrWhiteSpace(json))
                return ids;
            foreach (var item in JArray.Parse(json))
            {
                if (ulong.TryParse((string)item["guild_scheduled_event_id"], out var id))
                    ids.Add(id);
            }
            return ids;
        }

        /// <summary>Marks or unmarks an event as "interested" (PUT / DELETE .../scheduled-events/{id}/users/@me).</summary>
        public Task SetGuildEventInterestAsync(ulong guildId, ulong eventId, bool interested)
            => this.ApiClient.RawRequestAsync(interested ? Net.RestRequestMethod.PUT : Net.RestRequestMethod.DELETE,
                $"{Net.Endpoints.GUILDS}/:guild_id{Net.Endpoints.EVENTS}/:event_id{Net.Endpoints.USERS}{Net.Endpoints.ME}",
                new { guild_id = guildId, event_id = eventId });

        /// <summary>Forwards a message to a channel (message_reference type 1), as the official clients do.</summary>
        public async Task<Entities.DiscordMessage> ForwardMessageAsync(ulong targetChannelId, Entities.DiscordMessage message)
        {
            var reference = new JObject
            {
                ["type"] = 1,
                ["message_id"] = message.Id.ToString(),
                ["channel_id"] = message.ChannelId.ToString(),
            };
            var guildId = message.Channel?.GuildId;
            if (guildId != null)
                reference["guild_id"] = guildId.Value.ToString();
            var body = new JObject
            {
                ["message_reference"] = reference,
                ["nonce"] = NewInteractionNonce(),
            };
            var json = await this.ApiClient.PostChannelJsonAsync(targetChannelId, Net.Endpoints.MESSAGES, body.ToString(Formatting.None)).ConfigureAwait(false);
            return this.ApiClient.PrepareMessageFromJson(json);
        }

        /// <summary>
        /// Sends a voice message the way the official clients do: asks for an upload slot
        /// (POST /channels/{id}/attachments), puts the OGG Opus file there (plain HTTPS, no token), then posts the
        /// message with the IS_VOICE_MESSAGE flag, its length and waveform (base64 of up to 256 amplitude bytes).
        /// </summary>
        public async Task<Entities.DiscordMessage> SendVoiceMessageAsync(ulong channelId, byte[] ogg, double durationSeconds, string waveform)
        {
            const string FileName = "voice-message.ogg";
            var slotRequest = new JObject
            {
                ["files"] = new JArray(new JObject
                {
                    ["filename"] = FileName,
                    ["file_size"] = ogg.Length,
                    ["id"] = "0",
                    ["is_clip"] = false,
                }),
            };
            var slotJson = await this.ApiClient.PostChannelJsonAsync(channelId, "/attachments", slotRequest.ToString(Formatting.None)).ConfigureAwait(false);
            var slot = JObject.Parse(slotJson)["attachments"]?[0];
            var uploadUrl = (string)slot?["upload_url"];
            var uploadedName = (string)slot?["upload_filename"];
            if (uploadUrl == null || uploadedName == null)
                throw new InvalidOperationException("no upload slot for the voice message");

            using (var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromMinutes(2) })
            using (var content = new System.Net.Http.ByteArrayContent(ogg))
            {
                content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("audio/ogg");
                var put = await http.PutAsync(uploadUrl, content).ConfigureAwait(false);
                put.EnsureSuccessStatusCode();
            }

            var message = new JObject
            {
                ["content"] = "",
                ["flags"] = 1 << 13,
                ["nonce"] = NewInteractionNonce(),
                ["attachments"] = new JArray(new JObject
                {
                    ["id"] = "0",
                    ["filename"] = FileName,
                    ["uploaded_filename"] = uploadedName,
                    ["duration_secs"] = Math.Round(durationSeconds, 2),
                    ["waveform"] = waveform,
                }),
            };
            var json = await this.ApiClient.PostChannelJsonAsync(channelId, Net.Endpoints.MESSAGES, message.ToString(Formatting.None)).ConfigureAwait(false);
            return this.ApiClient.PrepareMessageFromJson(json);
        }

        /// <summary>
        /// Puts a file where Discord's upload slot says (POST /channels/{id}/attachments, then a plain PUT) and
        /// returns the slot's file name, to be referred to as "uploaded_filename" in a message or an interaction.
        /// </summary>
        public async Task<string> UploadAttachmentAsync(ulong channelId, string fileName, byte[] data, string contentType)
        {
            var slotRequest = new JObject
            {
                ["files"] = new JArray(new JObject
                {
                    ["filename"] = fileName,
                    ["file_size"] = data.Length,
                    ["id"] = "0",
                    ["is_clip"] = false,
                }),
            };
            var slotJson = await this.ApiClient.PostChannelJsonAsync(channelId, "/attachments", slotRequest.ToString(Formatting.None)).ConfigureAwait(false);
            var slot = JObject.Parse(slotJson)["attachments"]?[0];
            var uploadUrl = (string)slot?["upload_url"];
            var uploadedName = (string)slot?["upload_filename"];
            if (uploadUrl == null || uploadedName == null)
                throw new InvalidOperationException("no upload slot for the file");

            using (var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromMinutes(5) })
            using (var content = new System.Net.Http.ByteArrayContent(data))
            {
                content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(
                    string.IsNullOrWhiteSpace(contentType) ? "application/octet-stream" : contentType);
                var put = await http.PutAsync(uploadUrl, content).ConfigureAwait(false);
                put.EnsureSuccessStatusCode();
            }
            return uploadedName;
        }

        /// <summary>Sets the current user's votes in a poll (all chosen answers; empty removes the vote).</summary>
        public Task VotePollAsync(ulong channelId, ulong messageId, IEnumerable<int> answerIds)
            => this.ApiClient.VotePollAsync(channelId, messageId, answerIds.ToArray());

        /// <summary>
        /// Sets or clears the current user's custom status via PATCH /users/@me/settings and mirrors it in local
        /// UserSettings and presence activities. Passing null/empty text and emoji clears the status.
        /// </summary>
        public async Task UpdateCustomStatusAsync(string text, string emojiName = null, ulong? emojiId = null, DateTimeOffset? expiresAt = null)
        {
            var cleanText = string.IsNullOrWhiteSpace(text) ? null : text.Trim();
            var cleanEmoji = string.IsNullOrWhiteSpace(emojiName) ? null : emojiName.Trim();
            ulong? cleanEmojiId = emojiId.HasValue && emojiId.Value != 0 ? emojiId : null;

            JObject payload;
            Entities.DiscordUserCustomStatus saved;
            if (cleanText == null && cleanEmoji == null && cleanEmojiId == null)
            {
                payload = new JObject { ["custom_status"] = JValue.CreateNull() };
                saved = null;
            }
            else
            {
                var statusObj = new JObject
                {
                    ["text"] = cleanText != null ? (JToken)cleanText : JValue.CreateNull(),
                    ["expires_at"] = expiresAt.HasValue
                        ? (JToken)expiresAt.Value.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ", System.Globalization.CultureInfo.InvariantCulture)
                        : JValue.CreateNull(),
                    ["emoji_id"] = cleanEmojiId.HasValue
                        ? (JToken)cleanEmojiId.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)
                        : JValue.CreateNull(),
                    ["emoji_name"] = cleanEmoji != null ? (JToken)cleanEmoji : JValue.CreateNull(),
                };
                payload = new JObject { ["custom_status"] = statusObj };
                saved = new Entities.DiscordUserCustomStatus
                {
                    Text = cleanText,
                    ExpiresAt = expiresAt,
                    EmojiId = cleanEmojiId,
                    EmojiName = cleanEmoji,
                };
            }

            await this.ApiClient.PatchUserSettingsAsync(payload.ToString(Formatting.None)).ConfigureAwait(false);

            this.UserSettings ??= new Entities.DiscordUserSettings();
            this.UserSettings.CustomStatus = saved;

            if (this.CurrentUser != null)
            {
                Entities.DiscordActivity customActivity = null;
                if (saved != null)
                {
                    var emoji = cleanEmoji != null || cleanEmojiId.HasValue
                        ? new Entities.DiscordEmoji { Id = cleanEmojiId ?? 0, Name = cleanEmoji }
                        : null;
                    customActivity = new Entities.DiscordActivity(new Net.Abstractions.TransportActivity
                    {
                        Name = "Custom Status",
                        ActivityType = Entities.ActivityType.Custom,
                        State = cleanText,
                        Emoji = emoji,
                    });
                }

                if (this._presences.TryGetValue(this.CurrentUser.Id, out var pr))
                {
                    var next = new List<Entities.DiscordActivity>();
                    if (customActivity != null)
                        next.Add(customActivity);
                    if (pr._internalActivities != null)
                    {
                        foreach (var a in pr._internalActivities)
                        {
                            if (a != null && a.ActivityType != Entities.ActivityType.Custom)
                                next.Add(a);
                        }
                    }
                    pr._internalActivities = next.ToArray();
                    pr.Activity = next.FirstOrDefault();
                }
                else if (customActivity != null)
                {
                    this._presences[this.CurrentUser.Id] = new Entities.DiscordPresence
                    {
                        Discord = this,
                        Activity = customActivity,
                        _internalActivities = new[] { customActivity },
                        Status = this.CurrentUser.Presence?.Status ?? Entities.UserStatus.Online,
                        InternalUser = new Net.Abstractions.TransportUser { Id = this.CurrentUser.Id },
                    };
                }
            }
        }
    }
}
