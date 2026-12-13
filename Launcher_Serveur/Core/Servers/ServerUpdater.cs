using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Launcher_Serveur.Core.Backups;
using Launcher_Serveur.Core.Games.Minecraft;
using Launcher_Serveur.Core.Hosts;
using Launcher_Serveur.Core.Java;
using Launcher_Serveur.Core.Platform;

namespace Launcher_Serveur.Core.Servers
{
    /// <summary>
    /// Mise à jour d'un serveur Minecraft (Paper, Purpur, Fabric, Vanilla) en un clic :
    /// sauvegarde, nouveau .jar, démarrage d'essai, et retour à l'ancienne version si le serveur ne démarre pas.
    /// </summary>
    public static class ServerUpdater
    {
        /// <summary>Temps maximum pour le premier démarrage (la conversion d'un gros monde peut être longue).</summary>
        public static TimeSpan StartTimeout = TimeSpan.FromMinutes(30);

        private static readonly ConcurrentDictionary<string, bool> busy = new ConcurrentDictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        private static readonly ConcurrentDictionary<string, Tuple<DateTime, List<string>>> versionCache = new ConcurrentDictionary<string, Tuple<DateTime, List<string>>>();
        private static readonly ConcurrentDictionary<string, Tuple<DateTime, ServerBuild>> buildCache = new ConcurrentDictionary<string, Tuple<DateTime, ServerBuild>>();

        private static readonly Regex Error = new Regex(@"(Exception|Error|ERROR|Incompatible|incompatible|requires|Failed to|Could not|Unsupported|crash)", RegexOptions.Compiled);

        public static bool IsBusy(ServerInstance s) { return busy.ContainsKey(s.Name); }

        // ───────────────────────── Ce qui est installé ─────────────────────────

        /// <summary>Type de serveur reconnu (Paper, Purpur, Fabric, Vanilla), ou null avec la raison.</summary>
        public static string DetectType(ServerInstance s, out string reason)
        {
            reason = null;
            if (s.Profile == null || s.Profile.Id != "minecraft-java")
            {
                reason = "La mise à jour en un clic marche pour les serveurs Minecraft Java (Paper, Purpur, Fabric, Vanilla).";
                return null;
            }
            var info = s.GetMinecraftInfo();
            string loader = info.Loader ?? "";
            switch (loader)
            {
                case "Paper": case "Purpur": case "Fabric": break;
                case "": loader = "Vanilla"; break;
                default:
                    reason = "La mise à jour automatique n'est pas encore possible pour un serveur " + loader + ". Remplace le .jar à la main (onglet Fichiers).";
                    return null;
            }
            if (string.IsNullOrEmpty(info.Version))
            {
                reason = "Le launcher n'arrive pas à savoir quelle version de Minecraft ce serveur utilise.";
                return null;
            }
            if (CurrentJar(s) == null)
            {
                reason = "Le fichier .jar du serveur est introuvable.";
                return null;
            }
            return loader;
        }

        /// <summary>Nom du .jar utilisé (dans le dossier du serveur), ou null.</summary>
        public static string CurrentJar(ServerInstance s)
        {
            var p = JarParam(s);
            if (p == null) return null;
            string v = s.GetEffectiveValue(p);
            if (string.IsNullOrWhiteSpace(v)) return null;
            string full = PathHelper.Resolve(s.WorkDir, v);
            return File.Exists(full) ? full : null;
        }

        private static Games.ProfileParameter JarParam(ServerInstance s)
        {
            return s.Profile.Parameters.FirstOrDefault(p => p.Type == "file" && (p.FilePattern ?? "").Contains(".jar"));
        }

