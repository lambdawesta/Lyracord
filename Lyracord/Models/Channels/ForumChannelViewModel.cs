using System;
using System.Linq;
using System.Threading.Tasks;
using DSharpPlus;
using DSharpPlus.Entities;
using Unicord.Universal.Models.Messages;
using Unicord.Universal.Models.User;

namespace Unicord.Universal.Models.Channels
{
    public class ForumChannelViewModel : ChannelPageViewModelBase
    {
        internal ForumChannelViewModel(ulong channelId, ViewModelBase parent = null)
            : base(channelId, false, parent)
        {
            if (Channel is not DiscordForumChannel forum)
                throw new InvalidOperationException();

            IsLoading = true;
            ForumThreads = new ForumThreadsCollection(this, discord);

            foreach (var thread in ForumChannel.Threads.OrderByDescending(t => t.FirstMessage?.CreationTimestamp))
                ForumThreads.Add(new ForumThreadViewModel(thread, null, this));
        }

        public DiscordForumChannel ForumChannel
            => (DiscordForumChannel)Channel;

        public ForumThreadsCollection ForumThreads { get; }

        /// <summary>Tags the post list is filtered by (posts with any of them); empty: all posts.</summary>
        public System.Collections.Generic.List<ulong> TagFilter { get; } = new System.Collections.Generic.List<ulong>();

        /// <summary>Newest posts first instead of recent activity first.</summary>
        public bool SortByCreation { get; set; }

        /// <summary>
        /// Reloads the list from Discord's post search with the current filter and sort. The list normally starts with
        /// the cached active threads (unsorted, unfiltered), so they are dropped here.
        /// </summary>
        public void ReloadPosts()
        {
            ForumThreads.Reset();
            _ = ForumThreads.LoadMoreItemsAsync(25);
        }

        public async Task LoadPostData()
        {
            if (!ForumChannel.CurrentPermissions.HasPermission(Permissions.ReadMessageHistory) || !ForumChannel.Threads.Any())
                return;

            // the first messages (reactions, picture) matter most: ask for them first; the authors' presences
            // were awaited before them and held the whole card back
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var creators = ForumChannel.Threads.Select(c => c.CreatorId).ToArray();
            _ = Task.Run(async () =>
            {
                try { await ForumChannel.Guild.RequestUserPresencesAsync(creators); }
                catch (Exception ex) { Unicord.Universal.Services.VoiceDiagnostics.Log("Форум: статусы авторов", ex); }
            });

            DiscordForumDataResult result;
            try
            {
                result = await discord.GetForumPostDataAsync(ForumChannel, ForumChannel.Threads.Select(t => t.Id).ToArray())
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Unicord.Universal.Services.VoiceDiagnostics.Log("Форум: данные постов", ex);
                return;
            }
            Unicord.Universal.Services.VoiceDiagnostics.Log($"Замер: форум {ForumChannel.Name}: данные {result?.ThreadData?.Count ?? 0} постов за {watch.ElapsedMilliseconds} мс");

            if (result?.ThreadData == null)
                return;

            syncContext.Post((o) =>
            {
                foreach (var thread in result.ThreadData)
                {
                    var viewModel = ForumThreads.FirstOrDefault(v => v.Id == thread.Key);
                    if (viewModel == null) continue;

                    var data = thread.Value;
                    if (data.FirstMessage != null)
                        viewModel.FirstMessage = new MessageViewModel(data.FirstMessage);
                    if (data.Creator != null)
                        viewModel.Creator = new UserViewModel(data.Creator, ForumChannel.GuildId);
                }
            }, null);
        }
    }
}
