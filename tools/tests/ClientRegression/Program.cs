// Offline regression checks. Both HTTP and the gateway are replaced before any operations.
using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using DSharpPlus;
using DSharpPlus.AsyncEvents;
using DSharpPlus.Entities;
using DSharpPlus.EventArgs;
using DSharpPlus.Net;
using DSharpPlus.Net.WebSocket;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Unicord.Universal.Extensions;

static partial class Program
{
    static async Task Main()
    {
        await CheckPermissions().WaitAsync(TimeSpan.FromSeconds(5));
        await CheckReconnect(true).WaitAsync(TimeSpan.FromSeconds(5));
        await CheckReconnect(false).WaitAsync(TimeSpan.FromSeconds(5));
        await CheckNetworkReturn().WaitAsync(TimeSpan.FromSeconds(5));
        await CheckSuspendDuringRetry().WaitAsync(TimeSpan.FromSeconds(5));
        await CheckAcks().WaitAsync(TimeSpan.FromSeconds(10));
        await CheckMessages().WaitAsync(TimeSpan.FromSeconds(10));
        await CheckHeartbeat().WaitAsync(TimeSpan.FromSeconds(15));
        CheckCacheBudget();
        CheckReadySnapshot();
        await CheckVoiceDraft().WaitAsync(TimeSpan.FromSeconds(5));
        await CheckBookmarks().WaitAsync(TimeSpan.FromSeconds(5));
    }

    static void Check(bool condition, string description)
    {
        if (!condition) throw new Exception("FAILED: " + description);
        Console.WriteLine("OK: " + description);
    }

    // These are synthetic entities. No account data, gateway traffic or HTTP connections.
    static DiscordClient CreateClient(Func<FakeSocket> socket, CaptureHttp http, bool auto = true)
    {
        var client = new DiscordClient(new DiscordConfiguration
        {
            TokenType = TokenType.Bearer, Token = "offline-placeholder",
            LoggerFactory = NullLoggerFactory.Instance,
            AutoReconnect = auto, ReconnectIndefinitely = true,
            WebSocketClientFactory = _ => socket()
        });
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var api = typeof(BaseDiscordClient).GetProperty("ApiClient", flags).GetValue(client);
        var rest = typeof(DiscordApiClient).GetProperty("_rest", flags).GetValue(api);
        var field = rest.GetType().GetField("<HttpClient>k__BackingField", flags);
        ((HttpClient)field.GetValue(rest)).Dispose();
        field.SetValue(rest, new HttpClient(http));

        var user = JsonConvert.DeserializeObject<DiscordUser>("{\"id\":\"101\"}");
        var info = JsonConvert.DeserializeObject<GatewayInfo>("{\"session_start_limit\":{\"max_concurrency\":32}}");
        typeof(BaseDiscordClient).GetProperty("CurrentUser").SetValue(client, user);
        typeof(DiscordClient).GetProperty("GatewayInfo").SetValue(client, info);
        typeof(DiscordClient).GetProperty("GatewayUri").SetValue(client, new Uri("wss://offline.invalid"));
        return client;
    }

    static async Task CheckPermissions()
    {
        var http = new CaptureHttp();
        using var client = CreateClient(() => throw new InvalidOperationException(), http);
        var guild = JsonConvert.DeserializeObject<DiscordGuild>("{\"id\":\"201\"}");
        guild.Discord = client;
        const long high = (1L << 42) | (1L << 44) | (1L << 46) | (1L << 49) | (1L << 55);
        var role = await guild.CreateRoleAsync("test", (Permissions)high);
        Check(http.Last["permissions"]?.Type == JTokenType.String && http.Last.Value<string>("permissions") == high.ToString(), "create preserves high bits");
        await role.ModifyAsync(permissions: role.Permissions | Permissions.SendMessages);
        Check(http.Last.Value<string>("permissions") == (high | 2048).ToString(), "edit preserves visible and unknown bits");
        await role.ModifyAsync(name: "renamed");
        Check(!http.Last.ContainsKey("permissions"), "rename omits permissions");
        await role.ModifyAsync(permissions: Permissions.None);
        Check(http.Last.Value<string>("permissions") == "0", "explicitly clearing permissions sends zero");

        var channel = JsonConvert.DeserializeObject<DiscordChannel>("{\"id\":\"202\",\"type\":0}");
        channel.Discord = client;
        await channel.AddOverwriteAsync(role, (Permissions)high, (Permissions)(1L << 50));
        Check(http.Last.Value<string>("allow") == high.ToString() &&
            http.Last.Value<string>("deny") == (1L << 50).ToString(), "channel allow and deny preserve high bits");
    }

