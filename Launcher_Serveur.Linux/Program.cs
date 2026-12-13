using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Launcher_Serveur.Linux
{
    internal static class Program
    {
        static int Main(string[] argv)
        {
            // Processus d'une extension isolée (lancé par lsrv)
            if (argv.Length >= 2 && argv[0] == Launcher_Serveur.Core.Extensions.Isolation.ExtensionProcess.Argument)
                return Launcher_Serveur.Core.Extensions.Isolation.ExtensionProcess.Run(argv[1]);
            Console.OutputEncoding = System.Text.Encoding.UTF8;
            // Version de test Windows : données séparées de celles du launcher Windows
            if (OperatingSystem.IsWindows() && string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("LSRV_HOME")))
                Environment.SetEnvironmentVariable("LSRV_HOME",
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "lsrv"));

            var args = new List<string>();
            int lines = 50;
            bool follow = false, all = false, yes = false;
            string log = null;
            for (int i = 0; i < argv.Length; i++)
            {
                string a = argv[i];
                switch (a)
                {
                    case "-f": case "--follow": follow = true; break;
                    case "-y": case "--yes": yes = true; break;
                    case "-a": case "--all": all = true; break;
                    case "-n": case "--lines":
                        if (i + 1 >= argv.Length || !int.TryParse(argv[++i], out lines) || lines <= 0)
                            return Usage("-n attend un nombre de lignes, par exemple : -n 100");
                        break;
                    case "--log":
                        if (i + 1 >= argv.Length) return Usage("--log attend un fichier.");
                        log = argv[++i];
                        break;
                    case "-h": case "--help": args.Insert(0, "help"); break;
                    case "-v": case "--version": args.Insert(0, "version"); break;
                    default: args.Add(a); break;
                }
            }

            string cmd = args.Count == 0 ? "status" : args[0].ToLowerInvariant();
            string server = args.Count > 1 ? args[1] : null;
            var rest = args.Skip(1).ToList();

            try
            {
                switch (cmd)
                {
                    case "help": Console.WriteLine(Commands.Help); Commands.PrintExtensionCommands(); return 0;
                    case "version": Console.WriteLine("lsrv " + UpdateService.CurrentVersion); return 0;
                    case "run": return RunDaemon(log);
                    case "up": return Commands.Up();
                    case "down": return Commands.Simple(Commands.Plain("down", null));
                    case "status": return Commands.Status();
                    case "ls": case "list": return Commands.List();
                    case "link": return Commands.Link();
                    case "start": return Commands.Start(server, yes);
                    case "stop":
                        return Commands.Simple(Commands.Plain("stop", server, all ? new Dictionary<string, string> { { "all", "1" } } : null));
                    case "restart": return Commands.Simple(Commands.Plain("restart", server));
                    case "kill": return Commands.Simple(Commands.Plain("kill", server));
                    case "logs": case "log": return Commands.Logs(server, lines, follow);
                    case "console": return Commands.ConsoleMode(server);
                    case "send": return Commands.Send(server, rest.Skip(1));
                    case "backup": return Commands.Simple(Commands.Plain("backup", server));
                    case "upgrade": return Commands.Simple(new ControlRequest { Cmd = "upgrade", Args = rest });
                    case "limit": case "limits": return Commands.Simple(new ControlRequest { Cmd = "limit", Args = rest });
                    case "zone": return Commands.Simple(new ControlRequest { Cmd = "zone", Args = rest });
                    case "pregen": return Commands.Simple(new ControlRequest { Cmd = "pregen", Args = rest });
                    case "disk": return Commands.Simple(new ControlRequest { Cmd = "disk", Args = rest });
                    case "invite": return Commands.Simple(new ControlRequest { Cmd = "invite", Args = rest });
                    case "2fa": return Commands.Simple(new ControlRequest { Cmd = "2fa", Args = rest });
                    case "root": return Commands.Simple(Commands.Plain("root", rest.Count > 0 ? FullPath(string.Join(" ", rest)) : null));
                    case "port": return Commands.Simple(Commands.Plain("port", server));
                    case "cert": return Commands.Simple(new ControlRequest { Cmd = "cert", Args = rest });
                    case "ext": case "extension": case "extensions": return Commands.Ext(rest, yes);
                }
            }
            catch (Exception ex)
            {
                Out.Error(ex.Message);
                return 1;
            }
            // Peut-être une commande ajoutée par une extension : c'est lsrv qui décide
            return Commands.Simple(new ControlRequest { Cmd = cmd, Args = rest });
        }

        /// <summary>Chemin tapé dans le terminal (relatif au dossier courant, ~ pour le dossier perso).</summary>
        private static string FullPath(string path)
        {
            if (path == "~" || path.StartsWith("~/", StringComparison.Ordinal))
                path = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + path.Substring(1);
            return Path.GetFullPath(path);
        }

        private static int Usage(string message)
        {
            Out.Error(message);
            Out.Hint("Tape « lsrv help » pour voir les commandes.");
            return 2;
        }

        private static int RunDaemon(string log)
        {
            if (log != null)
            {
                // Lancé par « lsrv up » : tout va dans le journal
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(log)));
                var w = new StreamWriter(new FileStream(log, FileMode.Append, FileAccess.Write, FileShare.ReadWrite)) { AutoFlush = true };
                Console.SetOut(w);
                Console.SetError(w);
                Console.WriteLine();
                Console.WriteLine("──── " + DateTime.Now.ToString("dd/MM/yyyy HH:mm:ss") + " ────");
            }
            return new Daemon().Run();
        }
    }
}
