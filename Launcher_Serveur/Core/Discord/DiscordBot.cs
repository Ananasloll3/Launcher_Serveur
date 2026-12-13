using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Launcher_Serveur.Core.Backups;
using Launcher_Serveur.Core.Hosts;
using Launcher_Serveur.Core.Net;
using Launcher_Serveur.Core.Remote;
using Launcher_Serveur.Core.Storage;

namespace Launcher_Serveur.Core.Discord
{
    /// <summary>Qui a quel rôle depuis Discord.</summary>
    public class DiscordRoleRule
    {
        /// <summary>Identifiant du rôle Discord, ou « everyone » (tout le monde) / « admins » (membres ayant le droit « Gérer le serveur »).</summary>
        public string RoleId { get; set; }
        public string RoleName { get; set; }
        /// <summary>Viewer, Moderator, Admin ou None.</summary>
        public string Role { get; set; } = "Viewer";
        public bool AllServers { get; set; } = true;
        public List<string> Servers { get; set; } = new List<string>();
        /// <summary>Commandes de console permises (vide = toutes celles du rôle).</summary>
        public List<string> AllowedCommands { get; set; } = new List<string>();
    }

    public class DiscordGuildVm
    {
        public string Id { get; set; }
        public string Name { get; set; }
        /// <summary>Le propriétaire du launcher a autorisé ce serveur Discord.</summary>
        public bool Allowed { get; set; }
        public List<KeyValuePair<string, string>> Roles { get; set; } = new List<KeyValuePair<string, string>>();
    }

    public class DiscordBotInfo
    {
        public string Name { get; set; }
        public string ApplicationId { get; set; }
    }

    /// <summary>
    /// Bot Discord facultatif : commandes /statut, /joueurs, /demarrer… dans le serveur Discord des joueurs.
    /// Chaque commande passe par les mêmes vérifications que l'accès à distance (rôles, serveurs, commandes permises, journal).
    /// Connexion par la « gateway » Discord : rien à ouvrir sur la box.
    /// </summary>
    public class DiscordBot : IDisposable
    {
        public const string Everyone = "everyone";
        public const string Admins = "admins";

        /// <summary>Adresses de Discord (modifiables pour les tests).</summary>
        public static string ApiBase = "https://discord.com/api/v10";
        public static string GatewayUrl = "wss://gateway.discord.gg/?v=10&encoding=json";

        // Permissions Discord : Administrateur, Gérer le serveur
        private const long PermAdministrator = 0x8, PermManageGuild = 0x20;
        // Le bot n'a besoin d'aucune permission pour les commandes ; Voir les salons + Envoyer des messages + Intégrer des liens
        private const string InvitePermissions = "19456";

        private readonly AppSettings app;
        private readonly RemoteHost remote;
        private readonly LocalServerHost local;
        private readonly object sync = new object();
        private CancellationTokenSource cts;
        private Task loop;
        private ClientWebSocket socket;
        private readonly SemaphoreSlim sendLock = new SemaphoreSlim(1, 1);
        private string token;
        private string sessionId, resumeUrl;
        private long? sequence;
        private volatile bool ackReceived = true;
        private bool commandsRegistered;
        private readonly Dictionary<string, DiscordGuildVm> guilds = new Dictionary<string, DiscordGuildVm>();
        private readonly Dictionary<string, Dictionary<string, long>> rolePermissions = new Dictionary<string, Dictionary<string, long>>();
        private readonly Dictionary<string, string> guildOwners = new Dictionary<string, string>();

        public string Status { get; private set; } = "off";      // off, connecting, online, error
        public string StatusText { get; private set; } = "Désactivé";
        public string BotName { get; private set; }
        public string ApplicationId { get; private set; }
        public event Action Changed;

        public DiscordBot(AppSettings app, RemoteHost remote, LocalServerHost local)
        {
            this.app = app;
            this.remote = remote;
            this.local = local;
        }

        public List<DiscordGuildVm> Guilds
        {
            get
            {
                lock (sync)
                {
                    foreach (var g in guilds.Values) g.Allowed = IsGuildAllowed(g.Id);
                    return guilds.Values.OrderBy(g => g.Name).ToList();
                }
            }
        }

        /// <summary>Le bot répond dans ce serveur Discord (autorisé par le propriétaire).</summary>
        public bool IsGuildAllowed(string guildId)
        {
            var list = app.DiscordBotGuilds;
            return guildId != null && list != null && list.Contains(guildId);
        }

        public void SetGuildAllowed(string guildId, bool allowed)
        {
            var list = (app.DiscordBotGuilds ?? new List<string>()).ToList();
            list.Remove(guildId);
            if (allowed) list.Add(guildId);
            app.DiscordBotGuilds = list;
            app.Save();
            remote.Log("Bot Discord : serveur Discord « " + GuildName(guildId) + " » " + (allowed ? "autorisé." : "n'est plus autorisé."));
            try { Changed?.Invoke(); } catch { }
        }

        private string GuildName(string id)
        {
            lock (sync) { DiscordGuildVm g; return guilds.TryGetValue(id ?? "", out g) ? g.Name : id; }
        }

        /// <summary>Nombre de serveurs Discord annoncés à la connexion (avant leurs détails).</summary>
        private int readyGuildCount = -1;

