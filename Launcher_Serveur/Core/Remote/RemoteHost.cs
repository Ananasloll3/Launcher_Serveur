using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Tasks;

namespace Launcher_Serveur.Core.Remote
{
    /// <summary>Une personne connectée à distance.</summary>
    public class RemoteSession
    {
        public RemoteUser User;
        public string Address;
        public JsonChannel Channel;
        public readonly HashSet<string> Subscriptions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Serveur d'administration à distance (côté hôte). Connexions chiffrées (TLS), authentification par jeton,
    /// droits vérifiés pour chaque action, journal de tout ce qui est fait. Les actions passent par LocalServerHost,
    /// exactement comme depuis l'interface locale.
    /// </summary>
    public class RemoteHost
    {
        public const int DefaultPort = 27500;
        private const int MaxSessions = 32;

        private readonly AppSettings app;
        private readonly RemoteStore store;
        private readonly LocalServerHost local;
        private TcpListener listener;
        private X509Certificate2 certificate;
        private readonly List<RemoteSession> sessions = new List<RemoteSession>();
        private readonly Dictionary<string, KeyValuePair<int, DateTime>> failures = new Dictionary<string, KeyValuePair<int, DateTime>>();

        public event Action<string> Audit;
        public event Action SessionsChanged;

        public bool IsRunning { get; private set; }
        public int Port { get; private set; }
        public string LastError { get; private set; }
        public RemoteStore Store { get { return store; } }

        public RemoteHost(AppSettings app, RemoteStore store, LocalServerHost local)
        {
            this.app = app;
            this.store = store;
            this.local = local;
            local.Remote = this;

            // Diffusion en direct vers les personnes connectées
            local.Alert += alert =>
            {
                foreach (var s in GetSessions())
                    if (LocalServerHost.CanSeeAlert(s.User, alert)) s.Channel.Send(new RemoteMessage { Event = "alert", Server = alert.Server, Data = alert });
            };
            local.Line += (server, line) => Broadcast(server, true, new RemoteMessage { Event = "line", Server = server, Data = line });
            local.Changed += server =>
            {
                if (server == null) { Broadcast(null, false, new RemoteMessage { Event = "list" }); return; }
                var s = local.GetInstance(server);
                if (s == null) return;
                // Chaque personne reçoit son propre rôle sur ce serveur
                var summary = LocalServerHost.Summary(s);
                foreach (var session in GetSessions())
                {
                    var r = session.User.RoleFor(server);
                    if (r.HasValue) session.Channel.Send(new RemoteMessage { Event = "summary", Server = server, Data = summary.WithRole(r) });
                }
            };
        }

        public string HostName
        {
            get { return string.IsNullOrWhiteSpace(app.RemoteHostName) ? Environment.MachineName : app.RemoteHostName; }
        }

        public string Fingerprint
        {
            get
            {
                if (certificate == null) certificate = RemoteCertificate.LoadOrCreate();
                return RemoteCertificate.Fingerprint(certificate);
            }
        }

        public List<RemoteSession> GetSessions()
        {
            lock (sessions) return sessions.ToList();
        }

        // ───────────────────────── Démarrage / arrêt ─────────────────────────

        public bool Start(int port)
        {
            Stop();
            try
            {
                if (certificate == null) certificate = RemoteCertificate.LoadOrCreate();
                listener = new TcpListener(IPAddress.Any, port);
                listener.Start();
                Port = port;
                IsRunning = true;
                LastError = null;
                var l = listener;
                Task.Run(() => AcceptLoop(l));
                Log("Accès à distance activé sur le port " + port + ".");
                RaiseSessionsChanged();
                return true;
            }
            catch (Exception ex)
            {
                LastError = ex is SocketException ? "le port " + port + " est déjà utilisé ou bloqué." : ex.Message;
                IsRunning = false;
                return false;
            }
        }

        public void Stop()
        {
            if (listener != null) { try { listener.Stop(); } catch { } listener = null; }
            bool was = IsRunning;
            IsRunning = false;
            foreach (var s in GetSessions()) s.Channel.Close();
            if (was) { Log("Accès à distance désactivé."); RaiseSessionsChanged(); }
        }

        /// <summary>Déconnecte une personne (après suppression ou nouveau code).</summary>
        public void Disconnect(string userId)
        {
            foreach (var s in GetSessions().Where(x => x.User.Id == userId)) s.Channel.Close();
        }

