using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Threading.Tasks;
using DSharpPlus;
using DSharpPlus.Entities;
using Newtonsoft.Json;
using Unicord.Universal.Services;

// Keep these tests independent of the UWP storage and UI runtime.
namespace Unicord.Universal.Services
{
    static class DiscordManager { public static DiscordClient Discord; }
    static class Loc { public static string T(string key) => key; }
    static class JsonFileStore
    {
        public static readonly Dictionary<string, string> Data = new();
        public static bool Fail;
        public static string Read(string key) => Data.GetValueOrDefault(key);
        public static void Delete(string key) => Data.Remove(key);
        public static bool Write(string key, string json)
        {
            if (Fail) return false;
            Data[key] = json;
            return true;
        }
    }
}

static partial class Program
{
    static async Task CheckVoiceDraft()
    {
        using var c = CreateClient(() => throw new InvalidOperationException(), new CaptureHttp());
        using var other = CreateClient(() => throw new InvalidOperationException(), new CaptureHttp());
        VoiceMessageDraft New() => new(c, 101, 201, new byte[] { 1, 2 }, 600, "AQI=");
        int calls = 0;
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task Send(VoiceMessageDraft d) { calls++; return gate.Task; }
        var draft = New();
        Check(draft.IsPending && calls == 0, "a ten-minute voice recording waits for explicit confirmation");
        Check(!await draft.SendAsync(c, 202, Send) && !await draft.SendAsync(other, 201, Send) && calls == 0,
            "channel and login changes cannot redirect a voice draft");
        var first = draft.SendAsync(c, 201, Send);
        Check(calls == 1 && !await draft.SendAsync(c, 201, Send), "a second tap cannot duplicate an in-flight voice upload");
        gate.SetResult(true);
        Check(await first && !await draft.SendAsync(c, 201, Send) && calls == 1, "confirmed voice upload closes its draft");
        draft = New();
        draft.Discard();
        Check(!await draft.SendAsync(c, 201, Send) && calls == 1, "a deleted voice draft cannot be sent");
        draft = New();
        try { await draft.SendAsync(c, 201, _ => Task.FromException(new IOException())); }
        catch (IOException) { }
        Check(draft.IsPending && calls == 1 && await draft.SendAsync(c, 201, Send) && calls == 2,
            "an upload failure allows a manual retry");
        draft = New();
        try { await draft.SendAsync(c, 201, d => { d.Discard(); throw new IOException(); }); }
        catch (IOException) { }
        Check(!draft.IsPending, "a late failure cannot restore an abandoned voice draft");
    }

    static async Task CheckBookmarks()
    {
        using var client = CreateClient(() => throw new InvalidOperationException(), new CaptureHttp());
        using var other = CreateClient(() => throw new InvalidOperationException(), new CaptureHttp());
        typeof(BaseDiscordClient).GetProperty("CurrentUser").SetValue(other,
            JsonConvert.DeserializeObject<DiscordUser>("{\"id\":\"102\"}"));
        DiscordManager.Discord = client;
        var dm = JsonConvert.DeserializeObject<DiscordDmChannel>("{\"id\":\"201\",\"type\":1,\"name\":\"Books\"}");
        dm.Discord = client;
        ((System.Collections.IDictionary)typeof(DiscordClient).GetField("_privateChannels", Internal).GetValue(client))[dm.Id] = dm;
        var msg = JsonConvert.DeserializeObject<DiscordMessage>(JsonConvert.SerializeObject(new {
            id = "301", channel_id = "201", content = "Find me " + new string('a', 171) + "📎 hidden tail",
            attachments = new[] { new { id = "10", filename = "private.bin", url = "https://offline.invalid/private.bin" } }
        }));
        msg.Discord = client;
        await MessageBookmarks.ToggleAsync(msg);
        var first = MessageBookmarks.Snapshot().Items[0];
        Check(MessageBookmarks.Contains(301) && first.ChannelId == 201 && first.Matches("FIND ME") && first.Matches("books"),
            "bookmarks retain a searchable excerpt, channel and jump target");
        var json = JsonFileStore.Data["bookmarks_101.json"];
        Check(!json.Contains("private.bin") && !json.Contains("hidden tail") && !first.Excerpt.Contains('\uFFFD')
            && first.Excerpt.Length == 180 && first.Excerpt.EndsWith("…"), "a bookmark omits attachment data and never splits an emoji");
        await MessageBookmarks.EditFolderAsync(101, null, "Study", 301);
        await MessageBookmarks.EditFolderAsync(101, "Study", "Notes");
        Check(first.Folder == "" && MessageBookmarks.Snapshot().Items[0].Matches("NOTES"), "folder rename preserves previous UI snapshot");
        await MessageBookmarks.EditFolderAsync(101, "Notes", null);
        Check(MessageBookmarks.Snapshot().Items[0].Folder == "", "deleting a folder keeps the bookmark");
        JsonFileStore.Fail = true;
        try { await MessageBookmarks.RemoveAsync(101, 301); } catch (IOException) { }
        finally { JsonFileStore.Fail = false; }
        Check(MessageBookmarks.Contains(301), "a failed write does not drop the bookmark");
        DiscordManager.Discord = other;
        Check(!MessageBookmarks.Contains(301), "bookmarks are separate for each account");
        bool blocked = false;
        try { await MessageBookmarks.RemoveAsync(101, 301); } catch (InvalidOperationException) { blocked = true; }
        DiscordManager.Discord = client;
        Check(blocked && MessageBookmarks.Contains(301), "old account actions are rejected and saved bookmarks survive reload");
        await MessageBookmarks.ToggleAsync(msg);
        Check(!MessageBookmarks.Contains(301), "toggling a bookmark removes it");
        MessageBookmarks.DeleteForAccount(101);
        Check(JsonFileStore.Data.Count == 0, "removing the account clears its local bookmark file");
        DiscordManager.Discord = null;
    }
}
