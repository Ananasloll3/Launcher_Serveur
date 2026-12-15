using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using Launcher_Serveur.Core.Hosts;

namespace Launcher_Serveur.Core.Servers
{
    /// <summary>
    /// Surveille les serveurs et prévient quand quelque chose ne va pas :
    /// mémoire du PC presque pleine, serveur à court de mémoire, serveur qui rame, disque presque plein, crashs.
    /// </summary>
    public class AlertMonitor : IDisposable
    {
        private const int MaxAlerts = 200;
        private static readonly TimeSpan Cooldown = TimeSpan.FromMinutes(30);
        // Minecraft : « Can't keep up! Is the server overloaded? Running 2034ms or 40 ticks behind »
        private static readonly Regex LagLine = new Regex(@"Can't keep up!.*?Running (\d+)ms or (\d+) ticks behind", RegexOptions.Compiled);

        private readonly ServerManager manager;
        private readonly AppSettings app;
        private readonly List<AlertVm> alerts = new List<AlertVm>();
        private readonly Dictionary<string, DateTime> lastRaised = new Dictionary<string, DateTime>();
        private readonly Dictionary<string, List<DateTime>> lagTimes = new Dictionary<string, List<DateTime>>();
        /// <summary>Nombre de vérifications de suite où le TPS était bas, par serveur.</summary>
        private readonly Dictionary<string, int> lowTps = new Dictionary<string, int>();
        private readonly Dictionary<string, List<DateTime>> crashTimes = new Dictionary<string, List<DateTime>>();
        private readonly HashSet<ServerInstance> hooked = new HashSet<ServerInstance>();
        private DateTime lowMemorySince = DateTime.MaxValue;
        private DateTime lastDiskCheck = DateTime.MinValue;
        private Timer timer;
        private int nextId;

        public event Action<AlertVm> Raised;

        public AlertMonitor(ServerManager manager, AppSettings app)
        {
            this.manager = manager;
            this.app = app;
            manager.InstanceAdded += Hook;
            foreach (var s in manager.Servers) Hook(s);
            timer = new Timer(_ => Check(), null, 10000, 10000);
        }

        public List<AlertVm> Snapshot()
        {
            lock (alerts) return alerts.ToList();
        }

        public void Clear()
        {
            lock (alerts) alerts.Clear();
        }

        private void Hook(ServerInstance s)
        {
            lock (hooked) if (!hooked.Add(s)) return;
            s.LineReceived += OnLine;
            s.Notification += OnNotification;
        }

        private void OnLine(ConsoleLine line)
        {
            if (!app.AlertsEnabled || line.Text == null) return;
            string text = line.Text;
            if (text.IndexOf("Can't keep up!", StringComparison.Ordinal) >= 0 && app.AlertOnLag)
            {
                var m = LagLine.Match(ConsoleText.Strip(text));
                long ms = m.Success ? long.Parse(m.Groups[1].Value) : 0;
                int count;
                lock (lagTimes)
                {
                    List<DateTime> list;
                    if (!lagTimes.TryGetValue(line.Server.Name, out list)) lagTimes[line.Server.Name] = list = new List<DateTime>();
                    list.RemoveAll(t => (DateTime.Now - t).TotalMinutes > 5);
                    list.Add(DateTime.Now);
                    count = list.Count;
                }
                // Un gros ralentissement, ou des ralentissements répétés
                if (ms >= 5000 || count >= 3)
                    Raise(line.Server.Name, "lag", "warning", "Le serveur rame",
                        "« " + line.Server.Name + " » n'arrive pas à suivre" + (ms > 0 ? " (jusqu'à " + (ms / 1000.0).ToString("0.#") + " s de retard)" : "") +
                        ". Les joueurs voient des blocs qui réapparaissent et des monstres qui sautent.\n" +
                        "Pistes : donner plus de RAM (onglet Paramètres), baisser « view-distance » / « simulation-distance », ou retirer un mod/plugin gourmand.");
            }
            else if (text.IndexOf("OutOfMemoryError", StringComparison.Ordinal) >= 0 && app.AlertOnRam)
            {
                Raise(line.Server.Name, "oom", "critical", "Plus assez de mémoire",
                    "« " + line.Server.Name + " » a manqué de mémoire (OutOfMemoryError) : il risque de planter ou de perdre des données.\n" +
                    "Augmente la RAM maximale dans l'onglet Paramètres, ou retire des mods.");
            }
        }