        private async Task AcceptLoop(TcpListener l)
        {
            while (IsRunning && l == listener)
            {
                TcpClient client;
                try { client = await l.AcceptTcpClientAsync(); }
                catch { break; }
                var ignored = Task.Run(() => HandleClient(client));
            }
        }

        private bool IsLockedOut(string ip)
        {
            lock (failures)
            {
                KeyValuePair<int, DateTime> f;
                return failures.TryGetValue(ip, out f) && f.Key >= 5 && f.Value > DateTime.Now;
            }
        }

        private void RegisterFailure(string ip)
        {
            lock (failures)
            {
                if (failures.Count > 200)
                    foreach (var key in failures.Where(kv => kv.Value.Value <= DateTime.Now).Select(kv => kv.Key).ToList()) failures.Remove(key);
                KeyValuePair<int, DateTime> f;
                int count = failures.TryGetValue(ip, out f) && f.Value > DateTime.Now ? f.Key + 1 : 1;
                failures[ip] = new KeyValuePair<int, DateTime>(count, DateTime.Now.AddMinutes(10));
            }
        }

        private async Task HandleClient(TcpClient client)
        {
            string ip = "?";
            try { ip = ((IPEndPoint)client.Client.RemoteEndPoint).Address.ToString(); } catch { }
            if (IsLockedOut(ip) || GetSessions().Count >= MaxSessions) { client.Close(); return; }

            SslStream ssl = null;
            RemoteSession session = null;
            try
            {
                client.NoDelay = true;
                ssl = new SslStream(client.GetStream(), false);
                var auth = ssl.AuthenticateAsServerAsync(certificate, false, SslProtocols.Tls12 | SslProtocols.Tls13, false);
                if (await Task.WhenAny(auth, Task.Delay(10000)) != auth) throw new TimeoutException();
                await auth;

                var channel = new JsonChannel(ssl);
                var readHello = channel.ReadAsync();
                if (await Task.WhenAny(readHello, Task.Delay(15000)) != readHello) throw new TimeoutException();
                var hello = await readHello;
                if (hello == null || hello.Cmd != "auth") throw new InvalidDataException();

                var user = store.FindByToken(hello.Args != null ? hello.Args.Token : null);
                if (user == null)
                {
                    RegisterFailure(ip);
                    Log("Connexion refusée depuis " + ip + " (code invalide ou révoqué).");
                    channel.Send(new RemoteMessage { Id = hello.Id, Ok = false, Error = "Code d'invitation invalide ou révoqué." });
                    await Task.Delay(500);
                    channel.Close();
                    return;
                }

                session = new RemoteSession { User = user, Address = ip, Channel = channel };
                lock (sessions) sessions.Add(session);
                user.LastSeen = DateTime.Now;
                user.LastAddress = ip;
                store.Save();
                Log(user.Name + " s'est connecté (" + Roles.Label(user.RoleValue) + ", depuis " + ip + ").");
                RaiseSessionsChanged();

                channel.Send(new RemoteMessage
                {
                    Id = hello.Id,
                    Ok = true,
                    Data = new Dictionary<string, string> { { "user", user.Name }, { "role", user.Role }, { "host", HostName } },
                });

                while (!channel.IsClosed)
                {
                    var msg = await channel.ReadAsync();
                    if (msg == null) break;
                    // Droits relus à chaque message : un changement s'applique tout de suite
                    var current = store.Find(user.Id);
                    if (current == null) { channel.Send(new RemoteMessage { Id = msg.Id, Ok = false, Error = "Ton accès a été retiré." }); break; }
                    session.User = current;
                    RemoteMessage answer;
                    try
                    {
                        answer = new RemoteMessage { Id = msg.Id, Ok = true, Data = await Dispatch(session, msg) };
                    }
                    catch (Exception ex)
                    {
                        answer = new RemoteMessage { Id = msg.Id, Ok = false, Error = ex.Message };
                    }
                    channel.Send(answer);
                }
            }
            catch { }
            finally
            {
                if (session != null)
                {
                    lock (sessions) sessions.Remove(session);
                    session.Channel.Close();
                    Log(session.User.Name + " s'est déconnecté.");
                    RaiseSessionsChanged();
                }
                try { if (ssl != null) ssl.Dispose(); } catch { }
                try { client.Close(); } catch { }
            }
        }