        /// <summary>
        /// Premier serveur Discord : autorisé tout seul (c'est celui où le propriétaire vient d'ajouter son bot).
        /// Si le bot est déjà sur plusieurs serveurs sans réglage, aucun n'est autorisé : le propriétaire choisit.
        /// </summary>
        private void AutoAllow(string guildId)
        {
            var list = app.DiscordBotGuilds;
            if (list != null && list.Count > 0) return;
            int known;
            lock (sync) known = guilds.Count;
            if (known != 1 || readyGuildCount > 1) return;
            app.DiscordBotGuilds = new List<string> { guildId };
            app.Save();
            remote.Log("Bot Discord : serveur Discord « " + GuildName(guildId) + " » autorisé (premier serveur du bot).");
        }

        public bool Running { get { lock (sync) return loop != null && !loop.IsCompleted; } }

        public static string InviteUrl(string applicationId)
        {
            return "https://discord.com/oauth2/authorize?client_id=" + applicationId + "&scope=bot%20applications.commands&permissions=" + InvitePermissions;
        }

        public static List<DiscordRoleRule> DefaultRules()
        {
            return new List<DiscordRoleRule>
            {
                new DiscordRoleRule { RoleId = Everyone, RoleName = "Tout le monde", Role = "Viewer" },
                new DiscordRoleRule { RoleId = Admins, RoleName = "Admins du serveur Discord", Role = "Admin" },
            };
        }

        private void SetStatus(string status, string text)
        {
            Status = status;
            StatusText = text;
            try { Changed?.Invoke(); } catch { }
        }

        // ───────────────────────── Démarrage / arrêt ─────────────────────────

        /// <summary>Démarre (ou redémarre) le bot selon les réglages.</summary>
        public void Restart()
        {
            StopInternal();
            string t = Secrets.Unprotect(app.DiscordBotToken);
            if (!app.DiscordBotEnabled || string.IsNullOrWhiteSpace(t))
            {
                SetStatus("off", app.DiscordBotEnabled ? "Aucun jeton : termine la configuration." : "Désactivé");
                return;
            }
            lock (sync)
            {
                token = t.Trim();
                sessionId = null; resumeUrl = null; sequence = null; commandsRegistered = false;
                guilds.Clear(); rolePermissions.Clear(); guildOwners.Clear();
                cts = new CancellationTokenSource();
                var token2 = cts.Token;
                loop = Task.Run(() => RunAsync(token2));
            }
        }

        public void Stop()
        {
            StopInternal();
            SetStatus("off", "Désactivé");
        }

        private void StopInternal()
        {
            Task old;
            lock (sync)
            {
                if (cts == null) return;
                cts.Cancel();
                old = loop;
                cts = null;
                loop = null;
            }
            try { socket?.Abort(); } catch { }
            try { old?.Wait(3000); } catch { }
        }

        public void Dispose() { StopInternal(); }

        /// <summary>Vérifie un jeton et retourne le nom du bot et l'identifiant de l'application.</summary>
        public static async Task<DiscordBotInfo> CheckTokenAsync(string botToken)
        {
            if (string.IsNullOrWhiteSpace(botToken)) throw new InvalidOperationException("Colle d'abord le jeton du bot.");
            botToken = botToken.Trim();
            if (botToken.StartsWith("Bot ", StringComparison.OrdinalIgnoreCase)) botToken = botToken.Substring(4).Trim();
            var me = await Rest(botToken, HttpMethod.Get, "/users/@me", null) as Dictionary<string, object>;
            var appInfo = await Rest(botToken, HttpMethod.Get, "/oauth2/applications/@me", null) as Dictionary<string, object>;
            return new DiscordBotInfo { Name = Json.Str(me, "username"), ApplicationId = Json.Str(appInfo, "id") };
        }

        // ───────────────────────── Connexion à la gateway ─────────────────────────