    static async Task CheckReconnect(bool auto)
    {
        var sockets = new List<FakeSocket>();
        using var client = CreateClient(() => { var s = new FakeSocket(); sockets.Add(s); return s; }, new CaptureHttp(), auto);
        await client.ConnectAsync();
        await client.DisconnectAsync(4002);
        Check(sockets.Count == 1, "suspend does not reconnect");
        await client.ConnectAsync();
        await sockets[0].Close(1006);
        Check(sockets.Count == 2, "late close from old socket is ignored");
        await sockets[1].Close(1006);
        Check(sockets.Count == (auto ? 3 : 2), "resume keeps AutoReconnect=" + auto);
        if (!auto) return;
        await sockets[2].Close(-1);
        Check(sockets.Count == 4, "a second network loss also reconnects");
        await client.DisconnectAsync();
        Check(sockets.Count == 4, "explicit disconnect stays disconnected");
    }

    static async Task CheckNetworkReturn()
    {
        int calls = 0;
        using var client = CreateClient(() => new FakeSocket { Fail = ++calls == 2 }, new CaptureHttp());
        await client.ConnectAsync();
        await client.DisconnectAsync(4002);
        var resume = client.ConnectAsync();
        Check(calls == 2 && !resume.IsCompleted, "offline resume waits for network");
        client.WakeReconnect();
        await resume;
        Check(calls == 3, "network return wakes the pending attempt");
    }

    static async Task CheckSuspendDuringRetry()
    {
        int calls = 0;
        using var client = CreateClient(() => new FakeSocket { Fail = ++calls == 1 }, new CaptureHttp());
        var first = client.ConnectAsync();
        Check(calls == 1 && !first.IsCompleted, "failed attempt is waiting for network");
        await client.DisconnectAsync(4002);
        await first;
        await client.ConnectAsync();
        client.WakeReconnect();
        Check(calls == 2, "suspend stops retry loop and resume opens one socket");
    }

    const BindingFlags Internal = BindingFlags.Instance | BindingFlags.NonPublic;

    static async Task CheckAcks()
    {
        foreach (var scenario in new[] { "message-error", "guild-error", "empty-body" })
        {
            var http = new CaptureHttp { Scenario = scenario };
            using var client = CreateClient(() => throw new InvalidOperationException(), http);
            var api = typeof(BaseDiscordClient).GetProperty("ApiClient", Internal).GetValue(client);
            Task Ack(ulong message) => (Task)typeof(DiscordApiClient).GetMethod("AcknowledgeMessageAsync", Internal)
                .Invoke(api, new object[] { message, 201UL });
            Task Guild() => (Task)typeof(DiscordApiClient).GetMethod("AcknowledgeGuildAsync", Internal)
                .Invoke(api, new object[] { 300UL });

            bool failed = false;
            try { await (scenario == "guild-error" ? Guild() : Ack(1001)); }
            catch (HttpRequestException) { failed = true; }
            Check(failed == scenario.EndsWith("-error"), "initial ACK: " + scenario);
            await Task.WhenAll(Ack(1002), Guild()).WaitAsync(TimeSpan.FromSeconds(2));
            Check(http.Calls == 3, "message and guild ACKs resume after " + scenario);
        }
    }

    static async Task CheckMessages()
    {
        using var client = CreateClient(() => throw new InvalidOperationException(), new CaptureHttp());
        var dispatch = typeof(DiscordClient).GetMethod("HandleSocketMessageAsync", Internal);
        int sequence = 0;
        async Task Emit(string type, object data)
        {
            var evt = new { op = 0, t = type, d = data, s = ++sequence };
            using var stream = new System.IO.MemoryStream(System.Text.Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(evt)));
            await (Task)dispatch.Invoke(client, new object[] { stream, null });
        }