        private void OnNotification(ServerInstance s, NotifyKind kind, string message)
        {
            if (!app.AlertsEnabled || kind != NotifyKind.Crashed) return;
            int count;
            lock (crashTimes)
            {
                List<DateTime> list;
                if (!crashTimes.TryGetValue(s.Name, out list)) crashTimes[s.Name] = list = new List<DateTime>();
                list.RemoveAll(t => (DateTime.Now - t).TotalMinutes > 15);
                list.Add(DateTime.Now);
                count = list.Count;
            }
            if (count >= 3)
                Raise(s.Name, "crashloop", "critical", "Crashs à répétition",
                    "« " + s.Name + " » a crashé " + count + " fois en 15 minutes. Regarde la fin de la console ou le dossier « crash-reports » : " +
                    "c'est souvent un mod incompatible, un monde abîmé, ou pas assez de RAM.");
            else
                Raise(s.Name, "crash", "warning", "Crash", message, TimeSpan.Zero);
        }

        // Toutes les 10 secondes
        private void Check()
        {
            if (!app.AlertsEnabled) return;
            try
            {
                var running = manager.Servers.Where(s => s.IsProcessAlive).ToList();

                // TPS bas pendant 30 secondes de suite (Minecraft)
                if (app.AlertOnLag)
                {
                    foreach (var s in running)
                    {
                        double? tps = s.TpsFresh;
                        int n;
                        lock (lowTps)
                        {
                            lowTps.TryGetValue(s.Name, out n);
                            n = tps.HasValue && tps.Value < 15 ? n + 1 : 0;
                            lowTps[s.Name] = n;
                        }
                        if (n == 3)
                            Raise(s.Name, "lag", "warning", "Le serveur rame",
                                "« " + s.Name + " » tourne à " + tps.Value.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + " TPS depuis 30 secondes (20 = normal). Les joueurs voient des blocs qui réapparaissent et des monstres qui sautent.\n" +
                                "Pistes : donner plus de RAM (onglet Paramètres), baisser « view-distance » / « simulation-distance », prégénérer le monde (onglet Monde), ou retirer un mod/plugin gourmand.");
                    }
                }

                // Mémoire du PC presque pleine (seulement si des serveurs tournent)
                if (app.AlertOnRam && running.Count > 0)
                {
                    long total, free;
                    if (SystemInfo.GetMemory(out total, out free) && total > 0)
                    {
                        double freePercent = free * 100.0 / total;
                        if (freePercent < app.AlertRamPercent)
                        {
                            if (lowMemorySince == DateTime.MaxValue) lowMemorySince = DateTime.Now;
                            if ((DateTime.Now - lowMemorySince).TotalSeconds >= 25)
                            {
                                var biggest = running.OrderByDescending(s => s.RamBytes).First();
                                Raise(null, "ram", "critical", "Mémoire du PC presque pleine",
                                    "Il ne reste que " + Format.Bytes(free) + " de libre sur " + Format.Bytes(total) + " (" + freePercent.ToString("0") + " %). " +
                                    "Le serveur qui en utilise le plus : « " + biggest.Name + " » (" + Format.Bytes(biggest.RamBytes) + ").\n" +
                                    "Arrête un serveur ou ferme des programmes, sinon Windows va ralentir fortement.");
                            }
                        }
                        else lowMemorySince = DateTime.MaxValue;
                    }
                }

                // Disques presque pleins (toutes les 5 minutes) : serveurs, sauvegardes, Java et extensions
                if (app.AlertOnDisk && (DateTime.Now - lastDiskCheck).TotalMinutes >= 5)
                {
                    lastDiskCheck = DateTime.Now;
                    foreach (var d in DiskUsage.Drives(app).Where(x => x.Low))
                        Raise(null, "disk|" + d.Name, "critical", "Disque presque plein",
                            "Il ne reste que " + Format.Bytes(d.Free) + " sur le disque " + d.Name + " (" + d.Uses + "). " +
                            "Les mondes et les sauvegardes risquent de ne plus pouvoir être enregistrés.\n" +
                            "Paramètres → Dossiers et sauvegardes montre ce qui prend de la place et peut supprimer les vieux logs.");
                }
            }
            catch { }
        }

        private void Raise(string server, string kind, string level, string title, string message)
        {
            Raise(server, kind, level, title, message, Cooldown);
        }

