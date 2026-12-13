using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading.Tasks;

namespace Launcher_Serveur.Sdk
{
    /// <summary>Version du SDK. Une extension indique dans son manifeste la version pour laquelle elle est faite.</summary>
    public static class SdkInfo
    {
        /// <summary>Version actuelle de l'API. Elle n'augmente que si quelque chose est retiré ou change de sens.</summary>
        /// <summary>
        /// 2 : extensions isolées (chacune dans son propre processus), interface décrite par des vues (View).
        /// Le launcher accepte encore les extensions de l'API 1 (chargées dans le launcher, non isolées).
        /// </summary>
        public const int ApiVersion = 2;
    }

    /// <summary>
    /// Permissions qu'une extension isolée demande dans son extension.json (« permissions »).
    /// L'utilisateur les voit avant l'installation ; le launcher refuse ce qui n'a pas été demandé.
    /// </summary>
    public static class Permissions
    {
        /// <summary>Lire la console des serveurs et leur envoyer des commandes.</summary>
        public const string Console = "console";
        /// <summary>Intervenir au lancement des serveurs (événement BeforeStart, variables d'environnement).</summary>
        public const string Launch = "launch";
        /// <summary>Installer, mettre à jour, activer ou désactiver des mods et plugins.</summary>
        public const string Addons = "addons";
        /// <summary>Redémarrer les serveurs.</summary>
        public const string Control = "control";

        public static readonly string[] All = { Console, Launch, Addons, Control };
    }

    /// <summary>
    /// Point d'entrée d'une extension : une classe publique avec un constructeur sans paramètre.
    /// Start est appelé une fois, au chargement du launcher (ou juste après l'installation).
    /// </summary>
    public interface IExtension
    {
        void Start(IExtensionHost host);
    }

    /// <summary>Ce que le launcher met à disposition d'une extension.</summary>
    public interface IExtensionHost
    {
        /// <summary>Identifiant de l'extension (celui du manifeste).</summary>
        string ExtensionId { get; }
        /// <summary>Dossier où l'extension peut garder ses propres fichiers (réglages, cache…).</summary>
        string DataFolder { get; }
        /// <summary>Version du launcher, ex : « 2.0.0 ».</summary>
        string LauncherVersion { get; }
        /// <summary>Version sans écran (lsrv) : l'interface est dans un navigateur.</summary>
        bool IsHeadless { get; }
        /// <summary>« windows » ou « linux ».</summary>
        string Platform { get; }

        /// <summary>Client HTTP partagé du launcher (proxy, délais déjà réglés).</summary>
        HttpClient Http { get; }

        /// <summary>Serveurs de cette machine.</summary>
        IReadOnlyList<IServerContext> Servers { get; }
        /// <summary>Serveur par son nom (null s'il n'existe pas).</summary>
        IServerContext GetServer(string name);

        /// <summary>Juste avant le lancement d'un serveur (après « Démarrer »). Une erreur ici est affichée, le serveur démarre quand même.</summary>
        event Func<IServerContext, Task> BeforeStart;
        /// <summary>Chaque ligne de console (appelé souvent : rester très rapide).</summary>
        event Action<IServerContext, ConsoleLineInfo> Line;
        /// <summary>Le serveur vient de s'arrêter (normalement ou en plantant).</summary>
        event Action<IServerContext, StopInfo> Stopped;

        /// <summary>Alerte dans la cloche du launcher (et sur Discord si le bot est actif). level : « info », « warning », « error ».</summary>
        void Alert(IServerContext server, string key, string level, string title, string message);

        /// <summary>Ajouter de l'interface : panneaux, onglets, cartes.</summary>
        IUiRegistry Ui { get; }
        /// <summary>Ajouter des commandes au terminal (lsrv).</summary>
        ICommandRegistry Commands { get; }

