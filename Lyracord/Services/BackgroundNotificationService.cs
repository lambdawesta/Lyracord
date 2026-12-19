using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Messaging;
using DSharpPlus.Entities;
using DSharpPlus.EventArgs;
using Microsoft.Extensions.Logging;
using Unicord.Universal.Background.Tasks;
using Unicord.Universal.Extensions;
using Unicord.Universal.Shared;
using Windows.ApplicationModel;
using Windows.ApplicationModel.Background;
using Windows.Foundation;
using Windows.Foundation.Metadata;
using static Unicord.Constants;

namespace Unicord.Universal.Services
{
    class BackgroundNotificationService : BaseService<BackgroundNotificationService>
    {
        private readonly ILogger<BackgroundNotificationService> _logger
            = Logger.GetLogger<BackgroundNotificationService>();

        private BadgeManager _badgeManager;
        private TileManager _tileManager;
        private SecondaryTileManager _secondaryTileManager;

        internal async Task StartupAsync()
        {
            if (await StartFullTrustBackgroundTaskAsync())
            {
                foreach (var task in BackgroundTaskRegistration.AllTasks.Values.Where(i =>
                    i.Name.Equals(PERIODIC_BACKGROUND_TASK_NAME) ||
                    i.Name.Equals(REALTIME_BACKGROUND_TASK_NAME)))
                {
                    _logger.LogInformation("Disabling {TaskName} task because full-trust task is running.", task.Name);
                    task.Unregister(true);
                }
            }
            else
            {
                // await RegisterRealtimeBackgroundTaskAsync();
                await StartInProcTaskAsync();
            }
        }

        private async Task<bool> RegisterToastActivationBackgroundTaskAsync()
        {
            try
            {
                if (BackgroundTaskRegistration.AllTasks.Values.Any(i => i.Name.Equals(TOAST_BACKGROUND_TASK_NAME)))
                    return true;

                var status = await BackgroundExecutionManager.RequestAccessAsync();
                if (status is BackgroundAccessStatus.Denied or BackgroundAccessStatus.DeniedBySystemPolicy or BackgroundAccessStatus.DeniedByUser)
                {
                    _logger.LogError("Failed to register background task for toast notification because {Reason}", status.ToString());
                    return false;
                }

                var builder = new BackgroundTaskBuilder() { Name = TOAST_BACKGROUND_TASK_NAME };
                builder.SetTrigger(new ToastNotificationActionTrigger());
                var registration = builder.Register();

                _logger.LogInformation("Registered background task for toast activation.");

                return true;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to register background task for toast activation.");
            }

            return false;
        }

