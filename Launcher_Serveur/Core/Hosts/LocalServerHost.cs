using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Launcher_Serveur.Core.Hosts
{
    /// <summary>
    /// Les serveurs de ce PC. Utilisé par l'interface locale (rôle Propriétaire) et par l'accès à distance
    /// (RemoteHost appelle les mêmes méthodes, avec le rôle de la personne connectée).
    /// </summary>
    public class LocalServerHost : IServerHost
    {
        private readonly ServerManager manager;
        private readonly RemoteStore store;
        private readonly HashSet<ServerInstance> hooked = new HashSet<ServerInstance>();

        /// <summary>Serveur d'accès à distance (pour les invitations et la liste des personnes connectées).</summary>
        public RemoteHost Remote { get; set; }

        public event Action<string> Changed;
        public event Action<string, LineVm> Line;
        public event Action<AlertVm> Alert;

        private AlertMonitor alerts;
        /// <summary>Surveillance des alertes (créée par la fenêtre principale).</summary>
        public AlertMonitor Alerts
        {
            get { return alerts; }
            set
            {
                alerts = value;
                if (alerts != null) alerts.Raised += a => SafeEvents.Raise(Alert, a);
            }
        }

        public Task<List<AlertVm>> AlertsAsync()
        {
            return Task.FromResult(alerts != null ? alerts.Snapshot() : new List<AlertVm>());
        }

        /// <summary>Le premier calcul du processeur a besoin de deux mesures.</summary>
        private static double FirstCpu()
        {
            double cpu = SystemInfo.CpuPercent();
            if (cpu >= 0) return cpu;
            System.Threading.Thread.Sleep(700);
            return SystemInfo.CpuPercent();
        }

        public Task<MachineVm> MachineAsync()
        {
            return Task.Run(() =>
            {
                var vm = new MachineVm
                {
                    Cpu = FirstCpu(),
                    Os = System.Runtime.InteropServices.RuntimeInformation.OSDescription,
                    Version = Core.Updates.UpdateService.CurrentVersion,
                };
                long total, free;
                if (SystemInfo.GetMemory(out total, out free)) { vm.RamTotal = total; vm.RamUsed = total - free; }
                try
                {
                    var drives = DiskUsage.Drives(manager.App);
                    if (drives.Count > 0)
                    {
                        var worst = drives.OrderBy(d => d.Free).First();
                        vm.DiskFree = worst.Free;
                        vm.DiskLow = drives.Any(d => d.Low);
                    }
                }
                catch { }
                foreach (var s in manager.Servers)
                {
                    vm.Servers++;
                    if (s.IsProcessAlive) { vm.Running++; vm.Players += s.GetPlayers().Count; }
                }
                return vm;
            });
        }

        /// <summary>Alertes visibles par une personne à distance : ses serveurs, et celles du PC à partir d'Admin.</summary>
        public static bool CanSeeAlert(RemoteUser user, AlertVm a)
        {
            return a.Server == null ? user.RoleValue >= RemoteRole.Admin : user.CanAccess(a.Server);
        }
        /// <summary>Événements importants (démarrage, crash, joueurs…) pour Discord et les notifications.</summary>
        public event Action<ServerInstance, NotifyKind, string> Notification;

        public LocalServerHost(ServerManager manager, RemoteStore store)
        {
            this.manager = manager;
            this.store = store;
            Pregen = new Games.Minecraft.PregenManager(manager);
            waitingTimer = new System.Threading.Timer(_ => { var ignored = CheckWaitingAddonsAsync(); }, null, TimeSpan.FromMinutes(2), TimeSpan.FromHours(3));
            manager.InstanceAdded += Hook;
            manager.ListChanged += () => RaiseChanged(null);
            manager.StatsUpdated += () =>
            {
                foreach (var s in manager.Servers.Where(x => x.IsProcessAlive)) RaiseChanged(s.Name);
            };
            foreach (var s in manager.Servers) Hook(s);
        }

        public ServerManager Manager { get { return manager; } }
        public RemoteStore Store { get { return store; } }

        public string Id { get { return "local"; } }
        public string Title { get { return "Ce PC"; } }
        public bool IsRemote { get { return false; } }
        public RemoteRole Role { get { return RemoteRole.Owner; } }
        public bool Connected { get { return true; } }

        private void Hook(ServerInstance s)
        {
            lock (hooked) if (!hooked.Add(s)) return;
            s.LineReceived += l => { var h = Line; if (h != null) SafeEvents.Raise(h, s.Name, new LineVm { Text = l.Text, Kind = l.Kind }); };
            s.StateChanged += x => RaiseChanged(x.Name);
            s.PlayersChanged += x => RaiseChanged(x.Name);
            s.Notification += (x, k, m) => SafeEvents.Raise(Notification, x, k, m);
        }

        private void RaiseChanged(string name)
        {
            cachedServers = null;
            SafeEvents.Raise(Changed, name);
        }

        private ServerInstance Get(string name)
        {
            var s = manager.Find(name);
            if (s == null) throw new InvalidOperationException("Serveur introuvable : " + name);
            return s;
        }

        public ServerInstance GetInstance(string name) { return manager.Find(name); }

        /// <summary>Prévient l'interface qu'un serveur a changé (ex : adresse du tunnel).</summary>
        public void Touch(string name) { RaiseChanged(name); }

        // ───────────────────────── Lecture ─────────────────────────

        // La liste est demandée plusieurs fois par affichage (barre latérale, accueil, page…) : on la garde un court instant
        private volatile List<ServerVm> cachedServers;
        private long cachedAt;

        public IReadOnlyList<ServerVm> Servers
        {
            get
            {
                var list = cachedServers;
                long now = Environment.TickCount64;
                if (list != null && now - Interlocked.Read(ref cachedAt) < 400) return list;
                list = manager.Servers.Select(Summary).ToList();
                Interlocked.Exchange(ref cachedAt, now);
                cachedServers = list;
                return list;
            }
        }

        public Task RefreshAsync()
        {
            manager.Scan();
            return Task.CompletedTask;
        }

        public static ServerVm Summary(ServerInstance s)
        {
            return new ServerVm
            {
                Name = s.Name,
                Game = s.Profile.Name,
                ProfileId = s.Profile.Id,
                State = s.Sleeping ? "Sleeping" : s.State.ToString(),
                StateText = s.Sleeping ? "En veille" : ServerInstance.StateText(s.State),
                Sleeping = s.Sleeping,
                Icon = ServerIcons.GetDataUrl(s),
                Cpu = Math.Round(s.CpuPercent, 1),
                Ram = s.RamBytes,
                Tps = s.TpsFresh.HasValue ? Math.Round(s.TpsFresh.Value, 1) : (double?)null,
                Mspt = s.MsptFresh.HasValue ? Math.Round(s.MsptFresh.Value, 1) : (double?)null,
                PlayerCount = s.GetPlayerCount(),
                Players = s.GetPlayers(),
                TracksPlayers = s.TracksPlayers,
                Port = s.GetPort(),
                UptimeSeconds = s.StartTime.HasValue ? (long)(DateTime.Now - s.StartTime.Value).TotalSeconds : 0,
                Alive = s.IsProcessAlive,
                Active = s.IsActive,
                BackupInProgress = s.BackupInProgress,
                CanUpdate = s.CanUpdate(),
                NeedsEula = s.Profile.HasEula && s.NeedsEulaAcceptance(),
                HasSay = !string.IsNullOrWhiteSpace(s.Profile.SayCommand),
                LastBackup = s.LastBackup.HasValue ? s.LastBackup.Value.ToString("HH:mm") : null,
                TunnelAddress = s.Settings.Tunnel != null && s.Settings.Tunnel.Enabled ? s.Settings.Tunnel.Address : null,
            };
        }

        public Task<DetailsVm> GetDetailsAsync(string server)
        {
            // Hors du fil de l'interface : la recherche de Java peut encore tourner juste après le lancement
            var s = Get(server);
            return Task.Run(() => Details(s, RemoteRole.Owner));
        }

        private static bool IsSecret(string key)
        {
            return key.IndexOf("password", StringComparison.OrdinalIgnoreCase) >= 0 || key.IndexOf("token", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>Détails d'un serveur, filtrés selon le rôle (mots de passe masqués, config cachée…).</summary>
        public DetailsVm Details(ServerInstance s, RemoteRole role)
        {
            bool admin = role >= RemoteRole.Admin;
            var d = new DetailsVm
            {
                Summary = Summary(s),
                ProfileId = s.Settings.ProfileId,
                DetectedProfileName = s.DetectedProfile.Name,
                Profiles = manager.Profiles.Profiles.Select(p => new ChoiceVm { Value = p.Id, Label = p.Name }).ToList(),
                ExtraArgs = s.Settings.ExtraArguments,
                LaunchInfo = admin ? s.DescribeLaunch() : "",
                CommandLine = admin ? s.GetCommandLinePreview() : "",
                QuickCommands = s.Profile.QuickCommands.Select(q => new CommandVm { Label = q.Label, Command = s.Expand(q.Command) }).ToList(),
                PlayerActions = s.Profile.PlayerCommands.Select(q => q.Label).ToList(),
                CommandHints = role >= RemoteRole.Moderator ? CommandHints.For(s) : new List<CommandVm>(),
                PlayersInfo = PlayersInfo(s),
                ConfigFiles = admin ? s.GetConfigFiles().Select(f => RelativeName(s, f)).ToList() : new List<string>(),
                SteamAppId = s.Profile.SteamAppId,
                SteamBranch = s.Settings.SteamBranch,
                Folder = role == RemoteRole.Owner ? s.Folder : null,
            };
            if (admin)
            {
                long total, free;
                Core.Servers.SystemInfo.GetMemory(out total, out free);
                int ram;
                d.Limits = new LimitsVm
                {
                    CpuPercent = s.Settings.CpuLimitPercent,
                    MemoryMb = s.Settings.MemoryLimitMb,
                    Cores = ProcessLimits.Cores,
                    MachineMemoryMb = total / (1024 * 1024),
                    JavaRamMb = s.Profile.UsesJava && int.TryParse(s.GetValue("RamMax"), out ram) ? ram : 0,
                    Unavailable = ProcessLimits.Unavailable(),
                    LastError = s.LimitsError,
                    Active = s.LimitsActive,
                };
            }
            d.MinecraftWorld = IsMcJava(s);
            if (s.CanWake)
            {
                var ctx = ModManager.GetContext(s);
                d.AddonLabel = ctx.Supported ? ctx.Label : "Mods";
            }
            else if (Games.Workshop.WorkshopManager.Unsupported(s) == null)
                d.WorkshopLabel = s.Profile.Workshop.Kind == "ark-curseforge" ? "Mods" : "Workshop";

            foreach (var p in s.Profile.Parameters)
            {
                string value = s.GetValue(p.Key);
                bool secret = IsSecret(p.Key);
                var vm = new ParamVm
                {
                    Key = p.Key,
                    Label = p.Label,
                    Type = p.Type,
                    Description = p.Description ?? "",
                    Secret = secret,
                    Value = secret && !admin ? (string.IsNullOrEmpty(value) ? "" : "••••••") : value,
                };
                switch (p.Type)
                {
                    case "file":
                    {
                        string auto = PathHelper.PickBestFile(s.WorkDir, p.FilePattern);
                        vm.Choices.Add(new ChoiceVm { Value = "", Label = "(automatique" + (auto.Length > 0 ? " → " + auto : "") + ")" });
                        foreach (string f in PathHelper.FindFiles(s.WorkDir, p.FilePattern)) vm.Choices.Add(new ChoiceVm { Value = f, Label = f });
                        if (string.IsNullOrEmpty(value)) vm.Hint = auto.Length > 0 ? "Automatique → " + auto : "Aucun fichier trouvé !";
                        break;
                    }
                    case "java":
                    {
                        var auto = s.GetAutoJava();
                        vm.Choices.Add(new ChoiceVm { Value = "", Label = "(automatique" + (auto != null ? " → " + auto.ShortDisplay : "") + ")" });
                        foreach (var j in JavaLocator.GetAll()) vm.Choices.Add(new ChoiceVm { Value = j.Path, Label = j.Display });
                        if (string.IsNullOrEmpty(value)) vm.Hint = auto != null ? "Automatique → " + auto.ShortDisplay : "Aucun Java compatible trouvé (il sera proposé au démarrage)";
                        break;
                    }
                    case "choice":
                        foreach (string c in p.Choices) vm.Choices.Add(new ChoiceVm { Value = c, Label = string.IsNullOrEmpty(c) ? "(aucun)" : c });
                        break;
                }
                if (!string.IsNullOrEmpty(vm.Value) && vm.Choices.Count > 0 && !vm.Choices.Any(c => c.Value == vm.Value))
                    vm.Choices.Add(new ChoiceVm { Value = vm.Value, Label = vm.Value });
                d.Params.Add(vm);
            }

            var st = s.Settings;
            d.Auto = new AutoVm
            {
                AutoStart = st.AutoStart,
                AutoRestart = st.AutoRestartOnCrash,
                ScheduledRestart = st.ScheduledRestartEnabled,
                ScheduledHours = st.ScheduledRestartHours,
                AutoBackup = st.AutoBackupEnabled,
                BackupMinutes = st.AutoBackupMinutes,
                BackupKeep = st.BackupKeepCount,
                UpdateBeforeStart = st.UpdateBeforeStart,
                NextRestart = s.NextScheduledRestart.HasValue ? s.NextScheduledRestart.Value.ToString("HH:mm") : null,
                NextBackup = s.NextBackup.HasValue ? s.NextBackup.Value.ToString("HH:mm") : null,
                IdleStop = st.IdleStopEnabled,
                IdleMinutes = st.IdleStopMinutes,
                WakeOnConnect = st.WakeOnConnect,
                IdleAvailable = s.TracksPlayers,
                WakeAvailable = s.CanWake,
                IdleStopAt = s.IdleStopAt.HasValue ? s.IdleStopAt.Value.ToString("HH:mm") : null,
                Sleeping = s.Sleeping,
                SleepError = s.SleepError,
            };

            if (admin)
            {
                var paths = s.Profile.BackupPaths.Select(b => s.Expand(b)).ToList();
                d.BackupInfo = "Contenu sauvegardé : " + (paths.Count == 0 ? "tout le dossier du serveur" : string.Join(", ", paths)) +
                               (role == RemoteRole.Owner ? "\nDestination : " + s.BackupFolder : "");
            }
            return d;
        }

        private static string RelativeName(ServerInstance s, string file)
        {
            string root = s.WorkDir.TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
            return file.StartsWith(root, StringComparison.OrdinalIgnoreCase) ? file.Substring(root.Length) : Path.GetFileName(file);
        }

        private static string PlayersInfo(ServerInstance s)
        {
            if (!s.TracksPlayers)
                return "La liste des joueurs n'est pas disponible pour ce jeu (il n'indique pas les connexions et n'a pas de console à distance).";
            if (s.Profile.Rcon != null && !string.IsNullOrWhiteSpace(s.Profile.Rcon.PlayerListCommand))
                return "Liste mise à jour toutes les " + s.Profile.Rcon.PollSeconds + " s via la console à distance (RCON, port " + s.GetRconPort() + ").";
            if (!string.IsNullOrWhiteSpace(s.Profile.PlayerCountPattern) && string.IsNullOrWhiteSpace(s.Profile.PlayerLeavePattern))
                return "Ce jeu donne le nombre de joueurs et les arrivées, mais pas les départs : les noms affichés sont approximatifs.";
            return "Liste mise à jour en direct depuis la console du serveur.";
        }

        public Task<List<LineVm>> SubscribeAsync(string server)
        {
            return Task.FromResult(Lines(Get(server), 1500));
        }

        public static List<LineVm> Lines(ServerInstance s, int max)
        {
            return s.GetLogSnapshot(max).Select(raw =>
            {
                string text;
                var kind = ServerInstance.DecodeKind(raw, out text);
                return new LineVm { Text = text, Kind = kind };
            }).ToList();
        }

        public Task UnsubscribeAsync(string server) { return Task.CompletedTask; }

        public Task<List<StatVm>> StatsAsync(string server)
        {
            return Task.FromResult(Get(server).GetStatHistory().Select(x => new StatVm { Cpu = x.Cpu, Ram = x.Ram, Tps = x.Tps }).ToList());
        }

        // ───────────────────────── Actions ─────────────────────────

        public Task<StartCheckVm> CheckStartAsync(string server)
        {
            var s = Get(server);
            var check = new StartCheckVm { NeedsEula = s.NeedsEulaAcceptance(), MissingJava = s.MissingJavaVersion() };
            if (check.MissingJava > 0)
                check.JavaReason = (s.Profile.JavaVersionSource == "minecraft" ? s.GetMinecraftInfo().Describe() : "Ce serveur") + " a besoin de Java " + check.MissingJava;
            check.Warnings = s.PreStartWarnings();
            return Task.FromResult(check);
        }

        public async Task StartAsync(string server, bool acceptEula, bool downloadJava)
        {
            var s = Get(server);
            if (s.IsActive) throw new InvalidOperationException("Le serveur est déjà lancé.");
            if (acceptEula && s.NeedsEulaAcceptance()) s.AcceptEula();
            if (downloadJava)
            {
                int java = s.MissingJavaVersion();
                if (java > 0)
                {
                    await JavaLocator.DownloadAsync(java, s.Info);
                    s.InvalidateCache();
                }
            }
            await s.StartAsync();
        }

        public Task StopAsync(string server) { Get(server).Stop(); return Task.CompletedTask; }
        public Task RestartAsync(string server) { Get(server).Restart(); return Task.CompletedTask; }
        public Task KillAsync(string server) { Get(server).Kill(); return Task.CompletedTask; }

        public Task BackupAsync(string server)
        {
            var ignored = Get(server).BackupAsync();
            return Task.CompletedTask;
        }

        public Task UpdateAsync(string server)
        {
            var s = Get(server);
            if (s.IsActive) throw new InvalidOperationException("Arrête le serveur avant de le mettre à jour.");
            if (!s.CanUpdate()) throw new InvalidOperationException("Ce jeu ne se met pas à jour via SteamCMD.");
            var ignored = s.UpdateAsync();
            return Task.CompletedTask;
        }

        public async Task<VersionVm> VersionAsync(string server)
        {
            var s = Get(server);
            // Plugins/mods en attente : vérifiés au plus une fois par heure quand on regarde la carte
            if (s.Settings.WaitingAddons != null && s.Settings.WaitingAddons.Any(w => !w.Available && DateTime.Now - w.LastCheck > TimeSpan.FromHours(1)))
            {
                try { await Games.Minecraft.ModManager.CheckWaitingAsync(s); } catch { }
            }
            return await ServerUpdater.StatusAsync(s);
        }

        public Task UpgradeAsync(string server, string version, Games.Minecraft.AddonPlanVm plan = null)
        {
            return ServerUpdater.StartAsync(Get(server), version, plan);
        }

        public async Task<Games.Minecraft.CompatReportVm> AddonCompatAsync(string server, string version)
        {
            var s = Get(server);
            if (string.IsNullOrWhiteSpace(version)) throw new InvalidOperationException("Choisis une version.");
            return await Games.Minecraft.ModManager.CompatAsync(s, version.Trim());
        }

        public async Task<string> WaitingAddonAsync(string server, string fileName, string action)
        {
            var s = Get(server);
            string result;
            if (action == "resume") result = await Games.Minecraft.ModManager.ResumeWaitingAsync(s, fileName, s.Info);
            else { Games.Minecraft.ModManager.ForgetWaiting(s, fileName); result = null; }
            RaiseChanged(s.Name);
            return result;
        }

        /// <summary>Toutes les 3 heures : les plugins/mods désactivés à une mise à jour ont-ils enfin une version compatible ?</summary>
        private async Task CheckWaitingAddonsAsync()
        {
            List<ServerInstance> all;
            try { all = manager.Servers.ToList(); } catch { return; }
            foreach (var s in all)
            {
                if (s.Settings.WaitingAddons == null || s.Settings.WaitingAddons.Count == 0) continue;
                try
                {
                    var found = await Games.Minecraft.ModManager.CheckWaitingAsync(s);
                    foreach (var w in found.Where(w => !w.Notified))
                    {
                        w.Notified = true;
                        s.Announce(NotifyKind.Info, s.Name + " : " + w.Title + " a maintenant une version pour Minecraft " + w.GameVersion + ". Tu peux la réactiver dans Paramètres → Version.");
                    }
                    if (found.Count > 0) { s.SaveSettings(); RaiseChanged(s.Name); }
                }
                catch { }
            }
        }


        public Task RollbackVersionAsync(string server)
        {
            ServerUpdater.Rollback(Get(server));
            return Task.CompletedTask;
        }

        public Task<VersionVm> SetUnstableAsync(string server, bool allow)
        {
            var s = Get(server);
            s.Settings.AllowUnstable = allow;
            s.SaveSettings();
            return ServerUpdater.StatusAsync(s);
        }

        public Task<DetailsVm> SetSteamBranchAsync(string server, string branch)
        {
            var s = Get(server);
            branch = (branch ?? "").Trim();
            if (branch.Length > 0 && !System.Text.RegularExpressions.Regex.IsMatch(branch, @"^[A-Za-z0-9._-]{1,64}$"))
                throw new InvalidOperationException("Nom de branche invalide : seulement des lettres, chiffres, points, tirets et « _ ».");
            s.Settings.SteamBranch = branch.Length == 0 ? null : branch;
            s.SaveSettings();
            return GetDetailsAsync(server);
        }

        public Task<DetailsVm> SetLimitsAsync(string server, int cpuPercent, int memoryMb)
        {
            var s = Get(server);
            if (cpuPercent < 0 || cpuPercent > 100) throw new InvalidOperationException("La limite du processeur doit être entre 0 et 100 %.");
            if (memoryMb != 0 && memoryMb < 256) throw new InvalidOperationException("La limite de mémoire doit être d'au moins 256 Mo (0 = sans limite).");
            s.Settings.CpuLimitPercent = cpuPercent;
            s.Settings.MemoryLimitMb = memoryMb;
            s.SaveSettings();
            return GetDetailsAsync(server);
        }

        // ───────────────────────── Monde Minecraft ─────────────────────────

        public Games.Minecraft.PregenManager Pregen { get; }
        private readonly System.Threading.Timer waitingTimer;

        private static bool IsMcJava(ServerInstance s)
        {
            return s.Profile.UsesJava && string.Equals(s.Profile.JavaVersionSource, "minecraft", StringComparison.OrdinalIgnoreCase);
        }

        private ServerInstance MinecraftJava(string server)
        {
            var s = Get(server);
            if (!IsMcJava(s)) throw new InvalidOperationException("Disponible seulement pour les serveurs Minecraft Java.");
            return s;
        }

        public Task<Games.Minecraft.WorldInfoVm> WorldInfoAsync(string server)
        {
            var s = MinecraftJava(server);
            return Task.Run(() => Games.Minecraft.ZoneRestore.Info(s));
        }

        public async Task<List<Games.Minecraft.PlayerPosVm>> PlayerPositionsAsync(string server)
        {
            var s = MinecraftJava(server);
            var list = await Games.Minecraft.ZoneRestore.PlayerPositionsAsync(s);
            foreach (var p in list) p.Dimension = Games.Minecraft.ZoneRestore.DimensionFor(s, p.Dimension);
            return list;
        }

        public Task<Games.Minecraft.ZonePreviewVm> ZonePreviewAsync(string server, string backup, Games.Minecraft.ZoneVm zone)
        {
            var s = MinecraftJava(server);
            return Task.Run(() => Games.Minecraft.ZoneRestore.Preview(s, backup, zone));
        }

        private readonly HashSet<string> zoneBusy = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        private async Task<string> WithServerStopped(ServerInstance s, string stopping, string warning, Func<string> work)
        {
            lock (zoneBusy) if (!zoneBusy.Add(s.Name)) throw new InvalidOperationException("Une restauration de zone est déjà en cours sur ce serveur.");
            try
            {
                if (s.BackupInProgress) throw new InvalidOperationException("Une sauvegarde est en cours, réessaie dans un instant.");
                bool wasRunning = s.IsProcessAlive;
                if (wasRunning)
                {
                    s.Info(stopping);
                    s.Say(warning);
                    await Task.Delay(10000);
                    if (!await ServerUpdater.StopAndWaitAsync(s, true)) throw new InvalidOperationException("Le serveur ne s'est pas arrêté.");
                }
                string result;
                try { result = await Task.Run(work); }
                finally
                {
                    if (wasRunning) { var ignored = Task.Run(async () => { try { await s.StartAsync(); } catch (Exception ex) { s.Info("Redémarrage impossible : " + ex.Message); } }); }
                }
                RaiseChanged(s.Name);
                return result;
            }
            finally { lock (zoneBusy) zoneBusy.Remove(s.Name); }
        }

        public Task<string> ZoneRestoreAsync(string server, string backup, Games.Minecraft.ZoneVm zone)
        {
            var s = MinecraftJava(server);
            return WithServerStopped(s, "Restauration d'une zone du monde : arrêt du serveur dans 10 secondes…",
                "Une zone du monde va être restaurée : redémarrage du serveur dans 10 secondes.", () =>
            {
                int n = Games.Minecraft.ZoneRestore.Restore(s, backup, zone, s.Info);
                return n + " chunks remis comme dans la sauvegarde.";
            });
        }

        public Task<string> ZoneUndoAsync(string server)
        {
            var s = MinecraftJava(server);
            return WithServerStopped(s, "Annulation de la restauration de zone : arrêt du serveur dans 10 secondes…",
                "Une zone du monde va être remise comme avant : redémarrage du serveur dans 10 secondes.", () =>
            {
                Games.Minecraft.ZoneRestore.Undo(s, s.Info);
                return "La zone est revenue comme avant la restauration.";
            });
        }

        public Task<Games.Minecraft.PregenVm> PregenStatusAsync(string server)
        {
            var s = Get(server);
            return Task.Run(() => Pregen.Status(s));
        }

        public async Task<string> PregenAsync(string server, string action, Games.Minecraft.PregenRequestVm request = null)
        {
            var s = Get(server);
            string result;
            switch (action)
            {
                case "install": result = await Task.Run(() => Pregen.InstallAsync(s, s.Info)); break;
                case "start": result = Pregen.Start(s, request); break;
                case "pause": result = Pregen.Pause(s); break;
                case "resume": result = Pregen.Resume(s); break;
                case "cancel": result = Pregen.Cancel(s); break;
                case "empty-on": result = Pregen.SetOnlyWhenEmpty(s, true); break;
                case "empty-off": result = Pregen.SetOnlyWhenEmpty(s, false); break;
                default: throw new InvalidOperationException("Action inconnue.");
            }
            RaiseChanged(s.Name);
            return result;
        }

        public Task CommandAsync(string server, string text)
        {
            text = (text ?? "").Trim();
            if (text.Length == 0) throw new InvalidOperationException("Commande vide.");
            Get(server).SendCommand(text);
            return Task.CompletedTask;
        }

        public Task SayAsync(string server, string text)
        {
            var s = Get(server);
            if (string.IsNullOrWhiteSpace(s.Profile.SayCommand)) throw new InvalidOperationException("Ce jeu n'a pas de commande d'annonce.");
            if (string.IsNullOrWhiteSpace(text)) throw new InvalidOperationException("Message vide.");
            s.Say(text.Trim());
            return Task.CompletedTask;
        }

        public Task PlayerActionAsync(string server, string action, string player)
        {
            var s = Get(server);
            var cmd = s.Profile.PlayerCommands.FirstOrDefault(c => c.Label == action);
            if (cmd == null) throw new InvalidOperationException("Action inconnue.");
            player = (player ?? "").Trim();
            if (player.Length == 0 || player.Length > 64 || player.IndexOfAny(new[] { '\n', '\r', '"' }) >= 0)
                throw new InvalidOperationException("Nom de joueur invalide.");
            if (!s.IsProcessAlive) throw new InvalidOperationException("Le serveur n'est pas lancé.");
            s.SendCommand(cmd.Command.Replace("{player}", player));
            return Task.CompletedTask;
        }

        // ───────────────────────── Réglages ─────────────────────────

        public Task<DetailsVm> SetProfileAsync(string server, string profileId)
        {
            var s = Get(server);
            if (s.IsActive) throw new InvalidOperationException("Arrête le serveur avant de changer de jeu.");
            manager.SetProfile(s, profileId);
            RaiseChanged(s.Name);
            return GetDetailsAsync(server);
        }

        public Task<DetailsVm> SetParamAsync(string server, string key, string value)
        {
            var s = Get(server);
            var p = s.Profile.FindParameter(key ?? "");
            if (p == null) throw new InvalidOperationException("Paramètre inconnu.");
            value = value ?? "";
            if (value.Length > 2000 || value.IndexOfAny(new[] { '\n', '\r' }) >= 0) throw new InvalidOperationException("Valeur invalide.");
            s.Settings.Values[p.Key] = value;
            s.SaveSettings();
            s.InvalidateCache();
            RaiseChanged(s.Name);
            return GetDetailsAsync(server);
        }

        public Task<DetailsVm> SetExtraAsync(string server, string value)
        {
            var s = Get(server);
            value = value ?? "";
            if (value.Length > 2000 || value.IndexOfAny(new[] { '\n', '\r' }) >= 0) throw new InvalidOperationException("Valeur invalide.");
            s.Settings.ExtraArguments = value;
            s.SaveSettings();
            return GetDetailsAsync(server);
        }

        public Task<DetailsVm> ResetParamsAsync(string server)
        {
            var s = Get(server);
            s.Settings.Values.Clear();
            s.Settings.ExtraArguments = "";
            s.SaveSettings();
            s.InvalidateCache();
            return GetDetailsAsync(server);
        }

        public Task<DetailsVm> SetAutoAsync(string server, AutoVm a)
        {
            var s = Get(server);
            var st = s.Settings;
            st.AutoStart = a.AutoStart;
            st.AutoRestartOnCrash = a.AutoRestart;
            st.ScheduledRestartEnabled = a.ScheduledRestart;
            st.ScheduledRestartHours = Math.Max(1, Math.Min(168, a.ScheduledHours));
            st.AutoBackupEnabled = a.AutoBackup;
            st.AutoBackupMinutes = Math.Max(5, Math.Min(10080, a.BackupMinutes));
            st.BackupKeepCount = Math.Max(1, Math.Min(1000, a.BackupKeep));
            st.UpdateBeforeStart = a.UpdateBeforeStart;
            st.IdleStopEnabled = a.IdleStop && s.TracksPlayers;
            st.IdleStopMinutes = Math.Max(1, Math.Min(1440, a.IdleMinutes));
            st.WakeOnConnect = a.WakeOnConnect && s.CanWake;
            s.SaveSettings();
            s.ResetSchedules();
            s.UpdateSleep();
            return GetDetailsAsync(server);
        }

        public Task<string> ReadConfigAsync(string server, int index)
        {
            var files = Get(server).GetConfigFiles();
            if (index < 0 || index >= files.Count) throw new InvalidOperationException("Fichier introuvable.");
            if (new FileInfo(files[index]).Length > 2 * 1024 * 1024) throw new InvalidOperationException("Fichier trop gros pour être modifié ici.");
            return Task.FromResult(File.ReadAllText(files[index]).Replace("\r\n", "\n"));
        }

        public Task WriteConfigAsync(string server, int index, string text)
        {
            // Seuls les fichiers de config connus du profil sont modifiables : jamais un chemin libre
            var s = Get(server);
            var files = s.GetConfigFiles();
            if (index < 0 || index >= files.Count || text == null) throw new InvalidOperationException("Fichier introuvable.");
            byte[] raw = File.ReadAllBytes(files[index]);
            bool bom = raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF;
            bool crlf = Encoding.UTF8.GetString(raw).Contains("\r\n");
            text = text.Replace("\r\n", "\n");
            if (crlf) text = text.Replace("\n", "\r\n");
            File.WriteAllText(files[index], text, new UTF8Encoding(bom));
            s.InvalidateCache();
            return Task.CompletedTask;
        }

        public Task<List<BackupVm>> BackupsAsync(string server)
        {
            return Task.FromResult(Get(server).ListBackups().Select(f => new BackupVm
            {
                Name = f.Name,
                Date = f.CreationTime.ToString("dddd dd/MM/yyyy  HH:mm:ss"),
                Size = f.Length,
            }).ToList());
        }

        public Task RestoreAsync(string server, string file)
        {
            var s = Get(server);
            var backup = s.ListBackups().FirstOrDefault(f => f.Name == file);
            if (backup == null) throw new InvalidOperationException("Sauvegarde introuvable.");
            if (s.IsActive) throw new InvalidOperationException("Arrête le serveur avant de restaurer une sauvegarde.");
            var ignored = s.RestoreBackupAsync(backup.FullName);
            return Task.CompletedTask;
        }

        public Task DeleteBackupAsync(string server, string file)
        {
            var backup = Get(server).ListBackups().FirstOrDefault(f => f.Name == file);
            if (backup == null) throw new InvalidOperationException("Sauvegarde introuvable.");
            backup.Delete();
            return Task.CompletedTask;
        }

        public Task SetIconAsync(string server, string pngBase64)
        {
            var s = Get(server);
            ServerIcons.Set(s, string.IsNullOrEmpty(pngBase64) ? null : Convert.FromBase64String(pngBase64));
            RaiseChanged(s.Name);
            return Task.CompletedTask;
        }

        // ───────────────────────── Mods et plugins ─────────────────────────

        public Task<AddonsVm> AddonsAsync(string server, bool checkUpdates)
        {
            // Calcul des empreintes des fichiers : hors du fil de l'interface
            var s = Get(server);
            return Task.Run(() => ModManager.ListAsync(s, checkUpdates));
        }

        public Task<AddonSearchPageVm> SearchAddonsAsync(string server, string query, int offset, string source = null)
        {
            var s = Get(server);
            return Task.Run(() => ModManager.SearchAsync(s, (query ?? "").Trim(), offset, source ?? AddonSources.Modrinth));
        }

        public async Task<string> InstallAddonAsync(string server, string projectId, string source = null)
        {
            var s = Get(server);
            if (string.IsNullOrWhiteSpace(projectId)) throw new InvalidOperationException("Projet inconnu.");
            var done = await Task.Run(() => ModManager.InstallAsync(s, projectId.Trim(), s.Info, source ?? AddonSources.Modrinth));
            RaiseChanged(server);
            return done.Count == 0 ? "Déjà installé." :
                   "Installé : " + string.Join(", ", done) + (s.IsActive ? ". Redémarre le serveur pour l'activer." : ".");
        }

        public Task SetAddonEnabledAsync(string server, string file, bool enabled)
        {
            ModManager.SetEnabled(Get(server), file, enabled);
            return Task.CompletedTask;
        }

        public Task DeleteAddonAsync(string server, string file)
        {
            ModManager.Delete(Get(server), file);
            return Task.CompletedTask;
        }

        public async Task<string> UpdateAddonsAsync(string server, string file)
        {
            var s = Get(server);
            var done = await Task.Run(() => ModManager.UpdateAsync(s, string.IsNullOrEmpty(file) ? null : file, s.Info));
            return done.Count == 0 ? "Rien à mettre à jour." :
                   done.Count + " mis à jour : " + string.Join(", ", done) + (s.IsActive ? ". Redémarre le serveur pour appliquer." : ".");
        }

        // ───────────────────────── Mods Workshop / CurseForge ─────────────────────────

        public Task<Games.Workshop.WorkshopVm> WorkshopAsync(string server)
        {
            return Task.FromResult(Games.Workshop.WorkshopManager.Get(Get(server)));
        }

        public async Task<string> WorkshopAddAsync(string server, string text)
        {
            var s = Get(server);
            string result = await Task.Run(() => Games.Workshop.WorkshopManager.AddAsync(s, text, s.Info));
            RaiseChanged(server);
            return result;
        }

        public Task<List<Games.Workshop.WorkshopItemVm>> WorkshopSearchAsync(string server, string query, int page)
        {
            var s = Get(server);
            return Task.Run(() => Games.Workshop.WorkshopManager.SearchAsync(s, query, page));
        }

        public Task<string> WorkshopSetAsync(string server, List<Games.Workshop.WorkshopItemVm> items)
        {
            var s = Get(server);
            return Task.Run(() => Games.Workshop.WorkshopManager.SetAsync(s, items, s.Info));
        }

        public Task<string> WorkshopRefreshAsync(string server)
        {
            var s = Get(server);
            return Task.Run(() => Games.Workshop.WorkshopManager.RefreshAsync(s, s.Info));
        }

        // ───────────────────────── Fichiers ─────────────────────────

        private FileExplorer Files(string server) { return new FileExplorer(Get(server).Folder); }

        public Task<FolderVm> FilesAsync(string server, string path)
        {
            var explorer = Files(server);
            var s = Get(server);
            // Un dossier avec beaucoup de fichiers (monde, logs…) ne doit pas figer l'interface
            return Task.Run(() =>
            {
                var vm = explorer.List(path);
                vm.ServerRunning = s.IsProcessAlive;
                return vm;
            });
        }

        public Task<string> ReadFileAsync(string server, string path) { return Task.FromResult(Files(server).ReadText(path)); }

        public Task WriteFileAsync(string server, string path, string text) { return WriteFileAs(server, path, text, true); }

        public Task WriteFileAs(string server, string path, string text, bool owner)
        {
            Files(server).WriteText(path, text, owner);
            Get(server).InvalidateCache();
            return Task.CompletedTask;
        }

        public Task<string> NewFolderAsync(string server, string parent, string name) { return Task.FromResult(Files(server).CreateFolder(parent, name)); }
        public Task<string> NewFileAsync(string server, string parent, string name) { return NewFileAs(server, parent, name, true); }
        public Task<string> NewFileAs(string server, string parent, string name, bool owner) { return Task.FromResult(Files(server).CreateFile(parent, name, owner)); }
        public Task<string> RenameFileAsync(string server, string path, string newName) { return RenameFileAs(server, path, newName, true); }
        public Task<string> RenameFileAs(string server, string path, string newName, bool owner) { return Task.FromResult(Files(server).Rename(path, newName, owner)); }

        public Task DeleteFileAsync(string server, string path)
        {
            Files(server).Delete(path);
            Get(server).InvalidateCache();
            return Task.CompletedTask;
        }

        public const int ChunkSize = 512 * 1024;

        public Task UploadAsync(string server, string path, Stream source, long length, Action<long> progress)
        {
            return UploadAs(server, path, source, true, progress);
        }

        public async Task UploadAs(string server, string path, Stream source, bool owner, Action<long> progress)
        {
            var files = Files(server);
            var buffer = new byte[ChunkSize];
            long offset = 0;
            try
            {
                while (true)
                {
                    int read = 0;
                    while (read < buffer.Length)
                    {
                        int n = await source.ReadAsync(buffer, read, buffer.Length - read);
                        if (n <= 0) break;
                        read += n;
                    }
                    bool last = read < buffer.Length;
                    var chunk = new byte[read];
                    Array.Copy(buffer, chunk, read);
                    files.WriteChunk(path, offset, chunk, last, owner);
                    offset += read;
                    if (progress != null) progress(offset);
                    if (last) break;
                }
            }
            catch
            {
                files.CancelUpload(path);
                throw;
            }
        }

        public async Task DownloadAsync(string server, string path, Stream target, Action<long, long> progress)
        {
            var files = Files(server);
            long length = files.Length(path), offset = 0;
            while (offset < length)
            {
                var chunk = files.ReadChunk(path, offset, ChunkSize);
                if (chunk.Length == 0) break;
                await target.WriteAsync(chunk, 0, chunk.Length);
                offset += chunk.Length;
                if (progress != null) progress(offset, length);
            }
        }

        // ───────────────────────── Personnes autorisées ─────────────────────────

        public Task<UsersVm> UsersAsync()
        {
            var online = new HashSet<string>(Remote != null ? Remote.GetSessions().Select(x => x.User.Id) : Enumerable.Empty<string>());
            return Task.FromResult(new UsersVm
            {
                Users = store.Snapshot().OrderByDescending(u => u.RoleValue).ThenBy(u => u.Name).Select(u => new UserVm
                {
                    Id = u.Id,
                    Name = u.Name,
                    Role = u.Role,
                    AllServers = u.AllServers,
                    Servers = u.Servers.ToList(),
                    ServerRoles = new Dictionary<string, string>(u.ServerRoles ?? new Dictionary<string, string>()),
                    AllowedCommands = (u.AllowedCommands ?? new List<string>()).ToList(),
                    LastSeen = u.LastSeen.HasValue ? u.LastSeen.Value.ToString("dd/MM/yyyy HH:mm") : "jamais",
                    LastAddress = u.LastAddress,
                    Online = online.Contains(u.Id),
                    TwoFactor = Core.Remote.TwoFactor.IsSetUp(u),
                    TwoFactorRequired = Core.Remote.TwoFactor.Required(u, manager.App),
                    RecoveryLeft = u.RecoveryHashes != null ? u.RecoveryHashes.Count : 0,
                }).ToList(),
                ServerNames = manager.Servers.Select(x => x.Name).ToList(),
            });
        }

        public Task<string> CreateUserAsync(string name, RemoteRole role, bool allServers, List<string> servers, Dictionary<string, string> serverRoles = null, List<string> allowedCommands = null)
        {
            return CreateUserAs("Propriétaire (ce PC)", name, role, allServers, servers, serverRoles, allowedCommands);
        }

        /// <summary>Nettoie les exceptions par serveur et la liste de commandes reçues de l'interface.</summary>
        private static void ApplyFineRights(RemoteUser user, Dictionary<string, string> serverRoles, List<string> allowedCommands)
        {
            user.ServerRoles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in serverRoles ?? new Dictionary<string, string>())
            {
                if (string.IsNullOrWhiteSpace(kv.Key)) continue;
                if (kv.Value == RemoteUser.NoAccess) user.ServerRoles[kv.Key] = RemoteUser.NoAccess;
                else
                {
                    var r = Roles.Parse(kv.Value);
                    user.ServerRoles[kv.Key] = (r > RemoteRole.Admin ? RemoteRole.Admin : r).ToString();
                }
            }
            user.AllowedCommands = (allowedCommands ?? new List<string>())
                .Select(c => (c ?? "").Trim().TrimStart('/')).Where(c => c.Length > 0 && c.Length <= 60)
                .Distinct(StringComparer.OrdinalIgnoreCase).Take(100).ToList();
        }

        private static bool HasAnyServer(RemoteUser u)
        {
            return u.RoleValue == RemoteRole.Owner || u.AllServers || (u.Servers != null && u.Servers.Count > 0)
                   || (u.ServerRoles != null && u.ServerRoles.Values.Any(v => v != RemoteUser.NoAccess));
        }

        public async Task<string> CreateUserAs(string actor, string name, RemoteRole role, bool allServers, List<string> servers,
            Dictionary<string, string> serverRoles = null, List<string> allowedCommands = null)
        {
            name = (name ?? "").Trim();
            if (name.Length == 0 || name.Length > 40) throw new InvalidOperationException("Nom invalide.");
            var user = new RemoteUser { Name = name, Role = role.ToString(), AllServers = allServers, Servers = servers ?? new List<string>() };
            ApplyFineRights(user, serverRoles, allowedCommands);
            if (!HasAnyServer(user)) throw new InvalidOperationException("Choisis au moins un serveur.");
            string token = store.AddUser(user);
            Audit(actor + " a invité " + user.Name + " (" + Roles.Label(role) + ").");
            return await CreateCode(user, token);
        }

        public Task SetUserAsync(string userId, RemoteRole role, bool allServers, List<string> servers, Dictionary<string, string> serverRoles = null, List<string> allowedCommands = null)
        {
            return SetUserAs("Propriétaire (ce PC)", null, userId, role, allServers, servers, serverRoles, allowedCommands);
        }

        public Task SetUserAs(string actor, string actorId, string userId, RemoteRole role, bool allServers, List<string> servers,
            Dictionary<string, string> serverRoles = null, List<string> allowedCommands = null)
        {
            var u = store.Find(userId);
            if (u == null) throw new InvalidOperationException("Personne introuvable.");
            if (u.Id == actorId) throw new InvalidOperationException("Tu ne peux pas changer tes propres droits.");
            var test = new RemoteUser { Role = role.ToString(), AllServers = allServers, Servers = servers ?? new List<string>() };
            ApplyFineRights(test, serverRoles, allowedCommands);
            if (!HasAnyServer(test)) throw new InvalidOperationException("Choisis au moins un serveur.");
            u.Role = role.ToString();
            u.AllServers = allServers;
            u.Servers = servers ?? new List<string>();
            u.ServerRoles = test.ServerRoles;
            u.AllowedCommands = test.AllowedCommands;
            store.Save();
            Audit(actor + " a changé les droits de " + u.Name + " → " + Roles.Label(role) + ".");
            RaiseChanged(null);
            return Task.CompletedTask;
        }

        public Task DeleteUserAsync(string userId)
        {
            return DeleteUserAs("Propriétaire (ce PC)", null, userId);
        }

        public Task DeleteUserAs(string actor, string actorId, string userId)
        {
            if (userId == actorId) throw new InvalidOperationException("Tu ne peux pas te retirer toi-même.");
            var u = store.Find(userId);
            if (u == null || !store.Remove(userId)) throw new InvalidOperationException("Personne introuvable.");
            if (Remote != null) Remote.Disconnect(userId);
            Audit(actor + " a retiré l'accès de " + u.Name + ".");
            return Task.CompletedTask;
        }

        public Task<string> RegenerateCodeAsync(string userId)
        {
            return RegenerateCodeAs("Propriétaire (ce PC)", null, userId);
        }

        public Task ResetTwoFactorAsync(string userId) { return ResetTwoFactorAs("Propriétaire (ce PC)", userId); }

        public Task ResetTwoFactorAs(string actor, string userId)
        {
            var u = store.Find(userId);
            if (u == null) throw new InvalidOperationException("Personne introuvable.");
            Core.Remote.TwoFactor.Reset(u);
            store.Save();
            Audit(actor + " a réinitialisé la double authentification de " + u.Name + " (elle la remettra en place à sa prochaine connexion à l'interface web).");
            return Task.CompletedTask;
        }

        public async Task<string> RegenerateCodeAs(string actor, string actorId, string userId)
        {
            var u = store.Find(userId);
            if (u == null) throw new InvalidOperationException("Personne introuvable.");
            string token = store.RegenerateToken(u.Id);
            if (Remote != null && u.Id != actorId) Remote.Disconnect(u.Id);
            Audit(actor + " a généré un nouveau code pour " + u.Name + " (l'ancien ne marche plus).");
            return await CreateCode(u, token);
        }

        private Task<string> CreateCode(RemoteUser user, string token)
        {
            if (Remote == null) throw new InvalidOperationException("Accès à distance indisponible.");
            return Remote.CreateInviteCode(user, token);
        }

        private void Audit(string text)
        {
            if (Remote != null) Remote.Log(text);
        }
    }
}
