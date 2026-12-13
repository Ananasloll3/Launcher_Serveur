using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;

namespace Launcher_Serveur.Linux
{
    /// <summary>Les commandes « lsrv » côté terminal.</summary>
    public static class Commands
    {
        public const string Help = @"lsrv — launcher de serveurs de jeux, sans écran

Utilisation : lsrv <commande> [serveur] [options]
Le nom du serveur peut être raccourci (« surv » pour « Survie »), et omis s'il n'y en a qu'un.

Launcher
  status              État de lsrv et des serveurs (commande par défaut)
  run                 Lancer lsrv dans ce terminal (Ctrl+C pour l'arrêter)
  up                  Lancer lsrv en arrière-plan
  down                Arrêter lsrv (les serveurs sont arrêtés proprement)
  link                Lien et QR code pour ouvrir l'interface dans un navigateur

Serveurs
  ls                  Liste des serveurs
  start <serveur>     Démarrer
  stop <serveur>      Arrêter proprement (--all : tous les serveurs)
  restart <serveur>   Redémarrer
  kill <serveur>      Arrêt forcé (sans sauvegarde du monde)
  console <serveur>   Console en direct : tape des commandes, Ctrl+C pour sortir
  logs <serveur>      Dernières lignes de la console (-n 100, -f pour suivre)
  send <serveur> <commande…>   Envoyer une commande au serveur
  backup <serveur>    Faire une sauvegarde maintenant
  upgrade <serveur>   Versions disponibles (Minecraft : Paper, Purpur, Fabric, Vanilla)
                        upgrade <serveur> build        dernière build de la même version
                        upgrade <serveur> <version>    autre version de Minecraft (ex : 1.21.10)
                        upgrade <serveur> undo         revenir à la version d'avant
                        upgrade <serveur> beta on|off  proposer aussi les versions bêta et de test
                      Le monde est sauvegardé avant ; si le serveur ne démarre pas, retour automatique.
  limit <serveur>     Limites de processeur et de mémoire (limit <serveur> cpu 50 ram 4096 | off)
  zone <serveur>      Remet une zone du monde comme dans une sauvegarde (Minecraft Java)
  pregen <serveur>    Prégénère le monde quand personne ne joue (Minecraft Java, avec Chunky)
  disk                Place libre et place prise par chaque serveur (disk clean : vieux logs)

Autres machines
  invite <nom> [rôle]  Code pour gérer cette machine depuis un autre launcher
                        rôles : viewer, moderator, admin (par défaut), owner
  2fa                 Double authentification de l'interface web (qui l'a activée)
                        2fa reset <nom>   téléphone perdu : la refaire à la prochaine connexion
                        2fa on|off        la demander (ou non) aux Admin et Propriétaires

Réglages
  root [dossier]      Voir ou changer le dossier des serveurs
  port [numéro]       Voir ou changer le port de l'interface web
  cert                Vrai certificat HTTPS (Let's Encrypt) : plus d'avertissement dans le navigateur
                        cert duckdns <nom> <jeton>   adresse gratuite xxx.duckdns.org
                        cert domain <domaine>        ton propre domaine (port 80 ouvert)
                        cert renew | cert off
  version             Version de lsrv

Extensions
  ext                 Extensions installées
  ext available       Catalogue des extensions
  ext install <id>    Installer (id du catalogue, lien GitHub ou fichier .lsx)
  ext update [id]     Mettre à jour
  ext remove <id>     Supprimer          (ext enable / ext disable / ext restart <id>)

Options
  -y, --yes           Répondre oui aux questions (EULA de Minecraft, téléchargement de Java…)

Exemples
  lsrv link
  lsrv start survie
  lsrv send survie say Redémarrage dans 5 minutes
  lsrv logs survie -f";

        // ───────── Lancement en arrière-plan ─────────

        public static int Up()
        {
            if (ControlClient.IsDaemonRunning()) { Out.Ok("lsrv est déjà en marche."); return Status(true); }
            if (SystemdInstalled())
            {
                Out.Line("lsrv est installé comme service. Pour le lancer :");
                Out.Line("  sudo systemctl start lsrv");
                return 1;
            }
            Directory.CreateDirectory(AppSettings.AppDataFolder);
            string log = Path.Combine(AppSettings.AppDataFolder, "lsrv.log");
            string exe = Environment.ProcessPath;
            // Entrées/sorties détachées du terminal : lsrv écrit dans son journal
            var psi = new ProcessStartInfo
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            };
            if (Os.Windows)
            {
                psi.FileName = exe;
            }
            else
            {
                // Détaché du terminal : lsrv continue quand on ferme la session SSH
                psi.FileName = "setsid";
                psi.ArgumentList.Add(exe);
            }
            psi.ArgumentList.Add("run");
            psi.ArgumentList.Add("--log");
            psi.ArgumentList.Add(log);
            try
            {
                var child = Process.Start(psi);
                child.StandardInput.Close();
                child.StandardOutput.Close();
                child.StandardError.Close();
            }
            catch (Exception ex) { Out.Error("Impossible de lancer lsrv : " + ex.Message); return 1; }

            Console.Write("Démarrage de lsrv");
            for (int i = 0; i < 60; i++)
            {
                Thread.Sleep(500);
                if (i % 2 == 1) Console.Write(".");
                if (ControlClient.IsDaemonRunning())
                {
                    Console.WriteLine();
                    Out.Ok("lsrv est en marche. Journal : " + log);
                    return Status(true);
                }
            }
            Console.WriteLine();
            Out.Error("lsrv n'a pas démarré. Regarde le journal : " + log);
            return 1;
        }