        /// <summary>Ce port est-il utilisé sur cette machine (TCP ou UDP) ?</summary>
        bool IsPortInUse(int port);
        /// <summary>Adresses pour joindre cette machine : réseau local, VPN, internet (libellé, adresse).</summary>
        Task<IReadOnlyList<KeyValuePair<string, string>>> GetAddressesAsync();

        /// <summary>Message dans le journal du launcher (pour le débogage).</summary>
        void Log(string message);
    }

    /// <summary>Une ligne de console.</summary>
    public class ConsoleLineInfo
    {
        public string Text { get; set; }
        /// <summary>« output », « error », « info » (messages du launcher), « warning », « command ».</summary>
        public string Kind { get; set; }
    }

    /// <summary>Comment le serveur s'est arrêté.</summary>
    public class StopInfo
    {
        public int ExitCode { get; set; }
        /// <summary>Arrêt inattendu (pas demandé par quelqu'un).</summary>
        public bool Crashed { get; set; }
    }

    /// <summary>Un serveur, vu par une extension.</summary>
    public interface IServerContext
    {
        string Name { get; }
        /// <summary>Dossier du serveur.</summary>
        string Folder { get; }
        /// <summary>Identifiant du jeu (ex : « minecraft-paper », « valheim »).</summary>
        string GameId { get; }
        /// <summary>Nom du jeu affiché (ex : « Minecraft Java »).</summary>
        string GameName { get; }
        bool IsMinecraftJava { get; }
        /// <summary>Le processus du serveur tourne.</summary>
        bool IsRunning { get; }
        /// <summary>Port principal du serveur (null si inconnu).</summary>
        int? Port { get; }

        /// <summary>Plugins / mods de ce serveur (Minecraft Java).</summary>
        IAddonManager Addons { get; }

        /// <summary>Variables d'environnement données au serveur à son prochain lancement (à remplir dans BeforeStart).</summary>
        IDictionary<string, string> LaunchEnvironment { get; }

        /// <summary>Envoie une commande dans la console du serveur.</summary>
        Task SendCommandAsync(string command);
        /// <summary>Écrit une ligne « [Launcher] » dans la console du serveur.</summary>
        void Info(string message);
        void Warn(string message);
        /// <summary>Dernières lignes de la console.</summary>
        IReadOnlyList<ConsoleLineInfo> RecentLines(int count);
        Task RestartAsync();

        /// <summary>Données de l'extension pour ce serveur (gardées avec les réglages du serveur). null si rien d'enregistré.</summary>
        T GetData<T>() where T : class;
        void SetData<T>(T data) where T : class;
    }

    /// <summary>Plugins et mods d'un serveur Minecraft Java (Modrinth, avec les dépendances).</summary>
    public interface IAddonManager
    {
        /// <summary>Ce serveur peut recevoir des plugins ou des mods.</summary>
        bool Supported { get; }
        /// <summary>Pourquoi ce n'est pas possible (si Supported est faux).</summary>
        string Reason { get; }
        /// <summary>« Paper », « Purpur », « Spigot », « Fabric », « NeoForge », « Forge », « Vanilla »…</summary>
        string Loader { get; }
        /// <summary>Version de Minecraft (ex : « 1.21.4 »).</summary>
        string GameVersion { get; }
        /// <summary>« plugins » ou « mods ».</summary>
        string FolderName { get; }
        /// <summary>Chemin complet du dossier des plugins / mods.</summary>
        string FolderPath { get; }

        /// <summary>Installe un projet Modrinth (slug ou id) dans la bonne version, avec ses dépendances.</summary>
        Task InstallFromModrinthAsync(string projectSlug, Action<string> log);
        /// <summary>Met à jour les fichiers dont le nom commence par ce préfixe, s'il y a une mise à jour. Retourne le nombre mis à jour.</summary>
        Task<int> UpdateAsync(string fileNamePrefix, Action<string> log);
        /// <summary>Active ou désactive un fichier (.jar ↔ .jar.disabled).</summary>
        void SetEnabled(string fileName, bool enabled);
        /// <summary>Fichiers installés (activés et désactivés).</summary>
        IReadOnlyList<string> Files { get; }
    }