        /// <summary>Build installée, lue dans le nom du fichier (paper-1.21.4-232.jar → 232).</summary>
        public static string CurrentBuild(string type, string jarPath)
        {
            string name = Path.GetFileName(jarPath ?? "");
            Match m;
            switch (type)
            {
                case "Paper": m = Regex.Match(name, @"^paper-.+-(\d+)\.jar$", RegexOptions.IgnoreCase); break;
                case "Purpur": m = Regex.Match(name, @"^purpur-.+-(\d+)\.jar$", RegexOptions.IgnoreCase); break;
                case "Fabric": m = Regex.Match(name, @"-loader\.(.+?)-launcher\.", RegexOptions.IgnoreCase); break;
                default: return "";
            }
            return m.Success ? m.Groups[1].Value : "";
        }

        // ───────────────────────── Ce qui est disponible ─────────────────────────

        public static async Task<VersionVm> StatusAsync(ServerInstance s)
        {
            bool unstable = s.Settings.AllowUnstable;
            var vm = new VersionVm { Busy = IsBusy(s), AllowUnstable = unstable };
            string reason;
            string type = DetectType(s, out reason);
            FillHistory(s, vm);
            if (type == null) { vm.Reason = reason; return vm; }

            var info = s.GetMinecraftInfo();
            vm.Supported = true;
            vm.Type = type;
            vm.Version = info.Version;
            vm.Build = CurrentBuild(type, CurrentJar(s));

            try
            {
                var versions = await VersionsAsync(type, unstable);
                vm.NewerVersions = versions.Where(v => IsNewer(versions, v, info.Version)).Take(40).ToList();
                vm.TestVersions = vm.NewerVersions.Where(MinecraftDownloader.IsTestVersion).ToList();
                if (type != "Vanilla" && versions.Contains(info.Version))
                {
                    var latest = await LatestAsync(type, info.Version, unstable);
                    vm.LatestBuildUnstable = latest != null && latest.Unstable;
                    if (latest != null && !string.IsNullOrEmpty(latest.Build) && latest.Build != vm.Build)
                    {
                        // Build plus récente (ou build actuelle inconnue : on propose quand même la dernière)
                        bool newer = string.IsNullOrEmpty(vm.Build) || CompareBuild(latest.Build, vm.Build) > 0;
                        if (newer) vm.LatestBuild = latest.Build;
                    }
                }
            }
            catch (Exception ex)
            {
                vm.CheckError = "Impossible de vérifier les nouvelles versions : " + ex.Message;
            }
            return vm;
        }

        private static void FillHistory(ServerInstance s, VersionVm vm)
        {
            var c = s.Settings.LastVersionChange;
            vm.Waiting = (s.Settings.WaitingAddons ?? new List<Games.Minecraft.WaitingAddon>()).ToList();
            if (c == null) return;
            vm.LastResult = c.Result;
            vm.LastFailed = c.Failed;
            if (!c.Failed && !c.RolledBack && !string.IsNullOrEmpty(c.AddonsSummary)) vm.LastAddons = c.AddonsSummary.Split('\n').ToList();
            vm.LastTime = c.Time.ToString("dd/MM HH:mm");
            if (!c.RolledBack && !c.Failed && !string.IsNullOrEmpty(c.OldJarCopy) && File.Exists(c.OldJarCopy))
            {
                vm.CanRollback = true;
                vm.RollbackTo = Describe(c.Type, c.FromVersion, c.FromBuild);
                vm.RollbackRestoresWorld = c.FromVersion != c.ToVersion && !string.IsNullOrEmpty(c.BackupZip) && File.Exists(c.BackupZip);
                vm.RollbackRestoresAddons = !string.IsNullOrEmpty(c.AddonsCopy) && Directory.Exists(c.AddonsCopy);
            }
        }

        public static string Describe(string type, string version, string build)
        {
            string text = type + " " + version;
            if (!string.IsNullOrEmpty(build)) text += type == "Fabric" ? " (loader " + build + ")" : " build " + build;
            return text;
        }