        // ───────────────────────── Commandes et droits ─────────────────────────

        /// <summary>Commandes qui ne visent pas un serveur précis (vérifiées avec le rôle principal).</summary>
        private static string PregenJournal(string action)
        {
            switch (action)
            {
                case "install": return "Chunky installé (prégénération)";
                case "start": return "prégénération lancée";
                case "pause": return "prégénération mise en pause";
                case "resume": return "prégénération reprise";
                case "cancel": return "prégénération arrêtée";
                case "empty-on": return "prégénération seulement quand personne ne joue";
                case "empty-off": return "prégénération même quand des joueurs jouent";
                default: return "prégénération modifiée";
            }
        }

        private static readonly HashSet<string> GeneralCommands = new HashSet<string>
        {
            "list", "alerts", "users", "createuser", "setuser", "deleteuser", "regentoken", "reset2fa",
        };

        private static readonly Dictionary<string, RemoteRole> Required = new Dictionary<string, RemoteRole>
        {
            { "list", RemoteRole.Viewer }, { "alerts", RemoteRole.Viewer }, { "machine", RemoteRole.Admin }, { "details", RemoteRole.Viewer }, { "subscribe", RemoteRole.Viewer },
            { "unsubscribe", RemoteRole.Viewer }, { "backups", RemoteRole.Viewer }, { "stats", RemoteRole.Viewer },
            { "checkstart", RemoteRole.Moderator }, { "start", RemoteRole.Moderator }, { "stop", RemoteRole.Moderator },
            { "restart", RemoteRole.Moderator }, { "command", RemoteRole.Moderator }, { "say", RemoteRole.Moderator },
            { "player", RemoteRole.Moderator }, { "backup", RemoteRole.Moderator },
            { "kill", RemoteRole.Admin }, { "setprofile", RemoteRole.Admin }, { "setparam", RemoteRole.Admin },
            { "setextra", RemoteRole.Admin }, { "resetparams", RemoteRole.Admin }, { "setauto", RemoteRole.Admin },
            { "readconfig", RemoteRole.Admin }, { "writeconfig", RemoteRole.Admin }, { "restore", RemoteRole.Admin },
            { "deletebackup", RemoteRole.Admin }, { "update", RemoteRole.Admin },
            { "version", RemoteRole.Admin }, { "upgrade", RemoteRole.Admin }, { "rollback", RemoteRole.Admin }, { "setlimits", RemoteRole.Admin },
            { "worldinfo", RemoteRole.Admin }, { "addoncompat", RemoteRole.Admin }, { "addonwaiting", RemoteRole.Admin }, { "playerpos", RemoteRole.Admin }, { "zonepreview", RemoteRole.Admin }, { "zonerestore", RemoteRole.Admin },
            { "zoneundo", RemoteRole.Admin }, { "pregen", RemoteRole.Admin }, { "pregenaction", RemoteRole.Admin },
            { "setunstable", RemoteRole.Admin }, { "setbranch", RemoteRole.Admin },
            { "seticon", RemoteRole.Admin }, { "addons", RemoteRole.Admin }, { "addonsearch", RemoteRole.Admin }, { "addoninstall", RemoteRole.Admin },
            { "addonenable", RemoteRole.Admin }, { "addondelete", RemoteRole.Admin }, { "addonupdate", RemoteRole.Admin },
            { "workshop", RemoteRole.Admin }, { "workshopadd", RemoteRole.Admin }, { "workshopsearch", RemoteRole.Admin },
            { "workshopset", RemoteRole.Admin }, { "workshoprefresh", RemoteRole.Admin },
            { "files", RemoteRole.Admin }, { "fileread", RemoteRole.Admin }, { "filesave", RemoteRole.Admin },
            { "filenewfolder", RemoteRole.Admin }, { "filenewfile", RemoteRole.Admin }, { "filerename", RemoteRole.Admin },
            { "filedelete", RemoteRole.Admin }, { "fileupload", RemoteRole.Admin }, { "filelength", RemoteRole.Admin },
            { "filechunk", RemoteRole.Admin },
            { "users", RemoteRole.Owner }, { "createuser", RemoteRole.Owner }, { "setuser", RemoteRole.Owner },
            { "deleteuser", RemoteRole.Owner }, { "regentoken", RemoteRole.Owner }, { "reset2fa", RemoteRole.Owner },
        };