        var dm = JsonConvert.DeserializeObject<DiscordDmChannel>("{\"id\":\"201\",\"type\":1,\"last_message_id\":\"1001\"}");
        dm.Discord = client;
        var dms = (System.Collections.IDictionary)typeof(DiscordClient).GetField("_privateChannels", Internal).GetValue(client);
        dms[dm.Id] = dm;
        DiscordMessage seen = null;
        MessageUpdateEventArgs patch = null;
        client.MessageCreated += (sender, e) => { seen = e.Message; return Task.CompletedTask; };
        client.MessageUpdated += (sender, e) => { patch = e; return Task.CompletedTask; };

        var author = new { id = "123", username = "test", discriminator = "0" };
        var file = new { id = "1111", filename = "example.txt", size = 5 };
        var created = new { id = "1002", channel_id = "201", content = "test", author, attachments = new[] { file },
            pinned = true, mentions = Array.Empty<object>(), mention_roles = Array.Empty<object>() };
        await Emit("MESSAGE_CREATE", created);
        Check(seen?.Id == 1002 && dm.LastMessageId == 1002 && dm.IsUnread(), "first DM creates unread state and advances activity");
        var firstCopy = seen;
        await Emit("MESSAGE_CREATE", created);
        Check(dm.ReadState.MentionCount == 1, "duplicate DM counts once");
        Check(ReferenceEquals(firstCopy, seen), "replay reuses the message cache entry");

        await Emit("MESSAGE_UPDATE", new { id = "1002", channel_id = "201", embeds = new[] { new { title = "Preview" } } });
        Check(patch?.HasEmbeds == true && seen.Attachments.Count == 1 && seen.Pinned && seen.Content == "test",
            "embed-only update preserves file, pin and text");
        await Emit("MESSAGE_UPDATE", new { id = "1002", channel_id = "201", attachments = new[] { new { id = "1112", filename = "new.txt", size = 4 } } });
        Check(seen.Attachments[0].Id == 1112 && seen.Pinned, "replacement with the same attachment count");
        await Emit("MESSAGE_UPDATE", new { id = "1002", channel_id = "201", attachments = Array.Empty<object>(), pinned = false });
        Check(seen.Attachments.Count == 0 && !seen.Pinned, "explicit empty array and false remove attachment and pin");
        var copy = JsonConvert.DeserializeObject<DiscordMessage>("{\"id\":\"999\",\"channel_id\":\"201\",\"pinned\":true,\"content\":\"retained\"}");
        copy.Discord = client;
        await Emit("MESSAGE_UPDATE", new { id = "999", channel_id = "201", embeds = Array.Empty<object>() });
        patch.ApplyTo(copy);
        Check(patch.Message.Id == 999 && !patch.HasPinned && copy.Pinned && copy.Content == "retained", "uncached update keeps omitted fields");

        await Emit("MESSAGE_ACK", new { channel_id = "201", message_id = "1002" });
        Check(!dm.IsUnread(), "DM ACK clears unread");
        await Emit("MESSAGE_CREATE", new { id = "1003", channel_id = "201", author, content = "next" });
        await Emit("MESSAGE_CREATE", created);
        Check(dm.LastMessageId == 1003 && dm.ReadState.LastMessageId == 1002 && dm.ReadState.MentionCount == 1,
            "late DM cannot roll back activity or duplicate mentions");
        await Emit("MESSAGE_CREATE", new { id = "1004", channel_id = "201", author = new { id = "101", username = "self" }, content = "mine" });
        await Emit("MESSAGE_ACK", new { channel_id = "201", message_id = "1002" });
        Check(!dm.IsUnread() && dm.ReadState.LastMessageId == 1004, "own DM advances read cursor and ignores stale ACK");

