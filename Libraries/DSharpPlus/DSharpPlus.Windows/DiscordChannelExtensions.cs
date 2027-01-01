using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using DSharpPlus.Entities;
using DSharpPlus.Net.Abstractions;
using DSharpPlus.Net.Serialization;
using Windows.Storage.Streams;
using Windows.Web.Http;

namespace DSharpPlus.Windows
{
    public static class DiscordChannelExtensions
    {
        public static async Task SendFilesWithProgressAsync(this DiscordChannel channel, HttpClient httpClient, string message, IEnumerable<IMention> mentions, DiscordMessage replyTo, Dictionary<string, IInputStream> files, IProgress<double?> progress)
        {
            var progress2 = new Progress<HttpProgress>(e =>
            {
                if (e.TotalBytesToSend > 0)
                    progress.Report((e.BytesSent / (double)e.TotalBytesToSend) * 100);
            });

            using (var httpRequestMessage = new HttpRequestMessage(HttpMethod.Post, new Uri($"https://discordapp.com/api/v8/channels/{channel.Id}/messages")))
            {
                httpRequestMessage.Headers.Add("Authorization", DSharpPlus.Utilities.GetFormattedToken(channel.Discord));
                var cont = new HttpMultipartFormDataContent();
                httpRequestMessage.Content = cont;
                var pld = new RestChannelMessageCreatePayload
                {
                    HasContent = !string.IsNullOrWhiteSpace(message),
                    Content = message
                };

                if (mentions != null)
                    pld.Mentions = new DiscordMentions(mentions);
                if (replyTo != null)
                    pld.MessageReference = new InternalDiscordMessageReference() { MessageId = replyTo.Id };

                cont.Add(new HttpStringContent(DiscordJson.SerializeObject(pld)), "payload_json");
                var index = 0;
                foreach (var file in files)
                    cont.Add(new HttpStreamContent(file.Value), $"file{index++}", file.Key);

                using (var response = await httpClient.SendRequestAsync(httpRequestMessage).AsTask(progress2))
                    response.EnsureSuccessStatusCode();
            }
        }
    }
}
