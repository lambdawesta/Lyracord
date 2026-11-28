using System;
using System.Linq;
using System.Security;
using System.Threading.Tasks;
using Unicord.Universal.Models.Voice;
using Windows.ApplicationModel.Background;
using Windows.ApplicationModel.Core;
using Windows.Data.Xml.Dom;
using Windows.UI.Core;
using Windows.UI.Notifications;
using static Unicord.Constants;

namespace Unicord.Universal.Services
{
    /// <summary>
    /// Call controls in the Action Center while connected to voice: one silent notification with "microphone",
    /// "sound" and "leave" buttons, reachable on top of any app with a swipe from the top. The buttons are handled
    /// in-process through the toast background trigger (App.OnBackgroundActivated), so Lyracord stays in the
    /// background. Windows 10 Mobile has no always-on-top windows; this is the closest thing to a floating widget.
    /// </summary>
    internal static class CallControlsToast
    {
        private const string Tag = "callctl";
        private const string Group = "voice";
        private const string ArgName = "callctl";

        private static readonly object _lock = new object();
        private static bool _taskChecked;

        /// <summary>Shows or refreshes the notification for the current state of the call.</summary>
        public static void Show(VoiceConnectionModel connection, string channelTitle)
        {
            if (connection == null)
                return;

            try
            {
                var muted = connection.Muted;
                var deafened = connection.Deafened;

                var title = Loc.F("CallToast_Title", channelTitle ?? string.Empty);
                var state = Loc.F("CallToast_State",
                    Loc.T(muted ? "CallToast_Off" : "CallToast_On"),
                    Loc.T(deafened ? "CallToast_Off" : "CallToast_On"));

                var xml =
                    "<toast launch=\"\">" +
                    "<visual><binding template=\"ToastGeneric\">" +
                    $"<text>{SecurityElement.Escape(title)}</text>" +
                    $"<text>{SecurityElement.Escape(state)}</text>" +
                    "</binding></visual>" +
                    "<actions>" +
                    Button(Loc.T(muted ? "CallToast_MicOn" : "CallToast_MicOff"), "mute") +
                    Button(Loc.T(deafened ? "CallToast_SoundOn" : "CallToast_SoundOff"), "deafen") +
                    Button(Loc.T("CallToast_Leave"), "leave") +
                    "</actions>" +
                    "<audio silent=\"true\"/>" +
                    "</toast>";

                var doc = new XmlDocument();
                doc.LoadXml(xml);

                // straight to the Action Center: no banner on every button press
                var toast = new ToastNotification(doc) { Tag = Tag, Group = Group, SuppressPopup = true };
                ToastNotificationManager.CreateToastNotifier().Show(toast);
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log("Уведомление звонка", ex);
            }
        }

        public static void Remove()
        {
            try { ToastNotificationManager.History.Remove(Tag, Group); }
            catch (Exception) { }
        }

        private static string Button(string text, string action)
            => $"<action content=\"{SecurityElement.Escape(text)}\" arguments=\"-{ArgName}={action}\" activationType=\"background\"/>";

        /// <summary>
        /// The buttons need the in-process toast trigger. It is registered with the full-trust notifications
        /// setup, which can be turned off in settings, so check it here as well.
        /// </summary>
        public static async Task EnsureActivationTaskAsync()
        {
            lock (_lock)
            {
                if (_taskChecked)
                    return;
                _taskChecked = true;
            }

            try
            {
                if (BackgroundTaskRegistration.AllTasks.Values.Any(t => t.Name == TOAST_BACKGROUND_TASK_NAME))
                    return;

                var status = await BackgroundExecutionManager.RequestAccessAsync();
                if (status == BackgroundAccessStatus.Denied
                    || status == BackgroundAccessStatus.DeniedBySystemPolicy
                    || status == BackgroundAccessStatus.DeniedByUser)
                {
                    VoiceDiagnostics.Log($"Уведомление звонка: фоновые задачи запрещены ({status}), кнопки не сработают");
                    return;
                }

                var builder = new BackgroundTaskBuilder { Name = TOAST_BACKGROUND_TASK_NAME };
                builder.SetTrigger(new ToastNotificationActionTrigger());
                builder.Register();
                VoiceDiagnostics.Log("Уведомление звонка: обработчик кнопок зарегистрирован");
            }
            catch (Exception ex)
            {
                lock (_lock) _taskChecked = false;
                VoiceDiagnostics.Log("Уведомление звонка: регистрация обработчика", ex);
            }
        }

        /// <summary>Handles a button press; false when the argument is not one of ours.</summary>
        public static async Task<bool> TryHandleAsync(string action)
        {
            if (string.IsNullOrEmpty(action))
                return false;

            var connection = VoiceConnectionModel.ActiveInAppConnection;
            if (connection == null)
            {
                // the call is over (or the process was restarted): the notification is stale
                Remove();
                return true;
            }

            VoiceDiagnostics.Log("Уведомление звонка: кнопка " + action);
            await CoreApplication.MainView.Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
            {
                try
                {
                    switch (action)
                    {
                        case "mute":
                            connection.Muted = !connection.Muted;
                            break;
                        case "deafen":
                            connection.Deafened = !connection.Deafened;
                            break;
                        case "leave":
                            _ = connection.DisconnectAsync();
                            break;
                    }
                }
                catch (Exception ex)
                {
                    VoiceDiagnostics.Log("Уведомление звонка: кнопка", ex);
                }
            });

            return true;
        }

        internal const string ArgumentName = ArgName;
    }
}