        private static bool SystemdInstalled()
        {
            return !Os.Windows && File.Exists("/etc/systemd/system/lsrv.service");
        }

        // ───────── Appels au launcher en marche ─────────

        private static void NotRunning()
        {
            Out.Error("lsrv n'est pas en marche.");
            if (SystemdInstalled()) Out.Hint("Lance-le avec « sudo systemctl start lsrv ».");
            else Out.Hint("Lance-le avec « lsrv up » (arrière-plan) ou « lsrv run » (dans ce terminal).");
        }

        /// <summary>Envoie une commande et affiche toute la réponse. Retourne le code de sortie.</summary>
        public static int Simple(ControlRequest request, Action<JsonElement> onData = null)
        {
            using (var call = ControlClient.Open(request))
            {
                if (call == null) { NotRunning(); return 2; }
                return Pump(call, onData);
            }
        }

        private static int Pump(ControlClient.Call call, Action<JsonElement> onData)
        {
            ControlReply r;
            while ((r = call.Next()) != null)
            {
                if (r.T == "end") return r.Code;
                Show(r, onData);
            }
            Out.Error("La connexion avec lsrv a été coupée.");
            return 1;
        }

        private static void Show(ControlReply r, Action<JsonElement> onData)
        {
            switch (r.T)
            {
                case "ok": Out.Ok(r.Text); break;
                case "warn": Out.Warn(r.Text); break;
                case "err": Out.Error(r.Text); break;
                case "info": Out.Line(r.Text); break;
                case "line": PrintLine(r.Text, (LineKind)r.Kind); break;
                case "table":
                    if (r.Rows == null || r.Rows.Count == 0) Out.Hint("Aucun serveur. Crée-en un depuis l'interface web (« lsrv link »).");
                    else Out.Table(r.Headers, r.Rows);
                    break;
                case "data": if (onData != null && r.Data.HasValue) onData(r.Data.Value); break;
            }
        }

        private static void PrintLine(string text, LineKind kind)
        {
            switch (kind)
            {
                case LineKind.Error: Console.WriteLine(Out.Paint(text, Out.Red)); break;
                case LineKind.Warning: Console.WriteLine(Out.Paint(text, Out.Yellow)); break;
                case LineKind.Info: Console.WriteLine(Out.Paint(text, Out.Cyan)); break;
                case LineKind.Command: Console.WriteLine(Out.Paint(text, Out.Bold)); break;
                default: Console.WriteLine(text); break;
            }
        }

        private static ControlRequest Req(string cmd, IEnumerable<string> args = null, Dictionary<string, string> opts = null)
        {
            return new ControlRequest { Cmd = cmd, Args = args?.ToList() ?? new List<string>(), Opts = opts ?? new Dictionary<string, string>() };
        }

        // ───────── Commandes ─────────

        public static int Status(bool brief = false)
        {
            return Simple(Req("status"), data =>
            {
                if (brief)
                {
                    Out.Line("Interface web : " + data.GetProperty("url").GetString());
                    return;
                }
                var extras = new List<string>();
                if (data.GetProperty("remote").GetBoolean()) extras.Add("accès à distance");
                if (data.GetProperty("discord").GetBoolean()) extras.Add("bot Discord");
                if (data.GetProperty("tunnel").GetBoolean()) extras.Add("tunnel");
                Out.Line(Out.Paint("●", Out.Green) + " lsrv " + data.GetProperty("version").GetString() + " en marche"
                         + (extras.Count > 0 ? " · " + string.Join(", ", extras) : ""));
                Out.Line("  Interface web : " + data.GetProperty("url").GetString());
                Out.Line("  Serveurs      : " + data.GetProperty("root").GetString());
                Out.Line("");
            });
        }