        private static async Task<List<string>> VersionsAsync(string type, bool unstable)
        {
            string key = type + (unstable ? "|test" : "");
            Tuple<DateTime, List<string>> cached;
            if (versionCache.TryGetValue(key, out cached) && DateTime.Now - cached.Item1 < TimeSpan.FromMinutes(10)) return cached.Item2;
            var list = await MinecraftDownloader.GetVersionsAsync(type, unstable);
            versionCache[key] = Tuple.Create(DateTime.Now, list);
            return list;
        }

        /// <summary>
        /// La version est-elle plus récente que l'actuelle ? Les sites donnent leurs versions de la plus récente
        /// à la plus ancienne : c'est cet ordre qui compte (les snapshots comme 25w45a n'ont pas de numéro comparable).
        /// </summary>
        private static bool IsNewer(List<string> versions, string candidate, string current)
        {
            int now = versions.IndexOf(current);
            if (now >= 0)
            {
                int i = versions.IndexOf(candidate);
                return i >= 0 && i < now;
            }
            return Compare(candidate, current) > 0;
        }

        private static async Task<ServerBuild> LatestAsync(string type, string version, bool unstable)
        {
            string key = type + "|" + version + (unstable ? "|test" : "");
            Tuple<DateTime, ServerBuild> cached;
            if (buildCache.TryGetValue(key, out cached) && DateTime.Now - cached.Item1 < TimeSpan.FromMinutes(10)) return cached.Item2;
            var b = await MinecraftDownloader.LatestBuildAsync(type, version, unstable);
            buildCache[key] = Tuple.Create(DateTime.Now, b);
            return b;
        }

        /// <summary>Compare deux versions de Minecraft (1.21.4 &lt; 1.21.10 &lt; 26.1).</summary>
        public static int Compare(string a, string b)
        {
            // « 26.4-rc-1 » vient avant « 26.4 » : on compare d'abord la partie avant le tiret
            string baseA = (a ?? "").Split('-')[0], baseB = (b ?? "").Split('-')[0];
            if (baseA == baseB && a != b) return (a ?? "").Contains("-") ? -1 : (b ?? "").Contains("-") ? 1 : 0;
            var x = Numbers(baseA); var y = Numbers(baseB);
            for (int i = 0; i < Math.Max(x.Count, y.Count); i++)
            {
                int u = i < x.Count ? x[i] : 0, v = i < y.Count ? y[i] : 0;
                if (u != v) return u.CompareTo(v);
            }
            return 0;
        }

        private static int CompareBuild(string a, string b)
        {
            int u, v;
            if (int.TryParse(a, out u) && int.TryParse(b, out v)) return u.CompareTo(v);
            return Compare(a, b);
        }

        private static List<int> Numbers(string v)
        {
            return Regex.Matches(v ?? "", @"\d+").Cast<Match>().Select(m => int.TryParse(m.Value, out int n) ? n : 0).ToList();
        }

        // ───────────────────────── Mise à jour ─────────────────────────

