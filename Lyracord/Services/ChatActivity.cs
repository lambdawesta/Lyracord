using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using DSharpPlus;
using DSharpPlus.EventArgs;
using Windows.UI.Core;
using Windows.UI.Xaml;

namespace Unicord.Universal.Services
{
    // Metro pages create rows manually. Batch changes while the page is visible so a burst
    // of gateway events cannot trigger a separate layout pass for every message.
    internal static class ChatActivity
    {
        public static void Watch(FrameworkElement page, Action<DiscordClient, HashSet<ulong>> refresh, bool refreshOnReady = false)
        {
            var dispatcher = page.Dispatcher;
            var gate = new object();
            DiscordClient active = null;
            bool visible = false;
            HashSet<ulong> pending = null;

            Task Changed(DiscordClient client, ReadStateUpdateEventArgs e)
                => Queue(client, e.ReadState.Id);

            Task BulkChanged(DiscordClient client, ChannelUnreadUpdateEventArgs e)
                => Queue(client, 0, e.ReadStates?.Keys);

            Task Ready(DiscordClient client, ReadyEventArgs e) => Queue(client, 0);

            Task Deleted(DiscordClient client, MessageDeleteEventArgs e)
                => e.Channel is DSharpPlus.Entities.DiscordDmChannel ? Queue(client, e.Channel.Id) : Task.CompletedTask;

            Task Queue(DiscordClient client, ulong id, IEnumerable<ulong> bulk = null)
            {
                lock (gate)
                {
                    if (!ReferenceEquals(client, active))
                        return Task.CompletedTask;
                    if (pending == null)
                    {
                        pending = new HashSet<ulong>();
                        if (visible)
                            _ = FlushAsync(client, pending);
                    }
                    if (id != 0)
                        pending.Add(id);
                    if (bulk != null)
                        pending.UnionWith(bulk);
                }
                return Task.CompletedTask;
            }

            async Task FlushAsync(DiscordClient client, HashSet<ulong> batch)
            {
                try
                {
                    await Task.Delay(1500).ConfigureAwait(false);
                    await dispatcher.RunAsync(CoreDispatcherPriority.Low, () =>
                    {
                        lock (gate)
                        {
                            if (!visible || pending != batch || !ReferenceEquals(active, client))
                                return;
                            pending = null;
                        }
                        if (ReferenceEquals(client, DiscordManager.Discord))
                            refresh(client, batch);
                    });
                }
                catch (Exception ex) { VoiceDiagnostics.Log("Чаты: обновление индикаторов", ex); }
            }

            void VisibilityChanged(object sender, VisibilityChangedEventArgs args)
            {
                lock (gate)
                {
                    visible = args.Visible;
                    if (visible && active != null && pending != null)
                        _ = FlushAsync(active, pending);
                }
            }

            page.Loaded += (s, e) =>
            {
                lock (gate)
                {
                    if (active != null)
                        return;
                    active = DiscordManager.Discord;
                    if (active != null)
                    {
                        visible = Window.Current.Visible;
                        Window.Current.VisibilityChanged += VisibilityChanged;
                        active.ReadStateUpdated += Changed;
                        active.ChannelUnreadUpdated += BulkChanged;
                        active.MessageDeleted += Deleted;
                        if (refreshOnReady)
                            active.Ready += Ready;
                    }
                }
            };
            page.Unloaded += (s, e) =>
            {
                lock (gate)
                {
                    if (active != null)
                    {
                        Window.Current.VisibilityChanged -= VisibilityChanged;
                        active.ReadStateUpdated -= Changed;
                        active.ChannelUnreadUpdated -= BulkChanged;
                        active.MessageDeleted -= Deleted;
                        if (refreshOnReady)
                            active.Ready -= Ready;
                    }
                    visible = false;
                    active = null;
                    pending = null;
                }
            };
        }
    }
}