        /// <summary>
        /// Exécute une commande pour une personne connectée autrement (interface web), avec exactement
        /// les mêmes vérifications de droits et le même journal que l'accès à distance.
        /// </summary>
        public Task<object> ExecuteAsync(RemoteSession session, RemoteMessage msg)
        {
            return Dispatch(session, msg);
        }

        private async Task<object> Dispatch(RemoteSession session, RemoteMessage msg)
        {
            var user = session.User;
            var role = user.RoleValue;
            var a = msg.Args ?? new RemoteArgs();
            string cmd = msg.Cmd ?? "";
            RemoteRole need;
            if (!Required.TryGetValue(cmd, out need)) throw new InvalidOperationException("Commande inconnue.");
            // Commandes générales : rôle principal. Commandes sur un serveur : rôle sur CE serveur (vérifié plus bas).
            bool general = GeneralCommands.Contains(cmd);
            if (general && role < need)
                throw new InvalidOperationException("Il faut le rôle " + Roles.Label(need) + " pour faire ça (tu es " + Roles.Label(role) + ").");

            switch (cmd)
            {
                case "list":
                    return local.Servers.Where(s => user.CanAccess(s.Name)).Select(s => s.WithRole(user.RoleFor(s.Name))).ToList();
                case "alerts":
                    return (await local.AlertsAsync()).Where(x => LocalServerHost.CanSeeAlert(user, x)).ToList();
                case "machine":
                    return await local.MachineAsync();
                case "users":
                    return await local.UsersAsync();
                case "createuser":
                    return await local.CreateUserAs(user.Name, a.Name, Roles.Parse(a.Role), a.AllServers, a.Servers, a.ServerRoles, a.AllowedCommands);
                case "setuser":
                    await local.SetUserAs(user.Name, user.Id, a.UserId, Roles.Parse(a.Role), a.AllServers, a.Servers, a.ServerRoles, a.AllowedCommands);
                    return null;
                case "deleteuser":
                    await local.DeleteUserAs(user.Name, user.Id, a.UserId);
                    return null;
                case "regentoken":
                    return await local.RegenerateCodeAs(user.Name, user.Id, a.UserId);
                case "reset2fa":
                    await local.ResetTwoFactorAs(user.Name, a.UserId);
                    return null;
            }

            // Commandes sur un serveur précis
            var server = local.GetInstance(msg.Server);
            var serverRole = server == null ? null : user.RoleFor(server.Name);
            if (server == null || !serverRole.HasValue) throw new InvalidOperationException("Serveur introuvable ou non autorisé.");
            string name = server.Name;
            role = serverRole.Value;
            if (role < need)
                throw new InvalidOperationException("Sur « " + name + " », il faut le rôle " + Roles.Label(need) + " pour faire ça (tu es " + Roles.Label(role) + ").");

            switch (cmd)
            {
                case "details":
                {
                    var d = local.Details(server, role);
                    // Commandes limitées : l'interface le montre et l'autocomplétion ne propose que celles-là
                    if (role < RemoteRole.Owner && user.AllowedCommands != null && user.AllowedCommands.Count > 0)
                    {
                        d.AllowedCommands = user.AllowedCommands.ToList();
                        d.CommandHints = d.CommandHints.Where(h => user.IsCommandAllowed(h.Command.Split('<')[0].Trim())).ToList();
                        d.QuickCommands = d.QuickCommands.Where(q => user.IsCommandAllowed(q.Command)).ToList();
                    }
                    return d;
                }
                case "subscribe":
                    lock (session.Subscriptions) session.Subscriptions.Add(name);
                    return LocalServerHost.Lines(server, 800);
                case "unsubscribe":
                    lock (session.Subscriptions) session.Subscriptions.Remove(name);
                    return null;
                case "stats": return await local.StatsAsync(name);
                case "backups": return await local.BackupsAsync(name);
                case "checkstart": return await local.CheckStartAsync(name);

                case "start":
                    // Accepter l'EULA engage le propriétaire du serveur : réservé aux Admins
                    if (a.AcceptEula && role < RemoteRole.Admin) throw new InvalidOperationException("Seul un Admin peut accepter l'EULA de Minecraft.");
                    Act(session, server, "démarrage");
                    { var ignored = Task.Run(async () => { try { await local.StartAsync(name, a.AcceptEula, a.DownloadJava); } catch (Exception ex) { server.Info("Démarrage impossible : " + ex.Message); } }); }
                    return null;
                case "stop": Act(session, server, "arrêt"); await local.StopAsync(name); return null;
                case "restart": Act(session, server, "redémarrage"); await local.RestartAsync(name); return null;
                case "kill": Act(session, server, "kill"); await local.KillAsync(name); return null;
                case "backup": Act(session, server, "sauvegarde"); await local.BackupAsync(name); return null;
                case "update": Act(session, server, "mise à jour"); await local.UpdateAsync(name); return null;
                case "version": return await local.VersionAsync(name);
                case "upgrade":
                    Act(session, server, string.IsNullOrWhiteSpace(a.Value) ? "mise à jour du serveur (dernière build)" : "mise à jour du serveur vers " + a.Value);
                    await local.UpgradeAsync(name, a.Value, a.Plan);
                    return null;
                case "addoncompat": return await local.AddonCompatAsync(name, a.Value);
                case "addonwaiting":
                    Act(session, server, a.Action == "resume" ? "plugin ou mod réactivé : " + a.File : "plugin ou mod retiré de la liste d'attente : " + a.File);
                    return await local.WaitingAddonAsync(name, a.File, a.Action);
                case "rollback": Act(session, server, "retour à l'ancienne version du serveur"); await local.RollbackVersionAsync(name); return null;
                case "setunstable":
                    Act(session, server, a.Value == "1" ? "versions bêta activées" : "versions bêta désactivées");
                    return await local.SetUnstableAsync(name, a.Value == "1");
                case "setbranch":
                    Act(session, server, string.IsNullOrWhiteSpace(a.Value) ? "branche Steam normale" : "branche Steam : " + a.Value);
                    await local.SetSteamBranchAsync(name, a.Value);
                    return local.Details(server, role);
                case "setlimits":
                    Act(session, server, "limites modifiées (processeur " + a.Cpu + " %, mémoire " + a.Memory + " Mo)");
                    await local.SetLimitsAsync(name, a.Cpu, a.Memory);
                    return local.Details(server, role);
                case "worldinfo": return await local.WorldInfoAsync(name);
                case "playerpos": return await local.PlayerPositionsAsync(name);
                case "zonepreview": return await local.ZonePreviewAsync(name, a.File, a.Zone);
                case "zonerestore":
                    if (a.Zone != null) Act(session, server, string.Format("zone restaurée depuis la sauvegarde {0} (de {1}, {2} à {3}, {4})", a.File, a.Zone.X1, a.Zone.Z1, a.Zone.X2, a.Zone.Z2));
                    return await local.ZoneRestoreAsync(name, a.File, a.Zone);
                case "zoneundo": Act(session, server, "restauration de zone annulée"); return await local.ZoneUndoAsync(name);
                case "pregen": return await local.PregenStatusAsync(name);
                case "pregenaction":
                    Act(session, server, PregenJournal(a.Action));
                    return await local.PregenAsync(name, a.Action, a.Pregen);

                case "command":
                {
                    string text = (a.Text ?? "").Trim();
                    if (text.Length > 1000) throw new InvalidOperationException("Commande trop longue.");
                    if (!user.IsCommandAllowed(text))
                        throw new InvalidOperationException("Cette commande ne t'est pas autorisée. Commandes permises : " + string.Join(", ", user.AllowedCommands) + ".");
                    Act(session, server, "commande « " + text + " »");
                    await local.CommandAsync(name, text);
                    return null;
                }
                case "say":
                    Act(session, server, "annonce « " + a.Text + " »");
                    await local.SayAsync(name, a.Text);
                    return null;
                case "player":
                    Act(session, server, a.Action + " → " + a.Player);
                    await local.PlayerActionAsync(name, a.Action, a.Player);
                    return null;

                case "setprofile":
                    Act(session, server, "jeu changé");
                    await local.SetProfileAsync(name, a.ProfileId);
                    return local.Details(server, role);
                case "setparam":
                {
                    var p = server.Profile.FindParameter(a.Key ?? "");
                    bool secret = p != null && (p.Key.IndexOf("password", StringComparison.OrdinalIgnoreCase) >= 0);
                    Act(session, server, "paramètre « " + (p != null ? p.Label : a.Key) + " » modifié" + (secret ? "" : " → " + a.Value), !secret);
                    await local.SetParamAsync(name, a.Key, a.Value);
                    return local.Details(server, role);
                }
                case "setextra":
                    Act(session, server, "arguments supplémentaires modifiés");
                    await local.SetExtraAsync(name, a.Value);
                    return local.Details(server, role);
                case "resetparams":
                    Act(session, server, "paramètres remis par défaut");
                    await local.ResetParamsAsync(name);
                    return local.Details(server, role);
                case "setauto":
                    Act(session, server, "automatisation modifiée");
                    await local.SetAutoAsync(name, a.Auto ?? new Hosts.AutoVm());
                    return local.Details(server, role);
                case "readconfig":
                    return await local.ReadConfigAsync(name, a.Index);
                case "writeconfig":
                {
                    var files = server.GetConfigFiles();
                    Act(session, server, "fichier « " + (a.Index >= 0 && a.Index < files.Count ? Path.GetFileName(files[a.Index]) : "?") + " » modifié");
                    await local.WriteConfigAsync(name, a.Index, a.Text);
                    return null;
                }
                case "restore":
                    Act(session, server, "restauration de " + a.File);
                    await local.RestoreAsync(name, a.File);
                    return null;
                case "deletebackup":
                    Act(session, server, "suppression de la sauvegarde " + a.File);
                    await local.DeleteBackupAsync(name, a.File);
                    return null;

                case "seticon":
                    Act(session, server, string.IsNullOrEmpty(a.Data) ? "icône retirée" : "icône changée");
                    await local.SetIconAsync(name, a.Data);
                    return null;

                // Mods et plugins
                case "addons": return await local.AddonsAsync(name, a.Check);
                case "addonsearch": return await local.SearchAddonsAsync(name, a.Text, (int)Math.Min(int.MaxValue, Math.Max(0, a.Offset)), a.Source);
                case "addoninstall":
                {
                    string result = await local.InstallAddonAsync(name, a.ProjectId, a.Source);
                    Act(session, server, result.TrimEnd('.'));
                    return result;
                }
                case "addonenable":
                    Act(session, server, (a.Enabled ? "activation" : "désactivation") + " de " + a.File);
                    await local.SetAddonEnabledAsync(name, a.File, a.Enabled);
                    return null;
                case "addondelete":
                    Act(session, server, "suppression de " + a.File);
                    await local.DeleteAddonAsync(name, a.File);
                    return null;
                case "addonupdate":
                    Act(session, server, "mise à jour des mods/plugins");
                    return await local.UpdateAddonsAsync(name, a.File);

                case "workshop": return await local.WorkshopAsync(name);
                case "workshopsearch": return await local.WorkshopSearchAsync(name, a.Text, (int)Math.Min(1000, Math.Max(1, a.Offset)));
                case "workshopadd":
                {
                    string result = await local.WorkshopAddAsync(name, a.Text);
                    Act(session, server, "mods du Workshop : " + result);
                    return result;
                }
                case "workshopset":
                    Act(session, server, "liste des mods du Workshop modifiée");
                    return await local.WorkshopSetAsync(name, a.Workshop);
                case "workshoprefresh":
                    Act(session, server, "vérification des mises à jour des mods");
                    return await local.WorkshopRefreshAsync(name);

                // Fichiers (le propriétaire seul peut toucher aux fichiers exécutables)
                case "files": return await local.FilesAsync(name, a.Path);
                case "fileread": return await local.ReadFileAsync(name, a.Path);
                case "filesave":
                    Act(session, server, "fichier « " + a.Path + " » modifié");
                    await local.WriteFileAs(name, a.Path, a.Text, role == RemoteRole.Owner);
                    return null;
                case "filenewfolder":
                    Act(session, server, "dossier créé : " + a.Path + "/" + a.Name);
                    return await local.NewFolderAsync(name, a.Path, a.Name);
                case "filenewfile":
                    Act(session, server, "fichier créé : " + a.Path + "/" + a.Name);
                    return await local.NewFileAs(name, a.Path, a.Name, role == RemoteRole.Owner);
                case "filerename":
                    Act(session, server, "« " + a.Path + " » renommé en « " + a.Name + " »");
                    return await local.RenameFileAs(name, a.Path, a.Name, role == RemoteRole.Owner);
                case "filedelete":
                    Act(session, server, "« " + a.Path + " » supprimé");
                    await local.DeleteFileAsync(name, a.Path);
                    return null;
                case "fileupload":
                {
                    if (a.Offset == 0) Act(session, server, "envoi du fichier « " + a.Path + " »");
                    var files = new FileExplorer(server.Folder);
                    files.WriteChunk(a.Path, a.Offset, Convert.FromBase64String(a.Data ?? ""), a.Final, role == RemoteRole.Owner);
                    return null;
                }
                case "filelength": return new FileExplorer(server.Folder).Length(a.Path);
                case "filechunk":
                    return Convert.ToBase64String(new FileExplorer(server.Folder).ReadChunk(a.Path, a.Offset, Math.Min(a.Count, LocalServerHost.ChunkSize)));
            }
            throw new InvalidOperationException("Commande inconnue.");
        }