        /// <summary>
        /// Lance la mise à jour en arrière-plan (progression dans la console).
        /// version vide = dernière build de la version actuelle.
        /// </summary>
        public static async Task StartAsync(ServerInstance s, string version, Games.Minecraft.AddonPlanVm plan = null)
        {
            string reason;
            string type = DetectType(s, out reason);
            if (type == null) throw new InvalidOperationException(reason);
            var info = s.GetMinecraftInfo();
            bool unstable = s.Settings.AllowUnstable;
            string target = string.IsNullOrWhiteSpace(version) ? info.Version : version.Trim();
            if (target != info.Version)
            {
                List<string> versions;
                try { versions = await VersionsAsync(type, true); }
                catch (Exception ex) { throw new InvalidOperationException("Impossible de vérifier les nouvelles versions : " + ex.Message); }
                if (!IsNewer(versions, target, info.Version))
                    throw new InvalidOperationException("Revenir à une version plus ancienne de Minecraft abîmerait le monde : ce n'est pas proposé.");
                if (!unstable && MinecraftDownloader.IsTestVersion(target))
                    throw new InvalidOperationException("Minecraft " + target + " est une version de test : coche « versions bêta et de test » pour l'installer.");
            }
            if (s.BackupInProgress) throw new InvalidOperationException("Une sauvegarde est en cours, réessaie dans un instant.");
            if (s.State == ServerState.Starting || s.State == ServerState.Stopping)
                throw new InvalidOperationException("Attends que le serveur ait fini de démarrer ou de s'arrêter.");
            if (IsBusy(s)) throw new InvalidOperationException("Une mise à jour de ce serveur est déjà en cours.");

            // Vérifié tout de suite : une version sans build stable, ou un site injoignable, s'affiche directement
            ServerBuild build;
            try { build = await MinecraftDownloader.LatestBuildAsync(type, target, unstable); }
            catch (Exception ex) { throw new InvalidOperationException(ex.Message); }
            string current = CurrentBuild(type, CurrentJar(s));
            if (target == info.Version && !string.IsNullOrEmpty(build.Build) && build.Build == current)
                throw new InvalidOperationException("Le serveur est déjà à jour (" + Describe(type, target, current) + ").");

            if (!busy.TryAdd(s.Name, true)) throw new InvalidOperationException("Une mise à jour de ce serveur est déjà en cours.");
            var ignored = Task.Run(async () =>
            {
                try { await RunAsync(s, type, info.Version, target, build, plan); }
                catch (Exception ex) { s.WarnLine("Mise à jour : erreur inattendue : " + ex.Message); }
                finally { bool ignored; busy.TryRemove(s.Name, out ignored); s.SuppressAutoRestart = false; }
            });
        }