        private async Task RunAsync(CancellationToken ct)
        {
            int failures = 0;
            while (!ct.IsCancellationRequested)
            {
                SetStatus("connecting", sessionId != null ? "Reconnexion…" : "Connexion à Discord…");
                int closeCode = 0;
                try
                {
                    closeCode = await SessionAsync(ct);
                    failures = 0;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                catch (Exception ex)
                {
                    failures++;
                    SetStatus("connecting", "Discord injoignable (" + ex.Message + "), nouvel essai…");
                }
                if (ct.IsCancellationRequested) break;
                switch (closeCode)
                {
                    case 4004:
                        SetStatus("error", "Jeton refusé par Discord : recopie-le depuis le portail Discord (onglet Bot → Reset Token).");
                        return;
                    case 4013: case 4014:
                        SetStatus("error", "Discord refuse les autorisations demandées par le bot.");
                        return;
                    case 4007: case 4009:
                        sessionId = null; sequence = null;
                        break;
                }
                int[] waits = { 1, 2, 5, 10, 30, 60 };
                try { await Task.Delay(TimeSpan.FromSeconds(waits[Math.Min(failures, waits.Length - 1)]), ct); }
                catch (OperationCanceledException) { break; }
            }
        }

        /// <summary>Une connexion à la gateway, jusqu'à sa fermeture. Retourne le code de fermeture.</summary>
        private async Task<int> SessionAsync(CancellationToken ct)
        {
            using (var ws = new ClientWebSocket())
            using (var linked = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                socket = ws;
                string url = resumeUrl != null && sessionId != null
                    ? resumeUrl.TrimEnd('/') + "/?v=10&encoding=json"
                    : GatewayUrl;
                await ws.ConnectAsync(new Uri(url), linked.Token);
                Task heartbeat = null;
                try
                {
                    while (ws.State == WebSocketState.Open && !linked.IsCancellationRequested)
                    {
                        string text = await ReceiveAsync(ws, linked.Token);
                        if (text == null) break;
                        var msg = Json.ParseObject(text);
                        if (msg == null) continue;
                        int op = (int)Num(msg, "op");
                        if (msg.ContainsKey("s") && msg["s"] != null) sequence = Num(msg, "s");
                        var d = msg.ContainsKey("d") ? msg["d"] : null;
                        switch (op)
                        {
                            case 10: // Hello
                            {
                                long interval = Num(d as Dictionary<string, object>, "heartbeat_interval");
                                ackReceived = true;
                                heartbeat = HeartbeatAsync(ws, interval, linked);
                                if (sessionId != null)
                                    await SendAsync(ws, new Dictionary<string, object> { { "op", 6 }, { "d", new Dictionary<string, object> { { "token", token }, { "session_id", sessionId }, { "seq", sequence } } } }, linked.Token);
                                else
                                    await SendAsync(ws, new Dictionary<string, object>
                                    {
                                        { "op", 2 },
                                        { "d", new Dictionary<string, object>
                                            {
                                                { "token", token },
                                                { "intents", 1 },   // GUILDS : nom des serveurs Discord et de leurs rôles
                                                { "properties", new Dictionary<string, object> { { "os", "windows" }, { "browser", "Launcher_Serveur" }, { "device", "Launcher_Serveur" } } },
                                            } },
                                    }, linked.Token);
                                break;
                            }
                            case 11: ackReceived = true; break;
                            case 1: await SendAsync(ws, new Dictionary<string, object> { { "op", 1 }, { "d", sequence } }, linked.Token); break;
                            case 7: // Discord demande de se reconnecter
                                await CloseQuietly(ws, WebSocketCloseStatus.Empty);
                                return 0;
                            case 9: // Session invalide
                                if (!(d is bool resumable && resumable)) { sessionId = null; sequence = null; }
                                try { await Task.Delay(TimeSpan.FromSeconds(1 + new Random().Next(4)), ct); } catch { }
                                await CloseQuietly(ws, WebSocketCloseStatus.NormalClosure);
                                return 0;
                            case 0:
                                await DispatchAsync(Json.Str(msg, "t"), d as Dictionary<string, object>);
                                break;
                        }
                    }
                }
                finally
                {
                    linked.Cancel();
                    if (heartbeat != null) try { await heartbeat; } catch { }
                    socket = null;
                }
                return ws.CloseStatus.HasValue ? (int)ws.CloseStatus.Value : 0;
            }
        }

        private async Task HeartbeatAsync(ClientWebSocket ws, long interval, CancellationTokenSource linked)
        {
            var ct = linked.Token;
            try
            {
                // Premier battement décalé au hasard, comme demandé par Discord
                await Task.Delay(TimeSpan.FromMilliseconds(interval * new Random().NextDouble()), ct);
                while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
                {
                    if (!ackReceived)
                    {
                        // Connexion « zombie » : on la coupe pour se reconnecter
                        await CloseQuietly(ws, (WebSocketCloseStatus)4000);
                        return;
                    }
                    ackReceived = false;
                    await SendAsync(ws, new Dictionary<string, object> { { "op", 1 }, { "d", sequence } }, ct);
                    await Task.Delay(TimeSpan.FromMilliseconds(interval), ct);
                }
            }
            catch (OperationCanceledException) { }
            catch (WebSocketException) { }
        }

        private static async Task CloseQuietly(ClientWebSocket ws, WebSocketCloseStatus status)
        {
            try
            {
                using (var t = new CancellationTokenSource(2000))
                    await ws.CloseOutputAsync(status, "", t.Token);
            }
            catch { try { ws.Abort(); } catch { } }
        }

        private static async Task<string> ReceiveAsync(ClientWebSocket ws, CancellationToken ct)
        {
            var buffer = new byte[16 * 1024];
            using (var ms = new MemoryStream())
            {
                while (true)
                {
                    var r = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
                    if (r.MessageType == WebSocketMessageType.Close) return null;
                    ms.Write(buffer, 0, r.Count);
                    if (ms.Length > 8 * 1024 * 1024) throw new InvalidOperationException("Message trop gros.");
                    if (r.EndOfMessage) return Encoding.UTF8.GetString(ms.ToArray());
                }
            }
        }

        private async Task SendAsync(ClientWebSocket ws, object payload, CancellationToken ct)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(Json.Serialize(payload, false));
            await sendLock.WaitAsync(ct);
            try { await ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, ct); }
            finally { sendLock.Release(); }
        }

        // ───────────────────────── Évènements ─────────────────────────

