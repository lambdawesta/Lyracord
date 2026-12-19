using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DSharpPlus;
using DSharpPlus.Entities;
using Newtonsoft.Json.Linq;

namespace Unicord.Universal.Services
{
    /// <summary>
    /// One thing a user can run from "/": a command, or one of its sub-commands ("/role add").
    /// Shown in the composer's suggestions; its options are the parameters to fill in.
    /// </summary>
    [Windows.UI.Xaml.Data.Bindable]
    public sealed class SlashCommandInfo
    {
        internal JObject Command { get; set; }
        internal string GroupName { get; set; }
        internal string SubcommandName { get; set; }

        /// <summary>1 a slash command, 2 a command in a user's menu, 3 a command in a message's menu.</summary>
        public int Kind { get; internal set; } = 1;

        public string ApplicationId { get; internal set; }
        public string ApplicationName { get; internal set; }

        /// <summary>"/name", "/name sub" or "/name group sub".</summary>
        public string DisplayName { get; internal set; }

        public string Description { get; internal set; }

        /// <summary>The parameters of this command or sub-command (Discord option objects, types 3..11), never null.</summary>
        internal JArray Options { get; set; }

        /// <summary>The top-level command's name, for matching what was typed.</summary>
        public string Name => (string)Command?["name"] ?? "";

        public bool HasOptions => Options != null && Options.Count > 0;

        public override string ToString() => DisplayName ?? "";

        /// <summary>A required file parameter: such a command cannot be run from here yet.</summary>
        public bool NeedsAttachment
            => Options != null && Options.OfType<JObject>().Any(o => (int?)o["type"] == SlashOptionType.Attachment && ((bool?)o["required"] ?? false));
    }

    /// <summary>Discord application command option types.</summary>
    internal static class SlashOptionType
    {
        public const int SubCommand = 1;
        public const int SubCommandGroup = 2;
        public const int String = 3;
        public const int Integer = 4;
        public const int Boolean = 5;
        public const int User = 6;
        public const int Channel = 7;
        public const int Role = 8;
        public const int Mentionable = 9;
        public const int Number = 10;
        public const int Attachment = 11;
    }

    /// <summary>
    /// Bots' slash commands for a user account, the way the official clients do it: the command list comes from the
    /// application command index (server, direct message and the user's own installed apps) and a command is run with
    /// POST /interactions type 2; the bot's reply arrives as a normal message.
    /// </summary>
    internal static class SlashCommandService
    {
        private static readonly TimeSpan CacheLifetime = TimeSpan.FromMinutes(10);
        private static readonly SemaphoreSlim _loadLock = new SemaphoreSlim(1, 1);
        private static readonly Dictionary<ulong, (DateTimeOffset At, List<SlashCommandInfo> Commands, List<SlashCommandInfo> Context)> _cache
            = new Dictionary<ulong, (DateTimeOffset, List<SlashCommandInfo>, List<SlashCommandInfo>)>();

        /// <summary>Commands already loaded for the channel (null when not loaded yet), without waiting.</summary>
        public static IReadOnlyList<SlashCommandInfo> TryGetCached(DiscordChannel channel)
        {
            if (channel == null)
                return null;
            lock (_cache)
                return _cache.TryGetValue(CacheKey(channel), out var hit) && DateTimeOffset.UtcNow - hit.At < CacheLifetime ? hit.Commands : null;
        }

        /// <summary>
        /// Commands of apps in a user's (kind 2) or a message's (kind 3) menu, loaded with the slash commands
        /// (sorted by name). Empty on errors.
        /// </summary>
        public static async Task<IReadOnlyList<SlashCommandInfo>> GetContextCommandsAsync(DiscordChannel channel, int kind)
        {
            if (channel == null)
                return Array.Empty<SlashCommandInfo>();
            await GetCommandsAsync(channel).ConfigureAwait(false);
            lock (_cache)
            {
                if (!_cache.TryGetValue(CacheKey(channel), out var hit))
                    return Array.Empty<SlashCommandInfo>();
                return hit.Context.Where(c => c.Kind == kind).ToList();
            }
        }

        public static void Reset()
        {
            lock (_cache)
                _cache.Clear();
        }

        private static ulong CacheKey(DiscordChannel channel)
            => channel.GuildId ?? channel.Id;