        private static async Task RunAsync(ServerInstance s, string type, string fromVersion, string toVersion, ServerBuild build, Games.Minecraft.AddonPlanVm plan)
        {
            bool wasRunning = s.IsProcessAlive;
            string oldJar = CurrentJar(s);
            string fromBuild = CurrentBuild(type, oldJar);
            s.Info("Mise à jour vers " + Describe(type, toVersion, build.Build) + "…");
            if (build.Unstable) s.WarnLine("C'est une version de test : elle peut contenir des bugs. Le monde est sauvegardé avant, et tu peux revenir en arrière.");

            // Le nouveau .jar est téléchargé à part : si le téléchargement échoue, rien n'a été touché
            string keepDir = Path.Combine(s.BackupFolder, "anciennes-versions");
            string tempDir = Path.Combine(keepDir, "telechargement");
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
            Directory.CreateDirectory(tempDir);
            string newFile;
            try { newFile = await MinecraftDownloader.DownloadAsync(build, tempDir, t => s.Info(t)); }
            catch (Exception ex) { s.WarnLine("Téléchargement impossible : " + ex.Message + ". Le serveur n'a pas été modifié."); return; }

            // Java : le nouveau Minecraft peut demander un Java plus récent, installé automatiquement
            int needJava = MinecraftInfo.JavaForVersion(toVersion);
            if (needJava > 0 && s.GetManualJava() == null && JavaLocator.FindBest(needJava) == null)
            {
                s.Info("Minecraft " + toVersion + " a besoin de Java " + needJava + " : installation…");
                try { await JavaLocator.DownloadAsync(needJava, t => s.Info(t)); }
                catch (Exception ex) { s.WarnLine("Java " + needJava + " n'a pas pu être installé : " + ex.Message + ". Le serveur n'a pas été modifié."); return; }
            }

            // Plugins/mods : bilan pour la nouvelle version de Minecraft (avant d'arrêter quoi que ce soit)
            Games.Minecraft.CompatReportVm compat = null;
            if (fromVersion != toVersion)
            {
                try
                {
                    compat = await Games.Minecraft.ModManager.CompatAsync(s, toVersion, false);
                    if (!compat.Supported || compat.Items.Count == 0) compat = null;
                    else if (compat.Error != null) { s.WarnLine(compat.Error + " Ils restent tels quels."); compat = null; }
                    else s.Info(CompatSummary(compat));
                }
                catch (Exception ex) { s.WarnLine("Vérification des plugins et mods impossible : " + ex.Message + ". Ils restent tels quels."); compat = null; }
            }

            // Arrêt propre, en prévenant les joueurs
            if (wasRunning)
            {
                if (!string.IsNullOrWhiteSpace(s.Profile.SayCommand) && s.GetPlayers().Count > 0)
                {
                    s.Say("Mise à jour du serveur : redémarrage dans 10 secondes.");
                    await Task.Delay(10000);
                }
                s.Info("Arrêt du serveur pour la mise à jour…");
                if (!await StopAndWaitAsync(s)) { s.WarnLine("Le serveur ne s'est pas arrêté : mise à jour annulée."); return; }
            }

            s.SetMaintenance(true);
            var change = new VersionChange
            {
                Time = DateTime.Now, Type = type,
                FromVersion = fromVersion, FromBuild = fromBuild, ToVersion = toVersion, ToBuild = build.Build,
                OldJar = Path.GetFileName(oldJar),
                OldJarValue = s.GetValue(JarParam(s).Key) ?? "",
                NewJar = newFile,
            };
            try
            {
                // 1. Sauvegarde du monde
                s.Info("Sauvegarde du monde avant la mise à jour…");
                var paths = s.Profile.BackupPaths.Select(b => PathHelper.Resolve(s.WorkDir, s.Expand(b))).ToList();
                string root = paths.Count == 0 ? s.Folder : s.WorkDir;
                change.BackupZip = await Task.Run(() => BackupManager.CreateBackup(root, paths, s.BackupFolder, s.Settings.BackupKeepCount + 1, t => s.Info(t)));

                // 2. L'ancien .jar est gardé de côté, le nouveau prend sa place
                string stamp = DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss", System.Globalization.CultureInfo.InvariantCulture);
                string oldDir = Path.Combine(keepDir, stamp);
                Directory.CreateDirectory(oldDir);
                change.OldJarCopy = Path.Combine(oldDir, change.OldJar);
                File.Move(oldJar, change.OldJarCopy);
                string newPath = Path.Combine(Path.GetDirectoryName(oldJar), newFile);
                if (File.Exists(newPath)) File.Delete(newPath);
                File.Move(Path.Combine(tempDir, newFile), newPath);
                s.Settings.Values[JarParam(s).Key] = newFile;

                // 3. Plugins/mods : copie de côté, puis versions pour la nouvelle version de Minecraft
                if (compat != null)
                {
                    change.AddonFolder = Games.Minecraft.ModManager.AddonFolder(s);
                    change.AddonsCopy = Games.Minecraft.ModManager.Snapshot(s, oldDir);
                    var waiting = await Games.Minecraft.ModManager.ApplyPlanAsync(s, compat, plan, t => s.Info(t), t => s.WarnLine(t));
                    var list = s.Settings.WaitingAddons ?? (s.Settings.WaitingAddons = new List<Games.Minecraft.WaitingAddon>());
                    list.RemoveAll(w => waiting.Any(x => string.Equals(x.FileName, w.FileName, StringComparison.OrdinalIgnoreCase)));
                    list.AddRange(waiting);
                    change.AddonsSummary = PlanSummary(compat, plan, waiting.Count);
                }
                change.Result = "Mise à jour en cours…";
                s.Settings.LastVersionChange = change;
                s.SaveSettings();
                s.InvalidateCache();
                PruneOldVersions(keepDir);
            }
            catch (Exception ex)
            {
                s.WarnLine("Mise à jour impossible : " + ex.Message);
                RestoreJar(s, change);
                change.Failed = true;
                change.RolledBack = true;
                change.Result = "Échec de la mise à jour : " + ex.Message + ". Rien n'a changé.";
                s.Settings.LastVersionChange = change;
                s.SaveSettings();
                s.SetMaintenance(false);
                if (wasRunning) await s.StartAsync();
                return;
            }
            finally
            {
                try { Directory.Delete(tempDir, true); } catch { }
            }

            // 3. Démarrage d'essai
            string target = Describe(type, toVersion, build.Build);
            s.Info("Démarrage d'essai avec " + target + "…");
            s.SetMaintenance(false);
            var recent = new List<string>();
            Action<ConsoleLine> watch = l => { lock (recent) { recent.Add(l.Text ?? ""); if (recent.Count > 60) recent.RemoveAt(0); } };
            s.LineReceived += watch;
            string failure;
            try
            {
                s.SuppressAutoRestart = true;
                failure = await TryStartAsync(s);
            }
            finally { s.LineReceived -= watch; }

            if (failure == null)
            {
                change.Result = "Mise à jour réussie : " + Describe(type, fromVersion, fromBuild) + " → " + target + ".";
                s.Settings.LastVersionChange = change;
                s.SaveSettings();
                s.Info(change.Result);
                if (!string.IsNullOrEmpty(change.AddonsSummary)) foreach (string l in change.AddonsSummary.Split('\n')) s.Info(l);
                s.Announce(NotifyKind.Info, s.Name + " : " + change.Result);
                if (!wasRunning)
                {
                    s.Info("Le serveur était arrêté avant la mise à jour : il est arrêté à nouveau.");
                    await StopAndWaitAsync(s);
                }
                return;
            }

            // 4. Échec : retour à l'ancienne version
            string details;
            lock (recent) details = string.Join("\n", recent.Where(l => Error.IsMatch(ConsoleText.Strip(l))).Select(ConsoleText.Strip).Distinct().Take(4));
            s.WarnLine("La nouvelle version n'a pas démarré (" + failure + ") : retour à l'ancienne version…");
            if (s.IsProcessAlive) await StopAndWaitAsync(s, true);
            s.SetMaintenance(true);
            string restoreError = await UndoAsync(s, change, change.FromVersion != change.ToVersion);
            s.SetMaintenance(false);
            change.Failed = true;
            change.RolledBack = true;
            change.Result = "Échec de la mise à jour vers " + target + " : " + failure + ".\n" +
                (restoreError == null ? "Le serveur est revenu à " + Describe(type, fromVersion, fromBuild) + "." : "Retour arrière incomplet : " + restoreError) +
                (details.Length > 0 ? "\n" + details : "");
            s.Settings.LastVersionChange = change;
            s.SaveSettings();
            s.WarnLine(change.Result);
            s.Announce(NotifyKind.Crashed, s.Name + " : la mise à jour vers " + target + " a échoué, retour à l'ancienne version.");
            s.SuppressAutoRestart = false;
            if (wasRunning && restoreError == null) await s.StartAsync();
        }