        private void Raise(string server, string kind, string level, string title, string message, TimeSpan cooldown)
        {
            // Dans la langue choisie : les alertes partent aussi en notification Windows et sur Discord
            title = Tr.T(title);
            message = Tr.T(message);
            string key = (server ?? "") + "|" + kind;
            AlertVm alert;
            lock (alerts)
            {
                DateTime last;
                if (cooldown > TimeSpan.Zero && lastRaised.TryGetValue(key, out last) && DateTime.Now - last < cooldown) return;
                lastRaised[key] = DateTime.Now;
                alert = new AlertVm
                {
                    Id = Interlocked.Increment(ref nextId),
                    Time = DateTime.Now.ToString("dd/MM HH:mm"),
                    Server = server,
                    Kind = kind,
                    Level = level,
                    Title = title,
                    Message = message,
                };
                alerts.Insert(0, alert);
                if (alerts.Count > MaxAlerts) alerts.RemoveRange(MaxAlerts, alerts.Count - MaxAlerts);
            }
            SafeEvents.Raise(Raised, alert);
        }

        /// <summary>Alerte venant d'ailleurs (copie de sauvegarde ratée…), avec la même anti-répétition.</summary>
        public void RaiseExternal(string server, string kind, string level, string title, string message)
        {
            if (app.AlertsEnabled) Raise(server, kind, level, title, message);
        }

        /// <summary>Pour les tests et l'aperçu : déclenche une alerte tout de suite.</summary>
        public void RaiseTest(string server)
        {
            Raise(server, "test", "warning", "Alerte de test", "Les alertes fonctionnent : tu seras prévenu ici, dans Windows" +
                (string.IsNullOrWhiteSpace(app.DiscordWebhook) ? "" : " et sur Discord") + ".", TimeSpan.Zero);
        }

        public void Dispose()
        {
            if (timer != null) { timer.Dispose(); timer = null; }
        }
    }

    /// <summary>Mémoire du PC.</summary>
    public static class SystemInfo
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
        private class MEMORYSTATUSEX
        {
            public uint dwLength = (uint)Marshal.SizeOf(typeof(MEMORYSTATUSEX));
            public uint dwMemoryLoad;
            public ulong ullTotalPhys, ullAvailPhys, ullTotalPageFile, ullAvailPageFile, ullTotalVirtual, ullAvailVirtual, ullAvailExtendedVirtual;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GlobalMemoryStatusEx([In, Out] MEMORYSTATUSEX buffer);

        private static readonly object cpuLock = new object();
        private static long lastIdle, lastTotal;
        private static DateTime lastSample;
        private static double lastCpu = -1;

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetSystemTimes(out long idle, out long kernel, out long user);

        /// <summary>Processeur de toute la machine depuis l'appel précédent, en % (-1 = inconnu au premier appel).</summary>
        public static double CpuPercent()
        {
            lock (cpuLock)
            {
                if ((DateTime.Now - lastSample).TotalSeconds < 0.5) return lastCpu;
                long idle = 0, total = 0;
                try
                {
                    if (OperatingSystem.IsWindows())
                    {
                        long kernel, user;
                        if (!GetSystemTimes(out idle, out kernel, out user)) return lastCpu;
                        total = kernel + user;   // le temps « kernel » comprend déjà le temps inactif
                    }
                    else if (File.Exists("/proc/stat"))
                    {
                        var parts = File.ReadLines("/proc/stat").First().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                        var n = parts.Skip(1).Select(long.Parse).ToArray();
                        idle = n[3] + (n.Length > 4 ? n[4] : 0);
                        total = n.Sum();
                    }
                    else return -1;
                }
                catch { return lastCpu; }
                if (lastTotal > 0 && total > lastTotal)
                    lastCpu = Math.Max(0, Math.Min(100, 100.0 * (1 - (double)(idle - lastIdle) / (total - lastTotal))));
                lastIdle = idle;
                lastTotal = total;
                lastSample = DateTime.Now;
                return lastCpu;
            }
        }

        public static bool GetMemory(out long total, out long free)
        {
            total = free = 0;
            try
            {
                if (OperatingSystem.IsWindows())
                {
                    var m = new MEMORYSTATUSEX();
                    if (!GlobalMemoryStatusEx(m)) return false;
                    total = (long)m.ullTotalPhys;
                    free = (long)m.ullAvailPhys;
                    return true;
                }
                if (File.Exists("/proc/meminfo"))
                {
                    foreach (string line in File.ReadAllLines("/proc/meminfo"))
                    {
                        var parts = line.Split(new[] { ' ', ':' }, StringSplitOptions.RemoveEmptyEntries);
                        if (parts.Length < 2) continue;
                        if (parts[0] == "MemTotal") total = long.Parse(parts[1]) * 1024;
                        if (parts[0] == "MemAvailable") free = long.Parse(parts[1]) * 1024;
                    }
                    return total > 0;
                }
            }
            catch { }
            return false;
        }
    }
}
