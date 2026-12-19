using System;
using System.Collections.Generic;
using Windows.Data.Xml.Dom;
using Windows.UI.Notifications;
using Gelatinarm.Shared.Base;
using Gelatinarm.Shared.Errors;
using Microsoft.Extensions.Logging;

namespace Gelatinarm.Shared.Ui
{
    /// <summary>
    ///     The console's own notifications. On Xbox a toast shows a few lines of text and is kept
    ///     in the notification centre, so each one expires and the app clears its own on closing.
    /// </summary>
    public interface IToastService
    {
        void Show(string title, string message);

        /// <summary>
        ///     Removes this app's toasts from the notification centre: selecting a stale one would
        ///     only open the app
        /// </summary>
        void ClearAll();
    }

    public class ToastService : BaseService, IToastService
    {
        // The toasts not yet expired. Clearing the history alone left them in the console's
        // notification centre, so each one is also withdrawn through the notifier that showed it.
        private readonly List<ToastNotification> _shown = new List<ToastNotification>();
        private readonly object _shownLock = new object();

        public ToastService(ILogger<ToastService> logger) : base(logger)
        {
        }

        public void Show(string title, string message)
        {
            if (string.IsNullOrEmpty(message))
            {
                return;
            }

            try
            {
                var now = DateTimeOffset.Now;
                var toast = new ToastNotification(BuildContent(title, message))
                {
                    ExpirationTime = now.AddSeconds(UiConstants.ToastExpirySeconds)
                };

                lock (_shownLock)
                {
                    _shown.RemoveAll(shown => shown.ExpirationTime <= now);
                    _shown.Add(toast);
                }

                ToastNotificationManager.CreateToastNotifier().Show(toast);
            }
            catch (Exception ex)
            {
                // Notifications turned off for the app, or the platform refused it: nothing to show
                ErrorHandler.HandleError(ex, CreateErrorContext("ShowToast", ErrorCategory.System, ErrorSeverity.Warning));
            }
        }

        public void ClearAll()
        {
            List<ToastNotification> shown;
            lock (_shownLock)
            {
                shown = new List<ToastNotification>(_shown);
                _shown.Clear();
            }

            try
            {
                var notifier = ToastNotificationManager.CreateToastNotifier();
                foreach (var toast in shown)
                {
                    notifier.Hide(toast);
                }

                ToastNotificationManager.History.Clear();
            }
            catch (Exception ex)
            {
                ErrorHandler.HandleError(ex, CreateErrorContext("ClearToasts", ErrorCategory.System, ErrorSeverity.Warning));
            }
        }

        // Built node by node, so text from the server (a user or group name) is never read as markup
        private static XmlDocument BuildContent(string title, string message)
        {
            var document = new XmlDocument();
            var toast = document.CreateElement("toast");
            var visual = document.CreateElement("visual");
            var binding = document.CreateElement("binding");
            binding.SetAttribute("template", "ToastGeneric");

            foreach (var line in new[] { title, message })
            {
                if (string.IsNullOrEmpty(line))
                {
                    continue;
                }

                var text = document.CreateElement("text");
                text.AppendChild(document.CreateTextNode(line));
                binding.AppendChild(text);
            }

            visual.AppendChild(binding);
            toast.AppendChild(visual);
            document.AppendChild(toast);
            return document;
        }
    }
}