    /// <summary>Endroits de l'interface où une extension peut ajouter un composant Razor.</summary>
    public enum UiSlot
    {
        /// <summary>Fenêtre « 🔗 Adresse » d'un serveur. Paramètre : ServerName.</summary>
        ServerAddress,
        /// <summary>En haut de la page d'un serveur, au-dessus des onglets (bandeau). Paramètre : ServerName.</summary>
        ServerTop,
        /// <summary>Onglet en plus sur la page d'un serveur. Paramètre : ServerName.</summary>
        ServerTab,
        /// <summary>Carte dans les Paramètres du launcher.</summary>
        Settings,
    }

    public interface IUiRegistry
    {
        /// <summary>
        /// Ajoute un composant Razor (classe dérivée de ComponentBase) à un endroit de l'interface.
        /// Les composants des pages serveur reçoivent le paramètre « ServerName ».
        /// </summary>
        /// <param name="title">Titre de l'onglet (ServerTab), sinon ignoré.</param>
        /// <param name="when">Pour les pages serveur : afficher seulement pour ces serveurs (null = tous).</param>
        void Add(UiSlot slot, Type component, string title = null, Func<IServerContext, bool> when = null);

        /// <summary>
        /// API 2 : ajoute une vue (interface décrite, affichée par le launcher). Pour un onglet (ServerTab), title est son nom.
        /// La vue est recalculée à chaque affichage, et après chaque action. Une vue vide n'affiche rien.
        /// </summary>
        void AddView(UiSlot slot, string title, Func<ViewContext, Task<View>> render, ViewFilter filter = null);

        /// <summary>API 2 : comme AddView, pour une vue calculée sans attente.</summary>
        void AddView(UiSlot slot, string title, Func<ViewContext, View> render, ViewFilter filter = null)
        {
            AddView(slot, title, ctx => Task.FromResult(render(ctx)), filter);
        }

        /// <summary>API 2 : redessine les vues affichées (d'un serveur, ou toutes si serverName est null). Ex : après un plantage.</summary>
        void Refresh(string serverName = null);
    }

    /// <summary>Services à injecter dans les composants Razor des extensions (@inject Launcher_Serveur.Sdk.IExtensionUi Ui).</summary>
    public interface IExtensionUi
    {
        void Success(string message);
        void Error(string message);
        Task<bool> ConfirmAsync(string title, string message, string okLabel);
        Task AlertAsync(string title, string message);
        /// <summary>Copie dans le presse-papiers (retourne faux si impossible).</summary>
        bool Copy(string text);
        /// <summary>Ouvre un lien (navigateur par défaut, ou nouvel onglet dans l'interface web).</summary>
        void OpenUrl(string url);
        /// <summary>Le launcher Windows (vrai bureau) plutôt qu'un navigateur.</summary>
        bool IsDesktop { get; }
        /// <summary>Hôte de l'extension (même objet que dans Start), pour retrouver un serveur.</summary>
        IExtensionHost HostFor(string extensionId);
    }

    /// <summary>Commandes du terminal (lsrv) ajoutées par les extensions.</summary>
    public interface ICommandRegistry
    {
        /// <param name="name">Nom de la commande, en anglais et court (ex : « bedrock »).</param>
        /// <param name="usage">Une ligne d'aide, ex : « bedrock &lt;serveur&gt; [on|off] ».</param>
        void Add(string name, string usage, string description, Func<ICommandContext, Task<int>> run);
    }

    public interface ICommandContext
    {
        IReadOnlyList<string> Args { get; }
        void Info(string text);
        void Ok(string text);
        void Warn(string text);
        /// <summary>Affiche une erreur et retourne 1 (à renvoyer comme code de sortie).</summary>
        int Fail(string text);
        /// <summary>Serveur par son nom (raccourci accepté) ; null avec une erreur déjà affichée sinon.</summary>
        IServerContext FindServer(string name);
    }
}
