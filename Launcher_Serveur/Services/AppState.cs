using System;
using System.Collections.Generic;
using System.Linq;

namespace Launcher_Serveur.Services
{
    public enum View { Home, Server, Settings, NewServer, Share, Friends, Users, Extensions }

    /// <summary>État de l'interface : serveurs de ce PC + launchers d'amis connectés, page affichée, sélection.</summary>
    public class AppState
    {
        private readonly List<IServerHost> hosts = new List<IServerHost>();

        public LocalServerHost Local { get; private set; }
        public View View { get; private set; } = View.Home;
        public IServerHost SelectedHost { get; private set; }
        public string SelectedServer { get; private set; }
        public bool SidebarOpen { get; private set; }
        /// <summary>Onglet ouvert dans les Paramètres (gardé quand on revient sur la page).</summary>
        public string SettingsTab { get; set; } = "general";

        public event Action Changed;

        public AppState(LocalServerHost local)
        {
            Local = local;
            hosts.Add(local);
        }

        private AppState() { }

        /// <summary>Interface web : aucun accès direct au PC ; une seule source de serveurs (filtrée selon les droits) après connexion.</summary>
        public static AppState ForWeb()
        {
            return new AppState { IsWeb = true };
        }

        /// <summary>Interface web : la personne vient de se connecter (ou null à la déconnexion).</summary>
        public void SetWebHost(IServerHost host)
        {
            lock (hosts) hosts.Clear();
            if (host != null) lock (hosts) hosts.Add(host);
            SelectedHost = null;
            SelectedServer = null;
            View = View.Home;
            Raise();
        }

        /// <summary>Affiché dans un navigateur (interface web) plutôt que dans la fenêtre du launcher.</summary>
        public bool IsWeb { get; private set; }

        /// <summary>Version sans écran (Linux) : le propriétaire, connecté depuis un navigateur, a l'interface complète.</summary>
        public bool IsWebOwner { get; private set; }

        /// <summary>Version sans écran : bascule sur l'interface complète (serveurs de ce PC, Paramètres…).</summary>
        public void UseLocal(LocalServerHost local)
        {
            Local = local;
            IsWeb = false;
            IsWebOwner = true;
            lock (hosts) { hosts.Clear(); hosts.Add(local); }
            SelectedHost = null;
            SelectedServer = null;
            View = View.Home;
            Raise();
        }

        /// <summary>Le propriétaire (navigateur) demande à se déconnecter.</summary>
        public event Action LogoutRequested;
        public void RequestLogout() { LogoutRequested?.Invoke(); }

        public IReadOnlyList<IServerHost> Hosts { get { lock (hosts) return hosts.ToList(); } }

        public void AddHost(IServerHost host)
        {
            lock (hosts) hosts.Add(host);
            Raise();
        }

        public void RemoveHost(IServerHost host)
        {
            lock (hosts) hosts.Remove(host);
            if (SelectedHost == host) { SelectedHost = null; SelectedServer = null; View = View.Home; }
            var d = host as IDisposable;
            if (d != null) d.Dispose();
            Raise();
        }

        public RemoteServerHost FindRemote(string connectionId)
        {
            return Hosts.OfType<RemoteServerHost>().FirstOrDefault(h => h.Id == connectionId);
        }

        public void SelectServer(IServerHost host, string server)
        {
            SelectedHost = host;
            SelectedServer = server;
            View = View.Server;
            SidebarOpen = false;
            Raise();
        }

        public void Show(View view, IServerHost host = null)
        {
            View = view;
            if (view != View.Server) SelectedServer = null;
            SelectedHost = host ?? (view == View.Users ? SelectedHost : null);
            SidebarOpen = false;
            Raise();
        }

        private readonly Dictionary<string, string> pageTabs = new Dictionary<string, string>();

        /// <summary>Onglet ouvert d'une page à onglets (gardé quand on revient sur la page).</summary>
        public string TabOf(string page, string fallback)
        {
            lock (pageTabs) return pageTabs.TryGetValue(page, out var t) ? t : fallback;
        }

        public void SetTab(string page, string tab)
        {
            lock (pageTabs) pageTabs[page] = tab;
            Raise();
        }

        /// <summary>Ouvre une page à onglets sur un onglet précis.</summary>
        public void ShowTab(View view, string tab)
        {
            lock (pageTabs) pageTabs[view.ToString()] = tab;
            Show(view);
        }

        /// <summary>Ouvre les Paramètres sur un onglet précis (general, folders, java, mods, alerts, discord, network, updates).</summary>
        public void ShowSettings(string tab)
        {
            SettingsTab = tab;
            Show(View.Settings);
        }

        public void ToggleSidebar(bool? open = null)
        {
            SidebarOpen = open ?? !SidebarOpen;
            Raise();
        }

        public void Raise()
        {
            var h = Changed;
            if (h != null) h();
        }
    }
}