        /// <summary>The commands that can be run in the channel (sorted by name). Empty on errors.</summary>
        public static async Task<IReadOnlyList<SlashCommandInfo>> GetCommandsAsync(DiscordChannel channel)
        {
            var cached = TryGetCached(channel);
            if (cached != null || channel == null)
                return cached ?? (IReadOnlyList<SlashCommandInfo>)Array.Empty<SlashCommandInfo>();

            await _loadLock.WaitAsync().ConfigureAwait(false);
            try
            {
                cached = TryGetCached(channel);
                if (cached != null)
                    return cached;

                var client = channel.Discord as DiscordClient ?? DiscordManager.Discord;
                if (client == null)
                    return Array.Empty<SlashCommandInfo>();

                var inGuild = channel.GuildId.HasValue;
                var sources = new List<Task<string>>
                {
                    Safe(inGuild
                        ? client.GetGuildCommandIndexJsonAsync(channel.GuildId.Value)
                        : client.GetChannelCommandIndexJsonAsync(channel.Id), inGuild ? "сервер" : "личный канал"),
                    Safe(client.GetUserCommandIndexJsonAsync(), "свои приложения"),
                };
                var results = await Task.WhenAll(sources).ConfigureAwait(false);

                var list = new List<SlashCommandInfo>();
                var context = new List<SlashCommandInfo>();
                var seen = new HashSet<string>();
                foreach (var json in results)
                {
                    if (string.IsNullOrWhiteSpace(json))
                        continue;
                    try
                    {
                        Collect(JObject.Parse(json), inGuild, channel.Type, list, context, seen);
                    }
                    catch (Exception ex)
                    {
                        VoiceDiagnostics.Log("Slash-команды: разбор списка", ex);
                    }
                }

                list.Sort((a, b) => string.Compare(a.DisplayName, b.DisplayName, StringComparison.OrdinalIgnoreCase));
                context.Sort((a, b) => string.Compare(a.DisplayName, b.DisplayName, StringComparison.OrdinalIgnoreCase));
                // nothing could be loaded (offline, refused): remember that only for half a minute, not on every key
                var at = results.Any(r => r != null) ? DateTimeOffset.UtcNow : DateTimeOffset.UtcNow - CacheLifetime + TimeSpan.FromSeconds(30);
                lock (_cache)
                    _cache[CacheKey(channel)] = (at, list, context);
                return list;
            }
            finally
            {
                _loadLock.Release();
            }
        }

        private static async Task<string> Safe(Task<string> request, string what)
        {
            try
            {
                return await request.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log($"Slash-команды: список ({what})", ex);
                return null;
            }
        }

        private static void Collect(JObject index, bool inGuild, ChannelType channelType, List<SlashCommandInfo> list, List<SlashCommandInfo> contextList, HashSet<string> seen)
        {
            var apps = new Dictionary<string, string>();
            foreach (var app in index["applications"] as JArray ?? new JArray())
            {
                var id = (string)app["id"];
                if (id != null)
                    apps[id] = (string)app["name"] ?? "";
            }

            // interaction contexts: 0 server, 1 the bot's DM, 2 other direct messages and groups
            var context = inGuild ? 0 : 2;
            foreach (var command in (index["application_commands"] as JArray ?? new JArray()).OfType<JObject>())
            {
                var kind = (int?)command["type"] ?? 1;
                if (kind != 1 && kind != 2 && kind != 3)
                    continue; // entry points (4) open activities
                var id = (string)command["id"];
                if (id == null || !seen.Add(id))
                    continue;
                if (command["contexts"] is JArray contexts && contexts.Count > 0
                    && !contexts.Any(c => (int?)c == context || (!inGuild && (int?)c == 1)))
                    continue;

                var appId = (string)command["application_id"];
                apps.TryGetValue(appId ?? "", out var appName);
                var name = (string)command["name"] ?? "";
                var options = command["options"] as JArray ?? new JArray();

                if (kind != 1)
                {
                    // user and message commands have no "/" and no parameters, only the name shown in the menu
                    var shown = (string)command["name_localized"];
                    var entry = Make(command, appId, appName, null, null, string.IsNullOrWhiteSpace(shown) ? name : shown, "", new JArray());
                    entry.Kind = kind;
                    contextList.Add(entry);
                    continue;
                }

                var subs = options.OfType<JObject>()
                    .Where(o => (int?)o["type"] == SlashOptionType.SubCommand || (int?)o["type"] == SlashOptionType.SubCommandGroup)
                    .ToList();
                if (subs.Count == 0)
                {
                    list.Add(Make(command, appId, appName, null, null, $"/{name}", (string)command["description"], options));
                    continue;
                }

                foreach (var sub in subs)
                {
                    var subName = (string)sub["name"] ?? "";
                    if ((int?)sub["type"] == SlashOptionType.SubCommand)
                    {
                        list.Add(Make(command, appId, appName, null, subName, $"/{name} {subName}", (string)sub["description"], sub["options"] as JArray));
                        continue;
                    }

                    foreach (var leaf in (sub["options"] as JArray ?? new JArray()).OfType<JObject>().Where(o => (int?)o["type"] == SlashOptionType.SubCommand))
                    {
                        var leafName = (string)leaf["name"] ?? "";
                        list.Add(Make(command, appId, appName, subName, leafName, $"/{name} {subName} {leafName}", (string)leaf["description"], leaf["options"] as JArray));
                    }
                }
            }
        }

        private static SlashCommandInfo Make(JObject command, string appId, string appName, string group, string sub, string display, string description, JArray options)
            => new SlashCommandInfo
            {
                Command = command,
                ApplicationId = appId,
                ApplicationName = appName ?? "",
                GroupName = group,
                SubcommandName = sub,
                DisplayName = display,
                Description = description ?? "",
                Options = options ?? new JArray(),
            };

