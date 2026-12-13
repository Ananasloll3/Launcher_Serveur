using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Launcher_Serveur.Core.Extensions.Isolation;
using Launcher_Serveur.Core.Platform;
using Launcher_Serveur.Core.Servers;
using Launcher_Serveur.Core.Storage;
using Launcher_Serveur.Sdk;

namespace Launcher_Serveur.Core.Extensions
{
    /// <summary>Fichier extension.json à la racine d'un .lsx.</summary>
    public class ExtensionManifest
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public string Description { get; set; }
        public string Version { get; set; }
        public string Author { get; set; }
        /// <summary>Version du SDK visée (SdkInfo.ApiVersion).</summary>
        public int Api { get; set; } = 1;
        /// <summary>« code » (une .dll) ou « theme » (un fichier CSS).</summary>
        public string Type { get; set; } = "code";
        /// <summary>Code : nom de la .dll. Thème : nom du fichier CSS (theme.css par défaut).</summary>
        public string Entry { get; set; }
        /// <summary>Emoji ou petite image.</summary>
        public string Icon { get; set; }
        public string Homepage { get; set; }
        /// <summary>Jeux concernés, pour l'affichage (ex : « Minecraft Java »).</summary>
        public List<string> Games { get; set; } = new List<string>();
        /// <summary>API 2 : ce que l'extension a le droit de faire avec les serveurs (voir Sdk.Permissions).</summary>
        public List<string> Permissions { get; set; } = new List<string>();

        /// <summary>Tourne dans son propre processus (API 2 et plus).</summary>
        public bool IsIsolated { get { return !IsTheme && Api >= 2; } }

        public bool IsTheme { get { return string.Equals(Type, "theme", StringComparison.OrdinalIgnoreCase); } }