        /// <summary>Démarre et attend « Done ». Retourne null si tout va bien, sinon la raison de l'échec.</summary>
        private static async Task<string> TryStartAsync(ServerInstance s)
        {
            await s.StartAsync();
            var until = DateTime.Now + StartTimeout;
            bool seenAlive = false;
            while (DateTime.Now < until)
            {
                await Task.Delay(500);
                if (s.State == ServerState.Running) return null;
                if (s.IsProcessAlive) { seenAlive = true; continue; }
                if (s.State == ServerState.Crashed) return "le serveur a planté au démarrage";
                if (s.State == ServerState.Stopped) return seenAlive ? "le serveur s'est arrêté au démarrage" : "le serveur n'a pas pu être lancé";
            }
            return "le serveur n'a pas fini de démarrer après " + (int)StartTimeout.TotalMinutes + " minutes";
        }

        public static async Task<bool> StopAndWaitAsync(ServerInstance s, bool forceAfterTimeout = false)
        {
            if (!s.IsProcessAlive) return true;
            s.Stop();
            var until = DateTime.Now.AddSeconds(Math.Max(30, s.Profile.StopTimeoutSeconds) + 30);
            while (DateTime.Now < until)
            {
                if (!s.IsProcessAlive) { await Task.Delay(300); return true; }
                await Task.Delay(500);
            }
            if (!forceAfterTimeout) return !s.IsProcessAlive;
            s.Kill();
            for (int i = 0; i < 40 && s.IsProcessAlive; i++) await Task.Delay(250);
            return !s.IsProcessAlive;
        }