        private async Task DispatchAsync(string type, Dictionary<string, object> d)
        {
            switch (type)
            {
                case "READY":
                    sessionId = Json.Str(d, "session_id");
                    resumeUrl = Json.Str(d, "resume_gateway_url");
                    ApplicationId = Json.Str(Obj(d, "application"), "id") ?? ApplicationId;
                    readyGuildCount = Items(d.ContainsKey("guilds") ? d["guilds"] : null).Count();
                    BotName = Json.Str(Obj(d, "user"), "username") ?? BotName;
                    SetStatus("online", "Connecté en tant que " + BotName);
                    if (!commandsRegistered)
                    {
                        try { await RegisterCommandsAsync(); commandsRegistered = true; }
                        catch (Exception ex) { SetStatus("online", "Connecté, mais les commandes n'ont pas pu être créées : " + ex.Message); }
                    }
                    break;
                case "RESUMED":
                    SetStatus("online", "Connecté en tant que " + BotName);
                    break;
                case "GUILD_CREATE":
                case "GUILD_UPDATE":
                {
                    string id = Json.Str(d, "id");
                    if (id == null) break;
                    var g = new DiscordGuildVm { Id = id, Name = Json.Str(d, "name") ?? id };
                    var perms = new Dictionary<string, long>();
                    foreach (var r in Items(d.ContainsKey("roles") ? d["roles"] : null))
                    {
                        string rid = Json.Str(r, "id");
                        if (rid == null) continue;
                        long p;
                        long.TryParse(Json.Str(r, "permissions") ?? "0", out p);
                        perms[rid] = p;
                        if (rid != id && !(r.ContainsKey("managed") && r["managed"] is bool managed && managed))
                            g.Roles.Add(new KeyValuePair<string, string>(rid, Json.Str(r, "name")));
                    }
                    lock (sync)
                    {
                        guilds[id] = g;
                        rolePermissions[id] = perms;
                        string owner = Json.Str(d, "owner_id");
                        if (owner != null) guildOwners[id] = owner;
                    }
                    AutoAllow(id);
                    try { Changed?.Invoke(); } catch { }
                    break;
                }
                case "GUILD_DELETE":
                {
                    string id = Json.Str(d, "id");
                    if (id != null && !(d.ContainsKey("unavailable") && d["unavailable"] is bool u && u))
                        lock (sync) { guilds.Remove(id); rolePermissions.Remove(id); }
                    try { Changed?.Invoke(); } catch { }
                    break;
                }
                case "INTERACTION_CREATE":
                {
                    var ignored = Task.Run(async () =>
                    {
                        try { await HandleInteractionAsync(d); }
                        catch (Exception ex) { remote.Log("Bot Discord : erreur — " + ex.Message); }
                    });
                    break;
                }
            }
        }

        // ───────────────────────── Commandes ─────────────────────────

        private static Dictionary<string, object> Opt(string name, string description, bool required, bool autocomplete = true)
        {
            var o = new Dictionary<string, object> { { "type", 3 }, { "name", name }, { "description", description }, { "required", required } };
            if (autocomplete) o["autocomplete"] = true;
            return o;
        }

        private static Dictionary<string, object> Cmd(string name, string description, params Dictionary<string, object>[] options)
        {
            return new Dictionary<string, object>
            {
                { "name", name }, { "type", 1 }, { "description", description },
                { "options", options.ToList() },
                { "contexts", new List<int> { 0 } },     // uniquement dans un serveur Discord
                { "dm_permission", false },
            };
        }

        public static List<Dictionary<string, object>> CommandDefinitions()
        {
            return new List<Dictionary<string, object>>
            {
                Cmd("statut", "État des serveurs de jeu", Opt("serveur", "Un serveur en particulier", false)),
                Cmd("joueurs", "Qui est connecté", Opt("serveur", "Un serveur en particulier", false)),
                Cmd("ip", "Adresse pour rejoindre un serveur", Opt("serveur", "Le serveur", false)),
                Cmd("demarrer", "Démarrer un serveur", Opt("serveur", "Le serveur à démarrer", true)),
                Cmd("arreter", "Arrêter un serveur", Opt("serveur", "Le serveur à arrêter", true)),
                Cmd("redemarrer", "Redémarrer un serveur", Opt("serveur", "Le serveur à redémarrer", true)),
                Cmd("sauvegarder", "Faire une sauvegarde d'un serveur", Opt("serveur", "Le serveur à sauvegarder", true)),
                Cmd("dire", "Envoyer un message dans le jeu", Opt("serveur", "Le serveur", true), Opt("message", "Le message", true, false)),
                Cmd("commande", "Envoyer une commande à la console du serveur", Opt("serveur", "Le serveur", true), Opt("texte", "La commande (ex : whitelist add Steve)", true, false)),
                Cmd("aide", "Ce que le bot sait faire"),
            };
        }

        private Task RegisterCommandsAsync()
        {
            return Rest(token, HttpMethod.Put, "/applications/" + ApplicationId + "/commands", CommandDefinitions());
        }