        public static int List() { return Simple(Req("status")); }

        public static int Link()
        {
            return Simple(Req("link"), data =>
            {
                PrintLink(data.GetProperty("link").GetString(), true, data.TryGetProperty("trusted", out var tr) && tr.GetBoolean());
                var others = data.GetProperty("others").EnumerateArray().ToList();
                if (others.Count > 0)
                {
                    Out.Line("");
                    Out.Line("Autres adresses :");
                    foreach (var o in others) Out.Line("  " + o.GetProperty("method").GetString() + " : " + o.GetProperty("link").GetString());
                }
                if (data.TryGetProperty("replaced", out var replaced) && replaced.GetBoolean())
                {
                    Out.Line("");
                    Out.Hint("L'ancien lien ne marche plus : les navigateurs déjà connectés avec doivent utiliser celui-ci.");
                }
            });
        }

        /// <summary>Lien personnel du propriétaire, avec un QR code pour l'ouvrir sur un téléphone.</summary>
        public static void PrintLink(string link, bool qr, bool trusted = false)
        {
            Out.Line("");
            Out.Line("  " + Out.Paint(link, Out.Bold));
            if (qr && !Console.IsOutputRedirected)
            {
                Out.Line("");
                try { Out.Qr(link); } catch { }
            }
            if (trusted) return;
            Out.Line("");
            Out.Hint("Le navigateur va prévenir que le certificat n'est pas reconnu : c'est normal, il a été créé par lsrv.");
            Out.Hint("Continue vers le site (« Paramètres avancés » → « Continuer »). Pour ne plus avoir ce message : lsrv cert");
        }

        public static int Start(string server, bool yes)
        {
            var opts = new Dictionary<string, string>();
            bool stop = false;
            string name = server;
            int code = Simple(Req("check", Args(server)), data =>
            {
                name = data.GetProperty("name").GetString();
                if (data.GetProperty("alive").GetBoolean()) return;
                if (data.GetProperty("needsEula").GetBoolean())
                {
                    Out.Line("Minecraft demande d'accepter son contrat d'utilisation (EULA) : https://aka.ms/MinecraftEULA");
                    if (yes || Out.Ask("Tu l'acceptes ?", false)) opts["eula"] = "1";
                    else { Out.Line("Démarrage annulé : le serveur ne peut pas démarrer sans l'EULA."); stop = true; return; }
                }
                int java = data.GetProperty("missingJava").GetInt32();
                if (java > 0)
                {
                    string reason = data.TryGetProperty("javaReason", out var jr) ? jr.GetString() : null;
                    Out.Line("Ce serveur a besoin de Java " + java + (string.IsNullOrEmpty(reason) ? "" : " (" + reason + ")") + ", qui n'est pas installé.");
                    if (yes || Out.Ask("Le télécharger automatiquement (Eclipse Adoptium, gratuit) ?", true)) opts["java"] = "1";
                    else { Out.Line("Démarrage annulé. Installe Java " + java + " puis réessaie."); stop = true; return; }
                }
                if (data.TryGetProperty("warnings", out var w))
                {
                    var warnings = w.EnumerateArray().Select(x => x.GetString()).ToList();
                    foreach (var text in warnings) Out.Warn(text);
                    if (warnings.Count > 0 && !yes && !Out.Ask("Démarrer quand même ?", true)) stop = true;
                }
            });
            if (code != 0 || stop) return code != 0 ? code : 1;
            return Simple(Req("start", new[] { name }, opts));
        }

        public static int Logs(string server, int lines, bool follow)
        {
            var opts = new Dictionary<string, string> { { "n", lines.ToString() } };
            if (!follow) return Simple(Req("logs", Args(server), opts));
            opts["follow"] = "1";
            var call = ControlClient.Open(Req("logs", Args(server), opts));
            if (call == null) { NotRunning(); return 2; }
            Console.CancelKeyPress += (s, e) => { e.Cancel = true; call.Dispose(); };
            try { return Pump(call, null); }
            catch { return 0; }
        }