        private static string CompatSummary(Games.Minecraft.CompatReportVm r)
        {
            bool plugins = r.Kind == "plugin";
            int total = r.Items.Count, up = r.Count("update"), ok = r.Count("ok"), none = r.Count("none"), manual = r.Count("manual");
            return plugins
                ? "Plugins pour Minecraft " + r.Target + " : à mettre à jour " + up + ", déjà compatibles " + ok + ", sans version pour l'instant " + none + ", à vérifier toi-même " + manual + "."
                : "Mods pour Minecraft " + r.Target + " : à mettre à jour " + up + ", déjà compatibles " + ok + ", sans version pour l'instant " + none + ", à vérifier toi-même " + manual + ".";
        }

        private static string PlanSummary(Games.Minecraft.CompatReportVm r, Games.Minecraft.AddonPlanVm plan, int disabled)
        {
            bool plugins = r.Kind == "plugin";
            int up = (plan == null || plan.UpdateAddons) ? r.Items.Count(i => i.Status == "update" && (plan == null || !plan.Actions.TryGetValue(i.FileName, out var a) || a != "keep")) : 0;
            var lines = new List<string>();
            if (up == 1) lines.Add(plugins ? "1 plugin mis à jour." : "1 mod mis à jour.");
            else if (up > 1) lines.Add(plugins ? up + " plugins mis à jour." : up + " mods mis à jour.");
            if (disabled == 1) lines.Add(plugins ? "1 plugin désactivé en attendant une version compatible." : "1 mod désactivé en attendant une version compatible.");
            else if (disabled > 1) lines.Add(plugins ? disabled + " plugins désactivés en attendant une version compatible." : disabled + " mods désactivés en attendant une version compatible.");
            return lines.Count == 0 ? null : string.Join("\n", lines);
        }

        private static void RestoreJar(ServerInstance s, VersionChange c)
        {
            string dir = s.WorkDir;
            // Plugins/mods d'avant la mise à jour
            if (!string.IsNullOrEmpty(c.AddonsCopy) && Directory.Exists(c.AddonsCopy))
            {
                Games.Minecraft.ModManager.RestoreSnapshot(c.AddonsCopy, c.AddonFolder);
                try { Directory.Delete(c.AddonsCopy, true); } catch { }
                // Ceux désactivés par cette mise à jour ne sont plus en attente
                s.Settings.WaitingAddons?.RemoveAll(w => w.GameVersion == c.ToVersion);
            }
            if (!string.IsNullOrEmpty(c.OldJarCopy) && File.Exists(c.OldJarCopy))
            {
                string back = Path.Combine(dir, c.OldJar);
                if (File.Exists(back)) File.Delete(back);
                File.Move(c.OldJarCopy, back);
                try { Directory.Delete(Path.GetDirectoryName(c.OldJarCopy)); } catch { }
            }
            if (!string.IsNullOrEmpty(c.NewJar) && c.NewJar != c.OldJar)
            {
                string fresh = Path.Combine(dir, c.NewJar);
                try { if (File.Exists(fresh)) File.Delete(fresh); } catch { }
            }
            var p = JarParam(s);
            if (string.IsNullOrEmpty(c.OldJarValue)) s.Settings.Values.Remove(p.Key);
            else s.Settings.Values[p.Key] = c.OldJarValue;
            s.SaveSettings();
            s.InvalidateCache();
        }

