using System;

namespace Launcher_Serveur.Services
{
    /// <summary>Une bulle à afficher près de l'horloge (si la fenêtre du launcher n'est pas sous les yeux).</summary>
    public class PopupVm
    {
        public string Title { get; set; }
        public string Message { get; set; }
        /// <summary>« info », « warning » ou « error ».</summary>
        public string Level { get; set; }
    }

    /// <summary>
    /// Notifications : Discord (webhook), et bulles Windows. Le moteur n'a pas de fenêtre : il annonce les bulles
    /// (événement Popup) et c'est la fenêtre du launcher, avec son icône près de l'horloge, qui les affiche.
    /// </summary>
    public class NotificationService
    {
        private readonly AppSettings app;

        /// <summary>Une bulle est à afficher.</summary>
        public event Action<PopupVm> Popup;

        public NotificationService(AppSettings app, LocalServerHost local)
        {
            this.app = app;
            local.Notification += OnNotification;
            local.Alert += OnAlert;
        }

        private void OnAlert(AlertVm a)
        {
            SafeEvents.Raise(Popup, new PopupVm
            {
                Title = a.Title + (a.Server != null ? " — " + a.Server : ""),
                Message = a.Message,
                Level = a.Level == "critical" ? "error" : "warning",
            });
            if (app.DiscordOnAlerts && !string.IsNullOrWhiteSpace(app.DiscordWebhook) && a.Kind != "crash")
            {
                var ignored = Network.SendDiscordAsync(app.DiscordWebhook,
                    (a.Level == "critical" ? "⛔ **" : "⚠️ **") + a.Title + "**" + (a.Server != null ? " — " + a.Server : "") + "\n" + a.Message);
            }
        }

        /// <summary>Bulle pour une autre machine (alerte d'un launcher connecté, connexion perdue ou retrouvée).</summary>
        public void ShowPopup(string title, string message, string level)
        {
            SafeEvents.Raise(Popup, new PopupVm { Title = Tr.T(title), Message = Tr.T(message), Level = level });
        }

        private void OnNotification(ServerInstance s, NotifyKind kind, string message)
        {
            message = Tr.T(message);
            if (kind == NotifyKind.Crashed || kind == NotifyKind.PlayerJoined || kind == NotifyKind.Started)
                SafeEvents.Raise(Popup, new PopupVm { Title = s.Name, Message = message, Level = kind == NotifyKind.Crashed ? "error" : "info" });

            if (string.IsNullOrWhiteSpace(app.DiscordWebhook)) return;
            bool send;
            string emoji;
            switch (kind)
            {
                case NotifyKind.Started: send = app.DiscordOnStart; emoji = "🟢"; break;
                case NotifyKind.Stopped: send = app.DiscordOnStop; emoji = "🔴"; break;
                case NotifyKind.Crashed: send = app.DiscordOnCrash; emoji = "💥"; break;
                case NotifyKind.PlayerJoined: send = app.DiscordOnPlayers; emoji = "➡️"; break;
                case NotifyKind.PlayerLeft: send = app.DiscordOnPlayers; emoji = "⬅️"; break;
                default: send = false; emoji = ""; break;
            }
            if (send) { var ignored = Network.SendDiscordAsync(app.DiscordWebhook, emoji + " " + message); }
        }
    }
}