        /// <summary>Console en direct : affiche tout ce que le serveur écrit, chaque ligne tapée est envoyée comme commande.</summary>
        public static int ConsoleMode(string server)
        {
            var call = ControlClient.Open(Req("console", Args(server)));
            if (call == null) { NotRunning(); return 2; }
            int exitCode = 0;
            var done = new ManualResetEventSlim();
            var readerThread = new Thread(() =>
            {
                try
                {
                    ControlReply r;
                    while ((r = call.Next()) != null)
                    {
                        if (r.T == "end") { exitCode = r.Code; break; }
                        if (r.T == "data" && r.Data.HasValue)
                        {
                            var d = r.Data.Value;
                            Out.Hint("── Console de « " + d.GetProperty("name").GetString() + " »"
                                     + (d.GetProperty("alive").GetBoolean() ? "" : " (arrêté)")
                                     + " · tape une commande puis Entrée · Ctrl+C pour sortir ──");
                            continue;
                        }
                        Show(r, null);
                    }
                }
                catch { }
                done.Set();
            }) { IsBackground = true };
            readerThread.Start();

            Console.CancelKeyPress += (s, e) => { e.Cancel = true; done.Set(); };
            var inputThread = new Thread(() =>
            {
                try
                {
                    string line;
                    while ((line = Console.ReadLine()) != null) call.Input(line);
                }
                catch { }
                done.Set();
            }) { IsBackground = true };
            inputThread.Start();

            done.Wait();
            call.Dispose();
            Console.WriteLine();
            return exitCode;
        }

        public static int Send(string server, IEnumerable<string> words)
        {
            return Simple(Req("send", new[] { server ?? "" }.Concat(words)));
        }

        /// <summary>Commandes ajoutées par les extensions (si lsrv est en marche).</summary>
        public static void PrintExtensionCommands()
        {
            using (var call = ControlClient.Open(Req("extcommands")))
            {
                if (call == null) return;
                ControlReply r;
                while ((r = call.Next()) != null && r.T != "end")
                {
                    if (r.T != "data" || !r.Data.HasValue) continue;
                    var list = r.Data.Value.GetProperty("commands").EnumerateArray().ToList();
                    if (list.Count == 0) return;
                    Console.WriteLine();
                    Console.WriteLine("Ajoutées par les extensions");
                    foreach (var c in list)
                    {
                        string usage = c.TryGetProperty("usage", out var u) && u.ValueKind == JsonValueKind.String ? u.GetString() : c.GetProperty("name").GetString();
                        string desc = c.TryGetProperty("description", out var de) && de.ValueKind == JsonValueKind.String ? de.GetString() : "";
                        Console.WriteLine("  " + usage.PadRight(20) + (desc.Length > 0 ? "  " + desc : ""));
                    }
                }
            }
        }

        /// <summary>« lsrv ext … » : une confirmation est demandée ici pour une extension non vérifiée.</summary>
        public static int Ext(List<string> args, bool yes)
        {
            args = args.ToList();
            if (args.Count >= 2 && args[0].Equals("install", StringComparison.OrdinalIgnoreCase) && File.Exists(args[1]))
                args[1] = Path.GetFullPath(args[1]);
            var opts = new Dictionary<string, string>();
            if (yes) opts["yes"] = "1";
            string confirm = null;
            JsonElement info = default;
            int code = Simple(Req("ext", args, opts), data =>
            {
                if (data.TryGetProperty("confirm", out var c)) { confirm = c.GetString(); info = data.Clone(); }
            });
            if (code != 0 || confirm == null) return code;

            Out.Line("« " + info.GetProperty("name").GetString() + " » v" + info.GetProperty("version").GetString()
                     + (info.TryGetProperty("author", out var a) && a.ValueKind == JsonValueKind.String ? ", par " + a.GetString() : ""));
            if (info.TryGetProperty("description", out var d) && d.ValueKind == JsonValueKind.String) Out.Line(d.GetString());
            if (info.GetProperty("theme").GetBoolean()) Out.Line("C'est un thème : il ne fait que changer les couleurs de l'interface.");
            else if (info.TryGetProperty("isolated", out var iso) && iso.ValueKind == JsonValueKind.True)
            {
                Out.Warn("Cette extension n'est pas vérifiée par le catalogue.");
                Out.Line(info.GetProperty("rights").GetString());
                Out.Line("Elle tourne à part : si elle plante, lsrv et tes serveurs continuent.");
                Out.Warn("Mais comme tout programme, elle a accès à tes fichiers et à internet. Installe-la seulement si tu as confiance en son auteur.");
            }
            else
            {
                Out.Warn("Cette extension n'est pas vérifiée par le catalogue. Une extension peut tout faire sur cette machine");
                Out.Warn("(lire et modifier tes fichiers, se connecter à internet…). Installe-la seulement si tu as confiance en son auteur.");
            }
            if (!Out.Ask("L'installer ?", false)) { Out.Line("Installation annulée."); return 1; }
            opts["confirmed"] = confirm;
            return Simple(Req("ext", args, opts));
        }

        public static IEnumerable<string> Args(string server) { return server == null ? new string[0] : new[] { server }; }

        public static ControlRequest Plain(string cmd, string arg, Dictionary<string, string> opts = null) { return Req(cmd, Args(arg), opts); }
    }
}