        // ───────────────────────── Invitations ─────────────────────────

        /// <summary>Crée le code d'invitation avec toutes les adresses de ce PC.</summary>
        public async Task<string> CreateInviteCode(RemoteUser user, string token)
        {
            var addresses = await ConnectionMethods.GetAllAsync(app.RemoteCustomAddresses);
            var invite = new InviteCode
            {
                HostName = HostName,
                UserName = user.Name,
                Port = Port > 0 ? Port : app.RemotePort,
                Fingerprint = Fingerprint,
                Token = token,
                Addresses = addresses.Select(x => new InviteAddress { Method = x.Method, Host = x.Address }).ToList(),
            };
            return invite.Encode();
        }

        // ───────────────────────── Diffusion et journal ─────────────────────────

        private void Broadcast(string server, bool subscribersOnly, RemoteMessage message)
        {
            foreach (var s in GetSessions())
            {
                if (server != null)
                {
                    if (!s.User.CanAccess(server)) continue;
                    if (subscribersOnly)
                    {
                        bool subscribed;
                        lock (s.Subscriptions) subscribed = s.Subscriptions.Contains(server);
                        if (!subscribed) continue;
                    }
                }
                s.Channel.Send(message);
            }
        }

        private void Act(RemoteSession session, ServerInstance server, string what, bool showInConsole = true)
        {
            string text = session.User.Name + " (" + Roles.Label(session.User.RoleValue) + ") : " + what;
            Log("[" + server.Name + "] " + text);
            if (showInConsole) server.Info("À distance — " + text);
        }