        public static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true,
            WriteIndented = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        };

        /// <summary>Vérifie le manifeste. Retourne un message d'erreur, ou null.</summary>
        public string Validate()
        {
            if (string.IsNullOrWhiteSpace(Id) || !System.Text.RegularExpressions.Regex.IsMatch(Id, "^[a-z0-9][a-z0-9-]{1,48}$"))
                return "identifiant invalide (lettres minuscules, chiffres et tirets)";
            if (string.IsNullOrWhiteSpace(Name)) return "nom manquant";
            if (ParseVersion(Version) == null) return "version invalide (ex : 1.0.0)";
            if (Api < 1) return "version du SDK invalide";
            if (!IsTheme && string.IsNullOrWhiteSpace(Entry)) return "fichier .dll (entry) manquant";
            if (Entry != null && (Entry.Contains("..") || Path.IsPathRooted(Entry))) return "chemin d'entrée invalide";
            foreach (string p in Permissions ?? new List<string>())
                if (!Sdk.Permissions.All.Contains(p, StringComparer.OrdinalIgnoreCase)) return "permission inconnue : « " + p + " »";
            return null;
        }

        public static System.Version ParseVersion(string v)
        {
            if (string.IsNullOrWhiteSpace(v)) return null;
            string core = v.Trim().TrimStart('v', 'V').Split('-', '+')[0];
            if (core.Count(c => c == '.') == 0) core += ".0";
            System.Version result;
            return System.Version.TryParse(core, out result) ? result : null;
        }
    }

    /// <summary>D'où vient une extension installée (affiché à l'utilisateur).</summary>
    public class ExtensionOrigin
    {
        /// <summary>« catalog », « github » ou « file ».</summary>
        public string Source { get; set; }
        public string Url { get; set; }
        /// <summary>Empreinte vérifiée avec celle du catalogue officiel.</summary>
        public bool Verified { get; set; }
        public DateTime InstalledAt { get; set; }
    }

    /// <summary>Une extension installée, chargée ou non.</summary>
    public class InstalledExtension
    {
        public ExtensionManifest Manifest { get; set; }
        public ExtensionOrigin Origin { get; set; }
        public string Folder { get; set; }
        public bool Enabled { get; set; }
        /// <summary>Le code tourne en ce moment.</summary>
        public bool Loaded { get; set; }
        /// <summary>Erreur au chargement (à montrer).</summary>
        public string Error { get; set; }
        /// <summary>Une nouvelle version attend le redémarrage.</summary>
        public string PendingVersion { get; set; }
        /// <summary>Suppression demandée : faite au redémarrage.</summary>
        public bool PendingRemoval { get; set; }
        /// <summary>Activée/désactivée depuis le démarrage : effet au redémarrage.</summary>
        public bool RestartNeeded { get; set; }
        /// <summary>Le processus de l'extension (API 2), sinon null.</summary>
        public IsolatedExtension Isolated { get; set; }
    }

    /// <summary>Ajout d'interface par une extension.</summary>
    public class UiContribution
    {
        public string ExtensionId { get; set; }
        public UiSlot Slot { get; set; }
        public Type Component { get; set; }
        public string Title { get; set; }
        public Func<IServerContext, bool> When { get; set; }
        /// <summary>API 2 : vue décrite par une extension isolée (sinon : composant Razor).</summary>
        public IsolatedExtension Isolated { get; set; }
        public string ViewKey { get; set; }

        public bool IsView { get { return Isolated != null; } }
    }

    /// <summary>Commande du terminal ajoutée par une extension.</summary>
    public class ExtensionCommand
    {
        public string ExtensionId { get; set; }
        public string Name { get; set; }
        public string Usage { get; set; }
        public string Description { get; set; }
        public Func<ICommandContext, Task<int>> Run { get; set; }
    }

    /// <summary>
    /// Extensions du launcher : installation (.lsx = zip avec extension.json), chargement isolé, mises à jour,
    /// et lien avec les serveurs (événements, interface, commandes). Une extension « code » tourne avec les mêmes
    /// droits que le launcher : seules les extensions vérifiées du catalogue sont marquées comme sûres.
    /// </summary>
    public class ExtensionManager
    {
        public const string PackageExtension = ".lsx";

        private readonly AppSettings app;
        private readonly ServerManager manager;
        private readonly List<InstalledExtension> installed = new List<InstalledExtension>();
        private readonly ConcurrentDictionary<string, ExtensionHost> hosts = new ConcurrentDictionary<string, ExtensionHost>();
        private readonly List<UiContribution> ui = new List<UiContribution>();
        private readonly List<ExtensionCommand> commands = new List<ExtensionCommand>();

        public AlertMonitor Alerts { get; set; }
        public bool Headless { get; }
        public event Action Changed;
        /// <summary>Une extension demande de redessiner ses vues (nom du serveur, ou null pour toutes).</summary>
        public event Action<string> RefreshRequested;

        public static string Folder { get { return Path.Combine(AppSettings.AppDataFolder, "extensions"); } }
        private static string PendingFolder { get { return Path.Combine(Folder, ".pending"); } }
        private static string RemoveList { get { return Path.Combine(Folder, ".remove"); } }

        public ExtensionManager(AppSettings app, ServerManager manager, bool headless)
        {
            this.app = app;
            this.manager = manager;
            Headless = headless;
        }

        public ServerManager Servers { get { return manager; } }

        public IReadOnlyList<InstalledExtension> Installed { get { lock (installed) return installed.ToList(); } }
        public IReadOnlyList<UiContribution> Ui { get { lock (ui) return ui.ToList(); } }
        public IReadOnlyList<ExtensionCommand> Commands { get { lock (commands) return commands.ToList(); } }

        public InstalledExtension Find(string id)
        {
            lock (installed) return installed.FirstOrDefault(e => string.Equals(e.Manifest.Id, id, StringComparison.OrdinalIgnoreCase));
        }

        public ExtensionHost Host(string id)
        {
            ExtensionHost h;
            return id != null && hosts.TryGetValue(id, out h) ? h : null;
        }

        /// <summary>Un serveur vu par une extension (pour savoir si son interface le concerne).</summary>
        public IServerContext ContextFor(string extensionId, string serverName)
        {
            var fromHost = Host(extensionId)?.GetServer(serverName);
            if (fromHost != null) return fromHost;
            var s = manager.Servers.FirstOrDefault(x => string.Equals(x.Name, serverName, StringComparison.OrdinalIgnoreCase));
            return s == null ? null : new ServerContext(s, extensionId);
        }

        /// <summary>Un changement attend le redémarrage du launcher.</summary>
        public bool RestartNeeded
        {
            get { lock (installed) return installed.Any(e => e.PendingVersion != null || e.PendingRemoval || e.RestartNeeded); }
        }

        // ───────── Démarrage ─────────

        /// <summary>Applique les mises à jour / suppressions en attente, puis charge les extensions activées.</summary>
        public void LoadAll()
        {
            Directory.CreateDirectory(Folder);
            ApplyPending();
            ServerInstance.ExtensionsBeforeStart = BeforeStartAsync;
            ServerInstance.AnyLine += OnLine;
            ServerInstance.AnyExited += OnExited;

            foreach (string dir in Directory.GetDirectories(Folder).Where(d => !Path.GetFileName(d).StartsWith(".", StringComparison.Ordinal)).OrderBy(d => d))
            {
                var ext = ReadInstalled(dir);
                if (ext == null) continue;
                lock (installed) installed.Add(ext);
                if (ext.Enabled) Load(ext);
            }
            SafeEvents.Raise(Changed);
        }

        private InstalledExtension ReadInstalled(string dir)
        {
            try
            {
                var manifest = JsonSerializer.Deserialize<ExtensionManifest>(File.ReadAllText(Path.Combine(dir, "extension.json")), ExtensionManifest.JsonOptions);
                if (manifest == null || manifest.Validate() != null) return null;
                ExtensionOrigin origin = null;
                string originPath = Path.Combine(dir, ".origin.json");
                if (File.Exists(originPath)) origin = JsonSerializer.Deserialize<ExtensionOrigin>(File.ReadAllText(originPath), ExtensionManifest.JsonOptions);
                return new InstalledExtension
                {
                    Manifest = manifest,
                    Origin = origin ?? new ExtensionOrigin { Source = "file" },
                    Folder = dir,
                    Enabled = !app.DisabledExtensions.Contains(manifest.Id),
                };
            }
            catch { return null; }
        }

        private void ApplyPending()
        {
            try
            {
                if (File.Exists(RemoveList))
                {
                    foreach (string id in File.ReadAllLines(RemoveList).Select(l => l.Trim()).Where(l => l.Length > 0))
                    {
                        string dir = Path.Combine(Folder, id);
                        if (Directory.Exists(dir) && IsSafeId(id)) Directory.Delete(dir, true);
                    }
                    File.Delete(RemoveList);
                }
                if (Directory.Exists(PendingFolder))
                {
                    foreach (string lsx in Directory.GetFiles(PendingFolder, "*" + PackageExtension))
                    {
                        try
                        {
                            var origin = ReadPendingOrigin(lsx);
                            Extract(lsx, origin);
                        }
                        catch (Exception ex) { Console.Error.WriteLine("Extension " + Path.GetFileName(lsx) + " : " + ex.Message); }
                        try { File.Delete(lsx); File.Delete(lsx + ".origin.json"); } catch { }
                    }
                }
            }
            catch (Exception ex) { Console.Error.WriteLine("Extensions en attente : " + ex.Message); }
        }

        private static ExtensionOrigin ReadPendingOrigin(string lsx)
        {
            string p = lsx + ".origin.json";
            return File.Exists(p) ? JsonSerializer.Deserialize<ExtensionOrigin>(File.ReadAllText(p), ExtensionManifest.JsonOptions) : null;
        }

        private static bool IsSafeId(string id) { return System.Text.RegularExpressions.Regex.IsMatch(id ?? "", "^[a-z0-9][a-z0-9-]{1,48}$"); }

        // ───────── Chargement du code ─────────

        private void Load(InstalledExtension ext)
        {
            var m = ext.Manifest;
            if (m.Api > SdkInfo.ApiVersion)
            {
                ext.Error = "Faite pour une version plus récente du launcher. Mets le launcher à jour.";
                return;
            }
            if (m.IsTheme) { ext.Loaded = true; return; }
            if (m.IsIsolated)
            {
                // Dans son propre processus : démarre en arrière-plan, sans retarder le launcher
                var iso = new IsolatedExtension(this, ext);
                ext.Isolated = iso;
                ext.Loaded = true;
                ext.Error = null;
                _ = iso.StartAsync();
                return;
            }
            try
            {
                string entry = Path.Combine(ext.Folder, m.Entry);
                if (!File.Exists(entry)) throw new FileNotFoundException("Fichier " + m.Entry + " introuvable dans l'extension.");
                var context = new ExtensionLoadContext(m.Id, ext.Folder);
                var assembly = context.LoadFromAssemblyPath(entry);
                var types = assembly.GetTypes().Where(t => typeof(IExtension).IsAssignableFrom(t) && !t.IsAbstract && t.GetConstructor(Type.EmptyTypes) != null).ToList();
                if (types.Count == 0) throw new InvalidOperationException("Aucune classe IExtension dans " + m.Entry + ".");
                var host = new ExtensionHost(this, m.Id, Headless);
                hosts[m.Id] = host;
                foreach (var t in types)
                {
                    var instance = (IExtension)Activator.CreateInstance(t);
                    instance.Start(host);
                }
                ext.Loaded = true;
                ext.Error = null;
            }
            catch (Exception ex)
            {
                while (ex is TargetInvocationException && ex.InnerException != null) ex = ex.InnerException;
                if (ex is ReflectionTypeLoadException rtle && rtle.LoaderExceptions.Length > 0) ex = rtle.LoaderExceptions[0];
                ext.Error = "Impossible de la charger : " + ex.Message;
                RemoveContributions(m.Id);
            }
        }

        /// <summary>Contexte de chargement d'une extension : ses propres .dll, et celles du launcher (SDK, framework) partagées.</summary>
        private class ExtensionLoadContext : AssemblyLoadContext
        {
            private readonly string folder;

            public ExtensionLoadContext(string id, string folder) : base("extension:" + id, false) { this.folder = folder; }

            protected override Assembly Load(AssemblyName name)
            {
                // Déjà dans le launcher (SDK, Blazor, framework…) : on partage, pour que les types soient les mêmes
                if (Default.Assemblies.Any(a => a.GetName().Name == name.Name)) return null;
                string path = Path.Combine(folder, name.Name + ".dll");
                if (File.Exists(path)) return LoadFromAssemblyPath(path);
                return null;
            }
        }

        internal void AddUi(UiContribution c)
        {
            lock (ui) ui.Add(c);
            SafeEvents.Raise(Changed);
        }

        internal void AddCommand(ExtensionCommand c)
        {
            lock (commands)
            {
                commands.RemoveAll(x => string.Equals(x.Name, c.Name, StringComparison.OrdinalIgnoreCase));
                commands.Add(c);
            }
        }

        /// <summary>Ce qu'ajoute une extension isolée (remplace ce qu'elle avait déclaré ; null : tout retirer).</summary>
        internal void SetContributions(IsolatedExtension iso, Contributions c)
        {
            lock (ui)
            {
                ui.RemoveAll(x => x.ExtensionId == iso.Id);
                if (c != null)
                {
                    foreach (var v in c.Views)
                    {
                        var filter = v.Filter ?? ViewFilter.All;
                        ui.Add(new UiContribution
                        {
                            ExtensionId = iso.Id, Slot = v.Slot, Title = v.Title, Isolated = iso, ViewKey = v.Key,
                            When = server => filter.Matches(server.IsMinecraftJava, server.GameId),
                        });
                    }
                }
            }
            lock (commands)
            {
                commands.RemoveAll(x => x.ExtensionId == iso.Id);
                if (c != null)
                {
                    foreach (var cmd in c.Commands)
                    {
                        string name = cmd.Name;
                        commands.RemoveAll(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
                        commands.Add(new ExtensionCommand { ExtensionId = iso.Id, Name = name, Usage = cmd.Usage, Description = cmd.Description, Run = ctx => iso.RunCommandAsync(name, ctx) });
                    }
                }
            }
            SafeEvents.Raise(Changed);
        }

        internal void NotifyChanged() { SafeEvents.Raise(Changed); }

        internal void RequestRefresh(string server)
        {
            var h = RefreshRequested;
            if (h == null) return;
            foreach (Action<string> d in h.GetInvocationList())
            {
                try { d(server); } catch { }
            }
        }

        private IEnumerable<IsolatedExtension> Isolated
        {
            get { lock (installed) return installed.Where(e => e.Isolated != null).Select(e => e.Isolated).ToList(); }
        }

        /// <summary>Arrête les extensions isolées (fermeture du launcher).</summary>
        public void StopAll()
        {
            Task.WaitAll(Isolated.Select(i => i.StopAsync()).ToArray(), TimeSpan.FromSeconds(5));
        }

        private void RemoveContributions(string id)
        {
            lock (ui) ui.RemoveAll(c => c.ExtensionId == id);
            lock (commands) commands.RemoveAll(c => c.ExtensionId == id);
            ExtensionHost h;
            hosts.TryRemove(id, out h);
        }

        // ───────── Événements des serveurs ─────────

        private async Task BeforeStartAsync(ServerInstance s)
        {
            foreach (var h in hosts.Values.ToList())
            {
                try { await h.RaiseBeforeStart(s); }
                catch (Exception ex) { s.Info("Extension « " + NameOf(h.ExtensionId) + " » : " + ex.Message + " (le serveur démarre quand même)."); }
            }
            foreach (var i in Isolated)
            {
                try { await i.BeforeStartAsync(s); }
                catch (Exception ex) { s.Info("Extension « " + NameOf(i.Id) + " » : " + ex.Message + " (le serveur démarre quand même)."); }
            }
        }

        private void OnLine(ServerInstance s, ConsoleLine line)
        {
            foreach (var h in hosts.Values)
            {
                try { h.RaiseLine(s, line); } catch { }
            }
            foreach (var i in Isolated)
            {
                try { i.OnLine(s, line); } catch { }
            }
        }

        private void OnExited(ServerInstance s, int code, bool crashed)
        {
            foreach (var h in hosts.Values.ToList())
            {
                try { h.RaiseStopped(s, code, crashed); } catch { }
            }
            foreach (var i in Isolated)
            {
                try { i.OnStopped(s, code, crashed); } catch { }
            }
        }

        /// <summary>Ce qu'une extension isolée a le droit de faire, en une phrase pour l'utilisateur.</summary>
        public static string DescribePermissions(IEnumerable<string> permissions)
        {
            var parts = new List<string>();
            foreach (string p in (permissions ?? new List<string>()).Select(x => x.ToLowerInvariant()).Distinct())
            {
                switch (p)
                {
                    case Sdk.Permissions.Console: parts.Add("lire la console des serveurs et y envoyer des commandes"); break;
                    case Sdk.Permissions.Launch: parts.Add("intervenir au lancement des serveurs"); break;
                    case Sdk.Permissions.Addons: parts.Add("installer et mettre à jour des plugins et mods"); break;
                    case Sdk.Permissions.Control: parts.Add("redémarrer les serveurs"); break;
                }
            }
            if (parts.Count == 0) return "Dans le launcher, elle peut seulement afficher des informations sur tes serveurs.";
            return "Dans le launcher, elle peut : " + string.Join(", ", parts) + ".";
        }

        public string NameOf(string id) { var e = Find(id); return e != null ? e.Manifest.Name : id; }

        // ───────── Installer / mettre à jour / supprimer ─────────

        /// <summary>Lit le manifeste d'un .lsx sans l'installer. Lève une exception si le fichier n'est pas une extension valide.</summary>
        public static ExtensionManifest ReadPackage(string lsxPath)
        {
            using (var zip = ZipFile.OpenRead(lsxPath))
            {
                var entry = zip.GetEntry("extension.json") ?? throw new InvalidDataException("Ce fichier n'est pas une extension (extension.json manquant).");
                ExtensionManifest m;
                using (var s = entry.Open()) m = JsonSerializer.Deserialize<ExtensionManifest>(s, ExtensionManifest.JsonOptions);
                string error = m == null ? "manifeste vide" : m.Validate();
                if (error != null) throw new InvalidDataException("Extension invalide : " + error + ".");
                if (!m.IsTheme && zip.GetEntry(m.Entry) == null) throw new InvalidDataException("Extension invalide : " + m.Entry + " manquant.");
                if (m.IsTheme && zip.GetEntry(m.Entry ?? "theme.css") == null) throw new InvalidDataException("Thème invalide : " + (m.Entry ?? "theme.css") + " manquant.");
                return m;
            }
        }

        public static string Sha256(string path)
        {
            using (var f = File.OpenRead(path)) return Convert.ToHexString(SHA256.HashData(f)).ToLowerInvariant();
        }

        /// <summary>
        /// Installe un .lsx. Nouvelle extension : active tout de suite. Mise à jour d'une extension chargée :
        /// au prochain démarrage (Windows verrouille les .dll chargées). Retourne vrai si un redémarrage est nécessaire.
        /// </summary>
        public bool Install(string lsxPath, ExtensionOrigin origin)
        {
            var m = ReadPackage(lsxPath);
            if (m.Api > SdkInfo.ApiVersion) throw new InvalidOperationException("« " + m.Name + " » demande une version plus récente du launcher. Mets le launcher à jour d'abord.");
            origin.InstalledAt = DateTime.UtcNow;
            var existing = Find(m.Id);

            if (existing != null && existing.Isolated != null && (m.IsIsolated || !existing.Loaded))
            {
                // Extension isolée : on arrête son processus, et la nouvelle version démarre tout de suite
                existing.Isolated.StopAsync().Wait(TimeSpan.FromSeconds(5));
                existing.Isolated = null;
                existing.Loaded = false;
            }
            if (existing != null && existing.Loaded && !existing.Manifest.IsTheme)
            {
                Directory.CreateDirectory(PendingFolder);
                string pending = Path.Combine(PendingFolder, m.Id + PackageExtension);
                File.Copy(lsxPath, pending, true);
                File.WriteAllText(pending + ".origin.json", JsonSerializer.Serialize(origin, ExtensionManifest.JsonOptions));
                existing.PendingVersion = m.Version;
                existing.PendingRemoval = false;
                RemoveFromList(RemoveList, m.Id);
                SafeEvents.Raise(Changed);
                return true;
            }

            string dir = Extract(lsxPath, origin);
            var ext = ReadInstalled(dir);
            lock (installed)
            {
                installed.RemoveAll(e => e.Manifest.Id == m.Id);
                installed.Add(ext);
            }
            if (app.DisabledExtensions.Remove(m.Id)) app.Save();
            ext.Enabled = true;
            Load(ext);
            SafeEvents.Raise(Changed);
            return false;
        }

        /// <summary>Décompresse dans extensions/&lt;id&gt;/ (en remplaçant l'ancienne version).</summary>
        private static string Extract(string lsxPath, ExtensionOrigin origin)
        {
            var m = ReadPackage(lsxPath);
            string dir = Path.Combine(Folder, m.Id);
            string temp = dir + ".new";
            if (Directory.Exists(temp)) Directory.Delete(temp, true);
            Directory.CreateDirectory(temp);
            using (var zip = ZipFile.OpenRead(lsxPath))
            {
                string root = Path.GetFullPath(temp) + Path.DirectorySeparatorChar;
                foreach (var e in zip.Entries)
                {
                    if (string.IsNullOrEmpty(e.Name)) continue;
                    string target = Path.GetFullPath(Path.Combine(temp, e.FullName));
                    if (!target.StartsWith(root, StringComparison.Ordinal)) throw new InvalidDataException("Chemin interdit dans l'extension : " + e.FullName);
                    Directory.CreateDirectory(Path.GetDirectoryName(target));
                    e.ExtractToFile(target, true);
                }
            }
            if (origin != null) File.WriteAllText(Path.Combine(temp, ".origin.json"), JsonSerializer.Serialize(origin, ExtensionManifest.JsonOptions));
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
            Directory.Move(temp, dir);
            return dir;
        }

        /// <summary>Supprime une extension (tout de suite si elle n'est pas chargée, sinon au redémarrage).</summary>
        public bool Uninstall(string id)
        {
            var ext = Find(id);
            if (ext == null) return false;
            if (app.Theme == id) { app.Theme = null; app.Save(); }
            try { File.Delete(Path.Combine(PendingFolder, id + PackageExtension)); } catch { }
            if (ext.Isolated != null)
            {
                ext.Isolated.StopAsync().Wait(TimeSpan.FromSeconds(5));
                ext.Isolated = null;
                ext.Loaded = false;
            }
            if (ext.Loaded && !ext.Manifest.IsTheme)
            {
                AddToList(RemoveList, id);
                ext.PendingRemoval = true;
                ext.PendingVersion = null;
                SafeEvents.Raise(Changed);
                return true;
            }
            Directory.Delete(ext.Folder, true);
            lock (installed) installed.Remove(ext);
            RemoveContributions(id);
            SafeEvents.Raise(Changed);
            return false;
        }

        /// <summary>Active ou désactive. Activer une extension pas encore chargée la lance tout de suite ; désactiver attend le redémarrage.</summary>
        public bool SetEnabled(string id, bool enabled)
        {
            var ext = Find(id);
            if (ext == null) return false;
            if (enabled) app.DisabledExtensions.Remove(id); else if (!app.DisabledExtensions.Contains(id)) app.DisabledExtensions.Add(id);
            if (!enabled && app.Theme == id) app.Theme = null;
            app.Save();
            ext.Enabled = enabled;
            bool restart = false;
            if (!enabled && ext.Isolated != null)
            {
                // Isolée : arrêtée tout de suite
                ext.Isolated.StopAsync().Wait(TimeSpan.FromSeconds(5));
                ext.Isolated = null;
                ext.Loaded = false;
            }
            else if (enabled && !ext.Loaded) Load(ext);
            else if (ext.Manifest.IsTheme) ext.Loaded = enabled;
            else { ext.RestartNeeded = !ext.RestartNeeded; restart = ext.RestartNeeded; }
            SafeEvents.Raise(Changed);
            return restart;
        }

        private static void AddToList(string file, string id)
        {
            var lines = File.Exists(file) ? File.ReadAllLines(file).ToList() : new List<string>();
            if (!lines.Contains(id)) lines.Add(id);
            File.WriteAllLines(file, lines);
        }

        private static void RemoveFromList(string file, string id)
        {
            if (!File.Exists(file)) return;
            File.WriteAllLines(file, File.ReadAllLines(file).Where(l => l.Trim() != id));
        }

        // ───────── Thèmes ─────────

        /// <summary>CSS du thème choisi (nettoyé : pas de ressource externe), ou null.</summary>
        public string ThemeCss()
        {
            if (string.IsNullOrEmpty(app.Theme)) return null;
            var ext = Find(app.Theme);
            if (ext == null || !ext.Enabled || !ext.Manifest.IsTheme) return null;
            try
            {
                string css = File.ReadAllText(Path.Combine(ext.Folder, ext.Manifest.Entry ?? "theme.css"));
                return SanitizeTheme(css);
            }
            catch { return null; }
        }

        /// <summary>
        /// Un thème ne fait que des couleurs : rien ne doit venir d'internet (sinon un thème pourrait suivre ce qui est
        /// affiché, ou faire deviner des valeurs à un site extérieur), et il ne doit pas sortir de la balise &lt;style&gt;.
        /// Les échappements CSS (« \75 rl( » = « url( ») sont décodés avant la vérification.
        /// Un thème qui charge quelque chose d'extérieur est refusé en entier (null).
        /// </summary>
        public static string SanitizeTheme(string css)
        {
            if (string.IsNullOrEmpty(css)) return null;
            if (css.Length > 512 * 1024) return null;
            string decoded = System.Text.RegularExpressions.Regex.Replace(css, @"\\([0-9a-fA-F]{1,6})\s?|\\(.)", m =>
            {
                if (m.Groups[1].Success)
                {
                    int code = Convert.ToInt32(m.Groups[1].Value, 16);
                    return code > 0 && code <= 0x10FFFF && (code < 0xD800 || code > 0xDFFF) ? char.ConvertFromUtf32(code) : "";
                }
                return m.Groups[2].Value;
            });
            // Les commentaires peuvent couper un mot-clé (u/**/rl ne marche pas en CSS, mais @im/**/port non plus) : on les retire pour juger
            string plain = System.Text.RegularExpressions.Regex.Replace(decoded, @"/\*.*?\*/", "", System.Text.RegularExpressions.RegexOptions.Singleline).ToLowerInvariant();
            if (plain.Contains("@import") || plain.Contains("@namespace") || plain.Contains("expression(") || plain.Contains("behavior:") || plain.Contains("-moz-binding")) return null;
            foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(plain, @"(url|image|image-set|src)\(\s*['""]?\s*([^'"")\s]*)"))
            {
                string target = m.Groups[2].Value;
                // Seules les images intégrées au thème (data:) et les ancres locales (#) sont permises
                if (target.Length > 0 && !target.StartsWith("data:", StringComparison.Ordinal) && !target.StartsWith("#", StringComparison.Ordinal)) return null;
            }
            // image-set( peut lister plusieurs adresses : aucune ne doit venir d'ailleurs
            foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(plain, @"image-set\(([^;}]*)"))
                if (System.Text.RegularExpressions.Regex.IsMatch(m.Groups[1].Value, @"['""\s(,]\s*(https?:|//|ftp:)")) return null;
            if (plain.Contains("</")) return null;
            return css;
        }

        public void SetTheme(string id)
        {
            app.Theme = id;
            app.Save();
            SafeEvents.Raise(Changed);
        }

        public string CurrentTheme { get { return app.Theme; } }
    }
}