        /// <summary>Remet l'ancien .jar, et le monde d'avant si demandé. Retourne null si tout s'est bien passé.</summary>
        private static async Task<string> UndoAsync(ServerInstance s, VersionChange c, bool restoreWorld)
        {
            try { RestoreJar(s, c); }
            catch (Exception ex) { return "l'ancien .jar n'a pas pu être remis (" + ex.Message + ")."; }
            if (!restoreWorld) return null;
            if (string.IsNullOrEmpty(c.BackupZip) || !File.Exists(c.BackupZip)) return "la sauvegarde du monde d'avant la mise à jour est introuvable.";
            try
            {
                s.Info("Remise du monde d'avant la mise à jour…");
                var paths = s.Profile.BackupPaths.Select(b => PathHelper.Resolve(s.WorkDir, s.Expand(b))).ToList();
                string root = paths.Count == 0 ? s.Folder : s.WorkDir;
                var mapping = BackupManager.BuildMapping(root, paths);
                await Task.Run(() => BackupManager.Restore(c.BackupZip, mapping, paths.Count > 0, t => s.Info(t)));
                return null;
            }
            catch (Exception ex) { return "le monde n'a pas pu être remis (" + ex.Message + ")."; }
        }

        /// <summary>Retour manuel à la version d'avant la dernière mise à jour.</summary>
        public static void Rollback(ServerInstance s)
        {
            var c = s.Settings.LastVersionChange;
            if (c == null || c.RolledBack || c.Failed || string.IsNullOrEmpty(c.OldJarCopy) || !File.Exists(c.OldJarCopy))
                throw new InvalidOperationException("Il n'y a pas de mise à jour à annuler.");
            if (s.State == ServerState.Starting || s.State == ServerState.Stopping)
                throw new InvalidOperationException("Attends que le serveur ait fini de démarrer ou de s'arrêter.");
            if (!busy.TryAdd(s.Name, true)) throw new InvalidOperationException("Une mise à jour de ce serveur est déjà en cours.");
            Task.Run(async () =>
            {
                try
                {
                    bool wasRunning = s.IsProcessAlive;
                    if (wasRunning)
                    {
                        if (!string.IsNullOrWhiteSpace(s.Profile.SayCommand) && s.GetPlayers().Count > 0)
                        {
                            s.Say("Retour à l'ancienne version du serveur : redémarrage dans 10 secondes.");
                            await Task.Delay(10000);
                        }
                        if (!await StopAndWaitAsync(s)) { s.WarnLine("Le serveur ne s'est pas arrêté : retour arrière annulé."); return; }
                    }
                    s.SetMaintenance(true);
                    bool world = c.FromVersion != c.ToVersion;
                    string from = Describe(c.Type, c.FromVersion, c.FromBuild);
                    s.Info("Retour à " + from + "…");
                    string error = await UndoAsync(s, c, world);
                    s.SetMaintenance(false);
                    c.RolledBack = true;
                    c.Result = error == null ? "Retour à " + from + " fait." : "Retour arrière incomplet : " + error;
                    s.Settings.LastVersionChange = c;
                    s.SaveSettings();
                    if (error == null) s.Info(c.Result); else s.WarnLine(c.Result);
                    if (wasRunning && error == null) await s.StartAsync();
                }
                catch (Exception ex) { s.WarnLine("Retour arrière : erreur inattendue : " + ex.Message); }
                finally { bool ignored; busy.TryRemove(s.Name, out ignored); if (s.State == ServerState.Updating) s.SetMaintenance(false); }
            });
        }

        /// <summary>Garde les 3 dernières anciennes versions.</summary>
        private static void PruneOldVersions(string keepDir)
        {
            try
            {
                var dirs = new DirectoryInfo(keepDir).GetDirectories().Where(d => d.Name != "telechargement").OrderByDescending(d => d.Name).Skip(3);
                foreach (var d in dirs) { try { d.Delete(true); } catch { } }
            }
            catch { }
        }
    }
}