        public void Log(string text)
        {
            string line = DateTime.Now.ToString("dd/MM HH:mm:ss") + "  " + text;
            try
            {
                Directory.CreateDirectory(AppSettings.AppDataFolder);
                lock (journalLock)
                {
                    // Le journal grossissait sans fin : au-delà de 2 Mo, on garde seulement la moitié la plus récente
                    var info = new FileInfo(RemoteStore.AuditPath);
                    if (info.Exists && info.Length > JournalMaxBytes)
                    {
                        var keep = File.ReadAllLines(RemoteStore.AuditPath);
                        File.WriteAllLines(RemoteStore.AuditPath, keep.Skip(keep.Length / 2));
                    }
                    File.AppendAllText(RemoteStore.AuditPath, line + Environment.NewLine);
                }
            }
            catch { }
            var h = Audit;
            if (h != null) h(line);
        }

        private const long JournalMaxBytes = 2 * 1024 * 1024;
        private readonly object journalLock = new object();

        public List<string> ReadJournal(int max)
        {
            try
            {
                if (!File.Exists(RemoteStore.AuditPath)) return new List<string>();
                // Seulement les dernières lignes : pas besoin de garder tout le fichier en mémoire
                var last = new Queue<string>(Math.Max(1, max));
                lock (journalLock)
                {
                    foreach (string l in File.ReadLines(RemoteStore.AuditPath))
                    {
                        last.Enqueue(l);
                        if (last.Count > max) last.Dequeue();
                    }
                }
                return last.ToList();
            }
            catch { return new List<string>(); }
        }

        private void RaiseSessionsChanged()
        {
            var h = SessionsChanged;
            if (h != null) h();
        }
    }
}