        /// <summary>Le « compte » launcher d'un membre Discord, d'après les règles des rôles.</summary>
        public RemoteUser ResolveUser(string guildId, string userId, string userName, IEnumerable<string> memberRoles, long memberPermissions)
        {
            var roles = new HashSet<string>(memberRoles ?? Enumerable.Empty<string>());
            bool isAdmin = (memberPermissions & (PermAdministrator | PermManageGuild)) != 0;
            lock (sync)
            {
                string owner;
                if (guildOwners.TryGetValue(guildId ?? "", out owner) && owner == userId) isAdmin = true;
            }
            var rules = (app.DiscordBotRules ?? DefaultRules()).Where(r =>
                r.RoleId == Everyone || (r.RoleId == Admins && isAdmin) || roles.Contains(r.RoleId)).ToList();

            var user = new RemoteUser
            {
                Id = "discord:" + userId,
                Name = "Discord · " + userName,
                Role = RemoteRole.Viewer.ToString(),
                AllServers = false,
                Servers = new List<string>(),
            };
            var best = new Dictionary<string, RemoteRole>(StringComparer.OrdinalIgnoreCase);
            bool unrestricted = false;
            var commands = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var rule in rules)
            {
                if (rule.Role == RemoteUser.NoAccess) continue;
                RemoteRole r = Roles.Parse(rule.Role);
                if (r > RemoteRole.Admin) r = RemoteRole.Admin;   // jamais Propriétaire depuis Discord
                var servers = rule.AllServers ? local.Servers.Select(s => s.Name) : (rule.Servers ?? new List<string>());
                bool any = false;
                foreach (string s in servers)
                {
                    RemoteRole cur;
                    if (!best.TryGetValue(s, out cur) || r > cur) best[s] = r;
                    any = true;
                }
                // Seuls les rôles qui peuvent envoyer des commandes (Modérateur et plus) comptent pour la liste des commandes permises
                if (!any || r < RemoteRole.Moderator) continue;
                if (rule.AllowedCommands == null || rule.AllowedCommands.Count == 0) unrestricted = true;
                else foreach (string c in rule.AllowedCommands) commands.Add(c);
            }
            foreach (var kv in best) user.ServerRoles[kv.Key] = kv.Value.ToString();
            if (best.Count > 0) user.Role = best.Values.Max().ToString();
            if (!unrestricted) user.AllowedCommands = commands.ToList();
            return user;
        }

        private async Task HandleInteractionAsync(Dictionary<string, object> d)
        {
            int type = (int)Num(d, "type");
            string id = Json.Str(d, "id"), itoken = Json.Str(d, "token");
            string guildId = Json.Str(d, "guild_id");
            var data = Obj(d, "data");
            string command = Json.Str(data, "name");
            var member = Obj(d, "member");
            var duser = Obj(member, "user") ?? Obj(d, "user");
            string userId = Json.Str(duser, "id"), userName = Json.Str(duser, "global_name") ?? Json.Str(duser, "username") ?? "?";
            long perms;
            long.TryParse(Json.Str(member, "permissions") ?? "0", out perms);
            var memberRoles = (member != null && member.ContainsKey("roles") ? member["roles"] as IEnumerable : null)?.OfType<object>().Select(o => o.ToString()) ?? Enumerable.Empty<string>();
            var options = Items(data != null && data.ContainsKey("options") ? data["options"] : null).ToList();
            string Option(string n) => Json.Str(options.FirstOrDefault(o => Json.Str(o, "name") == n), "value");

            if (guildId == null)
            {
                if (type == 2) await Reply(id, itoken, "Utilise les commandes du bot dans ton serveur Discord.", true);
                return;
            }
            // Le bot a pu être ajouté par quelqu'un d'autre à son propre serveur Discord : il n'y répond pas
            if (!IsGuildAllowed(guildId))
            {
                if (type == 4) await Callback(id, itoken, new Dictionary<string, object> { { "type", 8 }, { "data", new Dictionary<string, object> { { "choices", new List<object>() } } } });
                else if (type == 2) await Reply(id, itoken, "⛔ Ce serveur Discord n'est pas autorisé. Le propriétaire du launcher doit l'autoriser (Paramètres → Discord).", true);
                return;
            }
            var user = ResolveUser(guildId, userId, userName, memberRoles, perms);
            var session = new RemoteSession { User = user, Address = "Discord" };
            var servers = await Visible(session);

            // Autocomplétion du nom du serveur
            if (type == 4)
            {
                var focused = options.FirstOrDefault(o => o.ContainsKey("focused") && o["focused"] is bool f && f);
                string typed = (Json.Str(focused, "value") ?? "").Trim();
                var choices = servers.Where(s => typed.Length == 0 || s.Name.IndexOf(typed, StringComparison.OrdinalIgnoreCase) >= 0)
                    .Take(25).Select(s => new Dictionary<string, object> { { "name", Truncate(s.Name + " — " + s.StateText, 100) }, { "value", Truncate(s.Name, 100) } }).ToList();
                await Callback(id, itoken, new Dictionary<string, object> { { "type", 8 }, { "data", new Dictionary<string, object> { { "choices", choices } } } });
                return;
            }
            if (type != 2) return;

            if (servers.Count == 0 && command != "aide")
            {
                await Reply(id, itoken, "Tu n'as accès à aucun serveur depuis Discord. Demande au propriétaire de te donner un rôle dans le launcher.", true);
                return;
            }

            // Serveur choisi : celui donné, ou le seul visible
            string serverName = Option("serveur");
            ServerVm target = null;
            if (!string.IsNullOrWhiteSpace(serverName))
            {
                target = servers.FirstOrDefault(s => s.Name.Equals(serverName.Trim(), StringComparison.OrdinalIgnoreCase));
                if (target == null) { await Reply(id, itoken, "Serveur « " + serverName + " » introuvable (ou pas accessible pour toi).", true); return; }
            }
            else if (servers.Count == 1) target = servers[0];

            try
            {
                switch (command)
                {
                    case "aide":
                        await Reply(id, itoken, Help(user), true);
                        return;
                    case "statut":
                        await ReplyEmbed(id, itoken, StatusEmbed(target != null ? new List<ServerVm> { target } : servers));
                        return;
                    case "joueurs":
                        await ReplyEmbed(id, itoken, PlayersEmbed(target != null ? new List<ServerVm> { target } : servers));
                        return;
                    case "ip":
                    {
                        string address = (app.DiscordBotAddress ?? "").Trim();
                        var list = target != null ? new List<ServerVm> { target } : servers;
                        // L'adresse du tunnel (si activé) passe avant l'adresse générale
                        var known = list.Where(s => s.TunnelAddress != null || address.Length > 0).ToList();
                        if (known.Count == 0) { await Reply(id, itoken, "Le propriétaire n'a pas indiqué d'adresse dans le launcher.", true); return; }
                        var lines = known.Select(s => "**" + s.Name + "** : `" + (s.TunnelAddress ?? WithPort(address, s.Port)) + "`");
                        await Reply(id, itoken, string.Join("\n", lines), false);
                        return;
                    }
                }

                if (target == null) { await Reply(id, itoken, "Précise le serveur (option « serveur »).", true); return; }

                // Droits vérifiés avant de répondre publiquement : un refus n'est visible que par la personne
                var mine = user.RoleFor(target.Name) ?? RemoteRole.Viewer;
                if (mine < RemoteRole.Moderator)
                {
                    await Reply(id, itoken, "⛔ Sur « " + target.Name + " », il faut le rôle Modérateur pour faire ça (tu es " + Roles.Label(mine) + ").", true);
                    return;
                }
                if (command == "commande" && !user.IsCommandAllowed((Option("texte") ?? "").Trim().TrimStart('/')))
                {
                    await Reply(id, itoken, "⛔ Cette commande ne t'est pas autorisée. Commandes permises : " + string.Join(", ", user.AllowedCommands) + ".", true);
                    return;
                }

                switch (command)
                {
                    case "demarrer":
                    {
                        if (target.Alive) { await Reply(id, itoken, "**" + target.Name + "** est déjà lancé.", true); return; }
                        var check = await remote.ExecuteAsync(session, Msg("checkstart", target.Name)) as StartCheckVm;
                        if (check != null && check.NeedsEula) { await Reply(id, itoken, "**" + target.Name + "** doit être démarré une première fois depuis le launcher (licence Minecraft à accepter).", true); return; }
                        if (check != null && check.MissingJava > 0) { await Reply(id, itoken, "Java " + check.MissingJava + " manque sur le PC : démarre **" + target.Name + "** une première fois depuis le launcher.", true); return; }
                        await Defer(id, itoken);
                        await remote.ExecuteAsync(session, Msg("start", target.Name));
                        await Edit(itoken, "⏳ " + userName + " démarre **" + target.Name + "**…");
                        string final = await WaitFor(session, target.Name, s => s.State == "Running", s => s.State == "Stopped" || s.State == "Crashed", TimeSpan.FromMinutes(5));
                        await Edit(itoken, final == "ok" ? "🟢 **" + target.Name + "** est en ligne (démarré par " + userName + ")."
                                         : final == "fail" ? "🔴 **" + target.Name + "** n'a pas réussi à démarrer. Regarde la console dans le launcher."
                                         : "⏳ **" + target.Name + "** démarre encore… (/statut pour suivre)");
                        return;
                    }
                    case "arreter":
                        if (!target.Alive) { await Reply(id, itoken, "**" + target.Name + "** est déjà arrêté.", true); return; }
                        await Defer(id, itoken);
                        await remote.ExecuteAsync(session, Msg("stop", target.Name));
                        await Edit(itoken, "⏹ **" + target.Name + "** est arrêté (par " + userName + ").");
                        return;
                    case "redemarrer":
                        await Defer(id, itoken);
                        await remote.ExecuteAsync(session, Msg("restart", target.Name));
                        await Edit(itoken, "🔄 **" + target.Name + "** redémarre (demandé par " + userName + ").");
                        return;
                    case "sauvegarder":
                        await Defer(id, itoken);
                        await remote.ExecuteAsync(session, Msg("backup", target.Name));
                        await Edit(itoken, "💾 Sauvegarde de **" + target.Name + "** terminée (demandée par " + userName + ").");
                        return;
                    case "dire":
                    {
                        string text = (Option("message") ?? "").Trim();
                        if (!target.Alive) { await Reply(id, itoken, "**" + target.Name + "** n'est pas lancé.", true); return; }
                        await remote.ExecuteAsync(session, new RemoteMessage { Cmd = "say", Server = target.Name, Args = new RemoteArgs { Text = "[Discord] " + userName + " : " + text } });
                        await Reply(id, itoken, "💬 Envoyé sur **" + target.Name + "** : " + text, false);
                        return;
                    }
                    case "commande":
                    {
                        string text = (Option("texte") ?? "").Trim().TrimStart('/');
                        if (!target.Alive) { await Reply(id, itoken, "**" + target.Name + "** n'est pas lancé.", true); return; }
                        await remote.ExecuteAsync(session, new RemoteMessage { Cmd = "command", Server = target.Name, Args = new RemoteArgs { Text = text } });
                        await Reply(id, itoken, "⌨ Commande envoyée à **" + target.Name + "** : `" + text.Replace("`", "'") + "`", true);
                        return;
                    }
                    default:
                        await Reply(id, itoken, "Commande inconnue.", true);
                        return;
                }
            }
            catch (InvalidOperationException ex)
            {
                // Refus (droits…) : message clair, visible seulement par la personne
                await ReplyOrEdit(id, itoken, "⛔ " + ex.Message);
            }
            catch (Exception ex)
            {
                await ReplyOrEdit(id, itoken, "❌ " + ex.Message);
            }
        }

        private readonly HashSet<string> deferred = new HashSet<string>();

        private async Task ReplyOrEdit(string id, string itoken, string text)
        {
            bool isDeferred;
            lock (deferred) isDeferred = deferred.Contains(itoken);
            if (isDeferred) await Edit(itoken, text);
            else await Reply(id, itoken, text, true);
        }

        private async Task<List<ServerVm>> Visible(RemoteSession session)
        {
            try { return ((await remote.ExecuteAsync(session, new RemoteMessage { Cmd = "list" })) as IEnumerable<ServerVm>)?.ToList() ?? new List<ServerVm>(); }
            catch { return new List<ServerVm>(); }
        }

        private async Task<string> WaitFor(RemoteSession session, string name, Func<ServerVm, bool> ok, Func<ServerVm, bool> fail, TimeSpan max)
        {
            var until = DateTime.UtcNow + max;
            await Task.Delay(1500);
            while (DateTime.UtcNow < until)
            {
                var s = (await Visible(session)).FirstOrDefault(x => x.Name == name);
                if (s == null) return "fail";
                if (ok(s)) return "ok";
                if (fail(s)) return "fail";
                await Task.Delay(2000);
            }
            return "wait";
        }

        private static RemoteMessage Msg(string cmd, string server) { return new RemoteMessage { Cmd = cmd, Server = server, Args = new RemoteArgs() }; }

        private static string Help(RemoteUser user)
        {
            var sb = new StringBuilder("**Commandes du bot**\n");
            sb.AppendLine("`/statut` — état des serveurs");
            sb.AppendLine("`/joueurs` — qui est connecté");
            sb.AppendLine("`/ip` — adresse pour rejoindre");
            var role = user.RoleValue;
            if (role >= RemoteRole.Moderator)
            {
                sb.AppendLine("`/demarrer`, `/arreter`, `/redemarrer` — gérer un serveur");
                sb.AppendLine("`/sauvegarder` — faire une sauvegarde");
                sb.AppendLine("`/dire` — message dans le jeu");
                sb.AppendLine("`/commande` — commande de console" + (user.AllowedCommands != null && user.AllowedCommands.Count > 0 ? " (permises : " + string.Join(", ", user.AllowedCommands) + ")" : ""));
            }
            sb.Append("\nTon rôle : **" + Roles.Label(role) + "**" + (user.ServerRoles.Values.Distinct().Count() > 1 ? " (selon le serveur)" : ""));
            return sb.ToString();
        }

        private static string Emoji(ServerVm s)
        {
            if (s.Sleeping) return "💤";
            switch (s.State)
            {
                case "Running": return "🟢";
                case "Starting": case "Stopping": case "Updating": return "🟡";
                case "Crashed": return "💥";
                default: return "🔴";
            }
        }

        private static Dictionary<string, object> StatusEmbed(List<ServerVm> servers)
        {
            var sb = new StringBuilder();
            foreach (var s in servers)
            {
                sb.Append(Emoji(s) + " **" + s.Name + "** — " + s.StateText);
                if (s.Alive && s.TracksPlayers) sb.Append(" · " + s.PlayerCount + " joueur" + (s.PlayerCount > 1 ? "s" : ""));
                if (s.Alive && s.UptimeSeconds > 0) sb.Append(" · depuis " + Duration(s.UptimeSeconds));
                sb.Append("\n");
            }
            bool anyUp = servers.Any(s => s.State == "Running");
            return new Dictionary<string, object>
            {
                { "title", "État des serveurs" },
                { "description", Truncate(sb.Length == 0 ? "Aucun serveur." : sb.ToString(), 4000) },
                { "color", anyUp ? 0x22C55E : 0xEF4444 },
            };
        }

        private static Dictionary<string, object> PlayersEmbed(List<ServerVm> servers)
        {
            var sb = new StringBuilder();
            foreach (var s in servers)
            {
                if (!s.Alive) { sb.Append(Emoji(s) + " **" + s.Name + "** — " + s.StateText + "\n"); continue; }
                if (!s.TracksPlayers) { sb.Append(Emoji(s) + " **" + s.Name + "** — liste des joueurs indisponible pour ce jeu\n"); continue; }
                sb.Append(Emoji(s) + " **" + s.Name + "** — " + s.PlayerCount + " joueur" + (s.PlayerCount > 1 ? "s" : ""));
                if (s.Players != null && s.Players.Count > 0) sb.Append(" : " + string.Join(", ", s.Players.Select(p => p.Replace("_", "\\_").Replace("*", "\\*"))));
                sb.Append("\n");
            }
            return new Dictionary<string, object>
            {
                { "title", "Joueurs connectés" },
                { "description", Truncate(sb.Length == 0 ? "Aucun serveur." : sb.ToString(), 4000) },
                { "color", 0x6366F1 },
            };
        }

        private static string Duration(long seconds)
        {
            var t = TimeSpan.FromSeconds(seconds);
            if (t.TotalDays >= 1) return (int)t.TotalDays + " j " + t.Hours + " h";
            if (t.TotalHours >= 1) return (int)t.TotalHours + " h " + t.Minutes.ToString("00");
            return Math.Max(1, t.Minutes) + " min";
        }

        public static string WithPort(string address, int? port)
        {
            // Pas de port ajouté si l'adresse en a déjà un, ou si c'est le port par défaut de Minecraft
            if (!port.HasValue || port.Value == 25565) return address;
            int colon = address.LastIndexOf(':');
            if (colon > 0 && colon > address.LastIndexOf(']') && address.Count(c => c == ':') == 1) return address;
            return address + ":" + port.Value;
        }

        private static string Truncate(string s, int max) { return s == null || s.Length <= max ? s : s.Substring(0, max - 1) + "…"; }

        // ───────────────────────── Réponses ─────────────────────────

        private Task Reply(string id, string itoken, string content, bool onlyForMe)
        {
            var data = new Dictionary<string, object> { { "content", Truncate(Tr.T(content), 2000) }, { "allowed_mentions", new Dictionary<string, object> { { "parse", new List<string>() } } } };
            if (onlyForMe) data["flags"] = 64;
            return Callback(id, itoken, new Dictionary<string, object> { { "type", 4 }, { "data", data } });
        }

        private Task ReplyEmbed(string id, string itoken, Dictionary<string, object> embed)
        {
            return Callback(id, itoken, new Dictionary<string, object> { { "type", 4 }, { "data", new Dictionary<string, object> { { "embeds", new List<object> { embed } } } } });
        }

        private async Task Defer(string id, string itoken)
        {
            lock (deferred) deferred.Add(itoken);
            await Callback(id, itoken, new Dictionary<string, object> { { "type", 5 } });
            // Le jeton d'une interaction vaut 15 minutes
            var ignored = Task.Delay(TimeSpan.FromMinutes(16)).ContinueWith(_ => { lock (deferred) deferred.Remove(itoken); });
        }

        private Task Edit(string itoken, string content)
        {
            return Rest(token, new HttpMethod("PATCH"), "/webhooks/" + ApplicationId + "/" + itoken + "/messages/@original",
                new Dictionary<string, object> { { "content", Truncate(Tr.T(content), 2000) }, { "allowed_mentions", new Dictionary<string, object> { { "parse", new List<string>() } } } });
        }

        private Task Callback(string id, string itoken, object body)
        {
            return Rest(token, HttpMethod.Post, "/interactions/" + id + "/" + itoken + "/callback", body);
        }

        private static async Task<object> Rest(string botToken, HttpMethod method, string path, object body)
        {
            for (int attempt = 0; ; attempt++)
            {
                using (var req = new HttpRequestMessage(method, ApiBase + path))
                {
                    req.Headers.TryAddWithoutValidation("Authorization", "Bot " + botToken);
                    req.Headers.TryAddWithoutValidation("User-Agent", "DiscordBot (https://github.com, 1.0) Launcher_Serveur");
                    if (body != null) req.Content = new StringContent(Json.Serialize(body, false), Encoding.UTF8, "application/json");
                    using (var res = await Network.Client.SendAsync(req))
                    {
                        string text = await res.Content.ReadAsStringAsync();
                        if ((int)res.StatusCode == 429 && attempt < 3)
                        {
                            double wait = 1;
                            try { wait = Convert.ToDouble(Json.ParseObject(text)["retry_after"], CultureInfo.InvariantCulture); } catch { }
                            await Task.Delay(TimeSpan.FromSeconds(Math.Min(30, Math.Max(0.2, wait))));
                            continue;
                        }
                        if (res.StatusCode == HttpStatusCode.Unauthorized) throw new InvalidOperationException("Jeton refusé par Discord : vérifie-le (onglet Bot → Reset Token).");
                        if (!res.IsSuccessStatusCode)
                        {
                            string detail = "";
                            try { detail = Json.Str(Json.ParseObject(text), "message"); } catch { }
                            throw new InvalidOperationException("Discord a répondu " + (int)res.StatusCode + (string.IsNullOrEmpty(detail) ? "" : " (" + detail + ")"));
                        }
                        return string.IsNullOrWhiteSpace(text) ? null : Json.Parse(text);
                    }
                }
            }
        }

        // ───────────────────────── Outils JSON ─────────────────────────

        private static Dictionary<string, object> Obj(Dictionary<string, object> d, string key)
        {
            object v;
            return d != null && d.TryGetValue(key, out v) ? v as Dictionary<string, object> : null;
        }

        private static IEnumerable<Dictionary<string, object>> Items(object list)
        {
            return (list as IEnumerable)?.OfType<Dictionary<string, object>>() ?? Enumerable.Empty<Dictionary<string, object>>();
        }

        private static long Num(Dictionary<string, object> d, string key)
        {
            object v;
            if (d == null || !d.TryGetValue(key, out v) || v == null) return 0;
            try { return Convert.ToInt64(v, CultureInfo.InvariantCulture); } catch { return 0; }
        }
    }
}