        /// <summary>
        /// Commands matching what was typed after "/": by name start first, then by any word of the full name.
        /// </summary>
        public static IEnumerable<SlashCommandInfo> Filter(IReadOnlyList<SlashCommandInfo> commands, string typed, int max = 25)
        {
            if (commands == null)
                return Enumerable.Empty<SlashCommandInfo>();
            var query = (typed ?? "").Trim().TrimStart('/');
            if (query.Length == 0)
                return commands.Take(max);
            var cult = CultureInfo.InvariantCulture.CompareInfo;
            return commands
                .Select(c => (c, at: cult.IndexOf(c.DisplayName, query, CompareOptions.IgnoreCase)))
                .Where(x => x.at >= 0)
                .OrderBy(x => x.at == 1 ? 0 : 1) // "/query..." first
                .ThenBy(x => x.c.DisplayName, StringComparer.OrdinalIgnoreCase)
                .Select(x => x.c)
                .Take(max);
        }

        /// <summary>
        /// Runs the command with the filled-in parameters: each value an option object
        /// {"type": t, "name": n, "value": v} (snowflakes as strings, numbers as numbers, booleans as booleans).
        /// True once Discord has accepted it (INTERACTION_SUCCESS); the bot's answer comes as a message.
        /// </summary>
        public static Task<bool> RunAsync(DiscordChannel channel, SlashCommandInfo command, JArray values, JArray attachments = null)
        {
            var client = channel.Discord as DiscordClient ?? DiscordManager.Discord;
            var data = CommandData(command, values);
            if (attachments != null)
                data["attachments"] = attachments;
            return InteractionService.RunCommandAsync(client, Payload(channel, command, 2, data), command.DisplayName);
        }

        /// <summary>
        /// Suggestions from the bot for the option being typed (marked "focused": true among the values), as
        /// the official clients ask for them: an interaction of type 4, answered on the gateway. Null when the bot
        /// did not answer in time.
        /// </summary>
        public static Task<JArray> AutocompleteAsync(DiscordChannel channel, SlashCommandInfo command, JArray values)
        {
            var client = channel.Discord as DiscordClient ?? DiscordManager.Discord;
            return InteractionService.AutocompleteAsync(client, Payload(channel, command, 4, CommandData(command, values)));
        }

        /// <summary>A command from a user's or a message's menu, for that user or message.</summary>
        public static Task<bool> RunContextAsync(DiscordChannel channel, SlashCommandInfo command, ulong targetId)
        {
            var client = channel.Discord as DiscordClient ?? DiscordManager.Discord;
            var raw = command.Command;
            var data = new JObject
            {
                ["version"] = (string)raw["version"],
                ["id"] = (string)raw["id"],
                ["name"] = (string)raw["name"],
                ["type"] = command.Kind,
                ["target_id"] = targetId.ToString(CultureInfo.InvariantCulture),
                ["options"] = new JArray(),
                ["application_command"] = raw,
                ["attachments"] = new JArray(),
            };
            if (raw["guild_id"] != null && raw["guild_id"].Type != JTokenType.Null)
                data["guild_id"] = (string)raw["guild_id"];
            var payload = Payload(channel, command, 2, data);
            payload["analytics_location"] = command.Kind == 3 ? "message_context_menu" : "user_context_menu";
            return InteractionService.RunCommandAsync(client, payload, command.DisplayName);
        }

        private static JObject CommandData(SlashCommandInfo command, JArray values)
        {
            var leaf = values ?? new JArray();
            JArray options;
            if (command.SubcommandName == null)
            {
                options = leaf;
            }
            else
            {
                var sub = new JObject
                {
                    ["type"] = SlashOptionType.SubCommand,
                    ["name"] = command.SubcommandName,
                    ["options"] = leaf,
                };
                options = command.GroupName == null
                    ? new JArray(sub)
                    : new JArray(new JObject
                    {
                        ["type"] = SlashOptionType.SubCommandGroup,
                        ["name"] = command.GroupName,
                        ["options"] = new JArray(sub),
                    });
            }

            var raw = command.Command;
            var data = new JObject
            {
                ["version"] = (string)raw["version"],
                ["id"] = (string)raw["id"],
                ["name"] = (string)raw["name"],
                ["type"] = 1,
                ["options"] = options,
                ["application_command"] = raw,
                ["attachments"] = new JArray(),
            };
            if (raw["guild_id"] != null && raw["guild_id"].Type != JTokenType.Null)
                data["guild_id"] = (string)raw["guild_id"];
            return data;
        }

        private static JObject Payload(DiscordChannel channel, SlashCommandInfo command, int type, JObject data)
        {
            var payload = new JObject
            {
                ["type"] = type,
                ["application_id"] = command.ApplicationId,
                ["channel_id"] = channel.Id.ToString(CultureInfo.InvariantCulture),
                ["data"] = data,
                ["analytics_location"] = "slash_ui",
            };
            if (channel.GuildId.HasValue)
                payload["guild_id"] = channel.GuildId.Value.ToString(CultureInfo.InvariantCulture);
            return payload;
        }
    }
}