        var guild = JsonConvert.DeserializeObject<DiscordGuild>("{\"id\":\"300\",\"name\":\"test\",\"channels\":[{\"id\":\"301\",\"type\":0,\"guild_id\":\"300\",\"last_message_id\":\"1001\"}]}");
        guild.Discord = client;
        typeof(DiscordGuild).GetField("_members", Internal).SetValue(guild, new System.Collections.Concurrent.ConcurrentDictionary<ulong, DiscordMember>());
        var guilds = (System.Collections.IDictionary)typeof(DiscordClient).GetField("_guilds", Internal).GetValue(client);
        guilds[guild.Id] = guild;
        var channel = guild.Channels[301];
        channel.Discord = client;
        await Emit("MESSAGE_ACK", new { channel_id = "301", message_id = "1001" });
        await Emit("MESSAGE_CREATE", new { guild_id = "300", id = "1004", channel_id = "301", content = "normal", author });
        Check(channel.LastMessageId == 1004 && channel.IsUnread() && channel.ReadState.MentionCount == 0, "plain guild post is unread without a mention");
        await Emit("MESSAGE_CREATE", new { guild_id = "300", id = "1005", channel_id = "301", content = "tag", author,
            mentions = new[] { new { id = "101", username = "self" } } });
        Check(channel.ReadState.MentionCount == 1, "direct mention still counts");
        await Emit("MESSAGE_ACK", new { channel_id = "301", message_id = "1005" });
        await Emit("MESSAGE_ACK", new { channel_id = "301", message_id = "1001", manual = true });
        Check(channel.IsUnread() && channel.LastMessageId == 1005, "manual mark unread leaves activity intact");
    }

    static async Task CheckHeartbeat()
    {
        foreach (var scenario in new[] { "ready", "loading", "reconnect", "fresh", "hung-write", "hung-close",
                                         "suspend", "rejected", "remote", "auto-off" })
        {
            var sockets = new List<FakeSocket>();
            using var client = CreateClient(() =>
            {
                var socket = new FakeSocket { Echo = true };
                sockets.Add(socket);
                return socket;
            }, new CaptureHttp(), scenario != "auto-off");
            await client.ConnectAsync();
            var first = sockets[0];
            first.HangSend = scenario == "hung-write";
            first.HangClose = scenario == "hung-close" || scenario == "suspend";
            first.Reject = scenario == "rejected";
            if (scenario == "remote")
                await first.Close(4001);
            else if (scenario == "reconnect" || scenario == "fresh")
                await client.ReconnectAsync(scenario == "fresh");
            else
            {
                typeof(DiscordClient).GetField("_skippedHeartbeats", Internal).SetValue(client, first.HangSend ? 0 : 6);
                typeof(DiscordClient).GetField("_heartbeatInterval", Internal).SetValue(client, 100);
                typeof(DiscordClient).GetField("_guildDownloadCompleted", Internal).SetValue(client, scenario != "loading");
                await (Task)typeof(DiscordClient).GetMethod("SendHeartbeatAsync", Internal).Invoke(client, new object[] { 1L });
            }
            if (scenario == "suspend")
            {
                first.HangClose = false;
                await client.DisconnectAsync(4002);
            }
            if (scenario is "suspend" or "rejected" or "remote" or "auto-off")
            {
                if (scenario == "suspend") await Task.Delay(2200);
                Check(sockets.Count == 1, "no unwanted reconnect: " + scenario);
                continue;
            }

            for (int i = 0; i < 160 && sockets.Count == 1; i++)
                await Task.Delay(25);
            Check(sockets.Count == 2, "one replacement socket: " + scenario);
            await first.Close(1006);
            Check(sockets.Count == 2, "late disconnect ignored: " + scenario);
        }
    }

    static void CheckCacheBudget()
    {
        using var c = CreateClient(() => throw new InvalidOperationException(), new CaptureHttp());
        var ring = (RingBuffer<DiscordMessage>)typeof(DiscordClient).GetProperty("MessageCache", Internal).GetValue(c);
        void Add(int i) => ring.Add(JsonConvert.DeserializeObject<DiscordMessage>($"{{\"id\":\"{i}\",\"channel_id\":\"401\"}}"));
        bool Matches(params ulong[] ids)
        {
            var cached = c.GetCachedChannelMessages(401, 10);
            if (cached.Count != ids.Length) return false;
            for (int i = 0; i < ids.Length; i++)
                if (cached[i].Id != ids[i]) return false;
            return true;
        }

        c.ResizeMessageCache(4);
        for (int i = 1; i <= 6; i++) Add(i);
        Check(Matches(3, 4, 5, 6), "message cache wraps at its new budget");
        c.ResizeMessageCache(3);
        Check(Matches(4, 5, 6) && ring.TryGet(m => true, out var first) && first.Id == 4,
            "shrinking a wrapped ring preserves the newest messages in insertion order");
        Add(7);
        c.ResizeMessageCache(8);
        Add(8);
        Check(Matches(5, 6, 7, 8), "raising the budget preserves existing messages and insertion point");
        ring.Remove(m => m.Id == 6);
        c.ResizeMessageCache(5);
        Check(Matches(5, 7, 8) && !ring.TryGet(m => m.Id == 6, out _), "deleted messages stay deleted after resize");
        ring.Clear();
        c.ResizeMessageCache(1);
        Add(9);
        Add(10);
        Check(Matches(10), "a cleared ring can shrink to a single slot");
    }

    static void CheckReadySnapshot()
    {
        using var c = CreateClient(() => throw new InvalidOperationException(), new CaptureHttp());
        var type = typeof(DiscordClient).Assembly.GetType("DSharpPlus.Net.Abstractions.ReadyPayload", true);
        var prepare = typeof(DiscordClient).GetMethod("PrepareReadyGuilds", Internal);
        bool Ready(string guilds) => (bool)prepare.Invoke(c, new[] {
            JsonConvert.DeserializeObject("{\"guilds\":" + guilds + "}", type) });
        Check(Ready("[{\"id\":\"301\",\"version\":\"42\",\"data_mode\":\"full\",\"properties\":{\"version\":99}}," +
                    "{\"id\":\"302\",\"version\":43},{\"id\":\"303\"}]") && c.ReadyGuildVersionCount == 2,
            "READY collects numeric and string guild versions and skips missing versions");
        var snapshot = (IDictionary<string, string>)typeof(DiscordClient).GetField("_readyGuildVersions", Internal).GetValue(c);
        Check(snapshot["301"] == "42" && snapshot["302"] == "43", "outer READY versions take precedence over guild properties");
        Check(Ready("[]") && c.ReadyGuildVersionCount == 0 && snapshot.Count == 2,
            "a new READY replaces the version snapshot without mutating existing readers");
    }

    sealed class CaptureHttp : HttpMessageHandler
    {
        public int Calls;
        public string Scenario;
        public JObject Last { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            if (Calls == 1 && Scenario?.EndsWith("-error") == true)
                throw new HttpRequestException("offline");
            if (Calls == 1 && Scenario == "empty-body")
                return new HttpResponseMessage(HttpStatusCode.NoContent) { Content = new StringContent("") };
            Last = JObject.Parse(await request.Content.ReadAsStringAsync(cancellationToken));
            var response = (JObject)Last.DeepClone();
            response["id"] = "303";
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(response.ToString()) };
        }
    }

    sealed class FakeSocket : IWebSocketClient
    {
        public bool Fail, Echo, HangSend, HangClose, Reject;
        public IWebProxy Proxy => null;
        public IReadOnlyDictionary<string, string> DefaultHeaders => new Dictionary<string, string>();
        public bool AddDefaultHeader(string name, string value) => true;
        public bool RemoveDefaultHeader(string name) => true;
        public Task ConnectAsync(Uri uri) => Fail ? Task.FromException(new HttpRequestException("offline")) : Task.CompletedTask;
        public Task SendMessageAsync(string message) => HangSend ? Task.Delay(Timeout.Infinite) : Task.CompletedTask;
        // A peer may reply with a different close status than the one the app sent.
        public Task DisconnectAsync(int code = 1000, string message = "")
            => HangClose ? Task.Delay(Timeout.Infinite) : Close(Reject ? 4004 : Echo ? code : 1000);
        public Task Close(int code)
        {
            var args = new SocketCloseEventArgs();
            typeof(SocketCloseEventArgs).GetProperty("CloseCode").SetValue(args, code);
            return Disconnected(this, args);
        }
        public void Dispose() { }
        public event AsyncEventHandler<IWebSocketClient, SocketCloseEventArgs> Disconnected;
        public event AsyncEventHandler<IWebSocketClient, SocketEventArgs> Connected { add { } remove { } }
        public event AsyncEventHandler<IWebSocketClient, SocketMessageEventArgs> MessageReceived { add { } remove { } }
        public event AsyncEventHandler<IWebSocketClient, SocketErrorEventArgs> ExceptionThrown { add { } remove { } }
    }
}