        private async Task<bool> StartFullTrustBackgroundTaskAsync()
        {
            if (!App.LocalSettings.Read(BACKGROUND_NOTIFICATIONS_FULL_TRUST, true))
            {
                _logger.LogDebug("Not starting full-trust notifications process, disabled by user.");
                return false;
            }

            // disable this prior to FCU because it seems to just crash, and inbuilt notifications work better
            if (!ApiInformation.IsApiContractPresent(typeof(UniversalApiContract).FullName, 5))
            {
                _logger.LogDebug("Not starting full-trust notifications process, disabled by OS version check.");
                return false;
            }

            if (!await RegisterToastActivationBackgroundTaskAsync())
            {
                _logger.LogDebug("Not starting full-trust notifications process, failed to register toast activation task.");
                return false;
            }

            // Windows 10 Mobile has no full-trust process: use the in-process managers (badge, tiles) instead
            if (!ApiInformation.IsApiContractPresent(typeof(FullTrustAppContract).FullName, 1))
            {
                _logger.LogDebug("Not starting full-trust notifications process, not supported on this device.");
                return false;
            }

            try
            {
                await FullTrustProcessLauncher.LaunchFullTrustProcessForCurrentAppAsync();
                _logger.LogInformation("Launched full-trust notifications process.");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to launch full-trust notifications process.");
                return false;
            }

            try
            {
                if (ApiInformation.IsApiContractPresent(typeof(StartupTaskContract).FullName, 1))
                {
                    var notifyTask = await StartupTask.GetAsync("UnicordBackgroundTask");
                    var state = await notifyTask.RequestEnableAsync();

                    _logger.LogInformation("Full-trust notifications startup task state -> {State}", state);
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to enable startup task for full-trust notifications process.");
            }

            return true;
        }

        private async Task<bool> RegisterPeriodicBackgroundTaskAsync()
        {
            try
            {
                if (BackgroundTaskRegistration.AllTasks.Values.Any(i => i.Name.Equals(PERIODIC_BACKGROUND_TASK_NAME)))
                    return true;

                var status = await BackgroundExecutionManager.RequestAccessAsync();
                if (status is BackgroundAccessStatus.Denied or BackgroundAccessStatus.DeniedBySystemPolicy or BackgroundAccessStatus.DeniedByUser)
                    return false;

                var builder = new BackgroundTaskBuilder()
                {
                    Name = PERIODIC_BACKGROUND_TASK_NAME,
                    TaskEntryPoint = typeof(PeriodicNotificationsTask).FullName,
                    IsNetworkRequested = true
                };

                builder.SetTrigger(new TimeTrigger(15, false));

                var registration = builder.Register();
                return true;
            }
            catch (Exception ex)
            {
                Logger.LogError(ex);
            }

            return false;
        }

        private async Task<bool> RegisterRealtimeBackgroundTaskAsync()
        {
            try
            {
                if (BackgroundTaskRegistration.AllTasks.Values.Any(i => i.Name.Equals(REALTIME_BACKGROUND_TASK_NAME)))
                    return true;

                var status = await BackgroundExecutionManager.RequestAccessAsync();
                if (status is BackgroundAccessStatus.Denied or BackgroundAccessStatus.DeniedBySystemPolicy or BackgroundAccessStatus.DeniedByUser)
                    return false;

                var builder = new BackgroundTaskBuilder()
                {
                    Name = REALTIME_BACKGROUND_TASK_NAME,
                    TaskEntryPoint = typeof(RealtimeNotificationsTask).FullName,
                    IsNetworkRequested = true
                };

                builder.AddCondition(new SystemCondition(SystemConditionType.InternetAvailable));
                // builder.AddCondition(new SystemCondition(SystemConditionType.BackgroundWorkCostNotHigh));

                builder.SetTrigger(new SystemTrigger(SystemTriggerType.InternetAvailable, false));

                var registration = builder.Register();
                return true;
            }
            catch (Exception ex)
            {
                Logger.LogError(ex);
            }

            return false;
        }

        private async Task StartInProcTaskAsync()
        {
            _badgeManager = new BadgeManager(DiscordManager.Discord);
            _tileManager = new TileManager(DiscordManager.Discord);
            _secondaryTileManager = new SecondaryTileManager(DiscordManager.Discord);

            try
            {
                await _tileManager.InitialiseAsync();
                await _secondaryTileManager.InitialiseAsync();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to initialise in-process tiles.");
                VoiceDiagnostics.Log("Живая плитка", ex);
            }

            // The service lives as long as the window and survives sign-out: on the next sign-in it is started
            // again, and registering the same recipient twice throws "already subscribed", which broke the rest
            // of READY handling (back button, friends tile, contacts).
            WeakReferenceMessenger.Default.UnregisterAll(this);
            WeakReferenceMessenger.Default.Register<BackgroundNotificationService, MessageAcknowledgeEventArgs>(this,
                (r, e) => r.OnMessageAcknowledged(e.Event));
            WeakReferenceMessenger.Default.Register<BackgroundNotificationService, MessageCreateEventArgs>(this,
                (r, e) => r.OnMessageCreated(e.Event));
        }

        private Task OnMessageCreated(MessageCreateEventArgs e)
        {
            try
            {
                var message = e.Message;
                var isToast = NotificationUtils.WillShowToast(DiscordManager.Discord, message);
                if (isToast)
                    ScheduleBadgeUpdate();

                _tileQueue.Enqueue((message, isToast));
                StartTilePump();
            }
            catch (Exception ex)
            {
                Logger.LogError(ex);
            }

            return Task.CompletedTask;
        }

        private readonly ConcurrentQueue<(DiscordMessage Message, bool IsToast)> _tileQueue
            = new ConcurrentQueue<(DiscordMessage Message, bool IsToast)>();
        private int _tilePumpRunning;

        private void StartTilePump()
        {
            if (Interlocked.Exchange(ref _tilePumpRunning, 1) != 0)
                return;

            _ = Task.Run(DrainTileQueueAsync);
        }

        private async Task DrainTileQueueAsync()
        {
            try
            {
                while (true)
                {
                    await Task.Delay(350).ConfigureAwait(false);

                    Dictionary<ulong, (DiscordMessage Message, bool IsToast)> latest = null;
                    while (_tileQueue.TryDequeue(out var item))
                    {
                        latest ??= new Dictionary<ulong, (DiscordMessage, bool)>();
                        var cid = item.Message.ChannelId;
                        if (latest.TryGetValue(cid, out var prev))
                            latest[cid] = (item.Message, prev.IsToast || item.IsToast);
                        else
                            latest[cid] = item;
                    }

                    if (latest != null)
                    {
                        foreach (var entry in latest.Values)
                        {
                            try
                            {
                                if (entry.IsToast && _tileManager != null)
                                    await _tileManager.HandleMessageAsync(entry.Message).ConfigureAwait(false);
                                if (_secondaryTileManager != null)
                                    await _secondaryTileManager.HandleMessageAsync(DiscordManager.Discord, entry.Message).ConfigureAwait(false);
                            }
                            catch (Exception ex)
                            {
                                Logger.LogError(ex);
                            }
                        }
                    }

                    Interlocked.Exchange(ref _tilePumpRunning, 0);
                    if (_tileQueue.IsEmpty || Interlocked.Exchange(ref _tilePumpRunning, 1) != 0)
                        break;
                }
            }
            catch (Exception ex)
            {
                Logger.LogError(ex);
                Interlocked.Exchange(ref _tilePumpRunning, 0);
            }
        }

        // MESSAGE_ACK used to wait for the badge recount (~0.4 s each time a channel was read): the badge is now
        // recounted in the background, several acks / messages in a row coalesced into one pass, and tiles too
        private Task OnMessageAcknowledged(MessageAcknowledgeEventArgs e)
        {
            ScheduleBadgeUpdate();
            var channel = e.Channel;
            _ = Task.Run(async () =>
            {
                try
                {
                    await _tileManager.HandleAcknowledgeAsync(channel);
                    await _secondaryTileManager.HandleAcknowledgeAsync(channel);
                }
                catch (Exception ex)
                {
                    Logger.LogError(ex);
                }
            });
            return Task.CompletedTask;
        }

        private int _badgeUpdatePending;
        private int _badgeUpdatesLogged;

        private void ScheduleBadgeUpdate()
        {
            if (System.Threading.Interlocked.Exchange(ref _badgeUpdatePending, 1) == 1)
                return;

            _ = Task.Run(async () =>
            {
                await Task.Delay(800);
                System.Threading.Interlocked.Exchange(ref _badgeUpdatePending, 0);
                try
                {
                    var watch = System.Diagnostics.Stopwatch.StartNew();
                    _badgeManager?.Update();
                    if (_badgeUpdatesLogged < 3 || watch.ElapsedMilliseconds > 100)
                    {
                        _badgeUpdatesLogged++;
                        VoiceDiagnostics.Log($"Значок приложения: пересчёт непрочитанного {watch.ElapsedMilliseconds} мс");
                    }
                }
                catch (Exception ex)
                {
                    Logger.LogError(ex);
                }
            });
        }
    }
}
