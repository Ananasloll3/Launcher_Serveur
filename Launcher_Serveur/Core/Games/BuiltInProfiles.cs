using System.Collections.Generic;

using Launcher_Serveur.Core.Games.Workshop;

namespace Launcher_Serveur.Core.Games
{
    /// <summary>
    /// Profils fournis avec le launcher. Ils sont écrits en JSON dans le dossier des profils au premier lancement
    /// (ou quand leur numéro de version augmente). Tu peux ensuite les modifier ou en ajouter d'autres.
    /// </summary>
    public static class BuiltInProfiles
    {
        private static ProfileParameter P(string key, string label, string type, string def, string arg, string desc = "")
        {
            return new ProfileParameter { Key = key, Label = label, Type = type, Default = def, ArgFormat = arg, Description = desc };
        }

        private static ProfileParameter Choice(string key, string label, string def, string arg, string desc, params string[] choices)
        {
            var p = P(key, label, "choice", def, arg, desc);
            p.Choices = new List<string>(choices);
            return p;
        }

        private static ProfileParameter File(string key, string label, string pattern, string arg, string desc = "")
        {
            var p = P(key, label, "file", "", arg, desc);
            p.FilePattern = pattern;
            return p;
        }

        private static ProfileParameter JavaParam()
        {
            return P("Java", "Java", "java", "", "", "Automatique = le Java qui correspond à la version de Minecraft.");
        }

        private static ProfileParameter End(ProfileParameter p)
        {
            p.Position = "end";
            return p;
        }

        private static List<QuickCommand> Q(params string[] labelThenCommand)
        {
            var list = new List<QuickCommand>();
            for (int i = 0; i + 1 < labelThenCommand.Length; i += 2) list.Add(new QuickCommand(labelThenCommand[i], labelThenCommand[i + 1]));
            return list;
        }

        // Minecraft Java (Vanilla, Paper, Forge, Fabric…)
        private const string McJoin = @": (?<name>[A-Za-z0-9_.]{1,20}) joined the game";
        private const string McLeave = @": (?<name>[A-Za-z0-9_.]{1,20}) left the game";

        private static List<QuickCommand> McPlayerCommands()
        {
            return Q("Expulser", "kick {player}",
                     "Bannir", "ban {player}",
                     "Débannir", "pardon {player}",
                     "Opérateur (OP)", "op {player}",
                     "Retirer OP", "deop {player}",
                     "Ajouter à la whitelist", "whitelist add {player}",
                     "Retirer de la whitelist", "whitelist remove {player}",
                     "Mode créatif", "gamemode creative {player}",
                     "Mode survie", "gamemode survival {player}",
                     "Mode spectateur", "gamemode spectator {player}");
        }

        private static List<QuickCommand> McQuickCommands()
        {
            return Q("Sauvegarder", "save-all",
                     "Joueurs", "list",
                     "Jour", "time set day",
                     "Nuit", "time set night",
                     "Beau temps", "weather clear",
                     "Whitelist ON", "whitelist on",
                     "Whitelist OFF", "whitelist off",
                     "Recharger", "reload confirm");
        }

        private static GameProfile WithMinecraftPlayers(GameProfile p)
        {
            p.PlayerJoinPattern = McJoin;
            p.PlayerLeavePattern = McLeave;
            p.PlayerCommands = McPlayerCommands();
            p.QuickCommands = McQuickCommands();
            return p;
        }

        private const string PalIni = @"Pal\Saved\Config\WindowsServer\PalWorldSettings.ini";

        private static ConfigPatch Patch(string file, string key, string value, string createFrom = null)
        {
            return new ConfigPatch { File = file, Key = key, Value = value, Format = "ini", CreateFrom = createFrom };
        }

        private static List<string> L(params string[] items)
        {
            return new List<string>(items);
        }

        public static List<GameProfile> GetAll()
        {
            var list = BuildAll();
            AddLinux(list);
            return list;
        }

        /// <summary>Serveurs Linux officiels de chaque jeu (le launcher les utilise quand il tourne sous Linux).</summary>
        private static void AddLinux(List<GameProfile> list)
        {
            var linux = new Dictionary<string, PlatformOverride>
            {
                ["minecraft-forge"] = new PlatformOverride { LaunchScript = "run.sh", DetectAll = L("run.sh", "user_jvm_args.txt") },
                ["minecraft-modpack"] = new PlatformOverride
                {
                    DetectAny = L("start*.sh", "startserver*.sh", "ServerStart*.sh", "launch*.sh", "run*.sh"),
                    FilePatterns = new Dictionary<string, string> { ["Script"] = "start*.sh;startserver*.sh;ServerStart*.sh;launch*.sh;run*.sh" },
                },
                ["minecraft-bedrock"] = new PlatformOverride
                {
                    Executable = "bedrock_server", DetectAll = L("bedrock_server"),
                    EnvironmentVariables = new Dictionary<string, string> { ["LD_LIBRARY_PATH"] = "." },
                },
                ["project-zomboid"] = new PlatformOverride { Executable = "start-server.sh", DetectAll = L("start-server.sh") },
                ["valheim"] = new PlatformOverride
                {
                    Executable = "valheim_server.x86_64", DetectAll = L("valheim_server.x86_64"),
                    EnvironmentVariables = new Dictionary<string, string> { ["LD_LIBRARY_PATH"] = "./linux64", ["SteamAppId"] = "892970" },
                },
                ["terraria"] = new PlatformOverride { Executable = "TerrariaServer.bin.x86_64", DetectAll = L("TerrariaServer.bin.x86_64") },
                ["palworld"] = new PlatformOverride { Executable = "PalServer.sh", DetectAll = L("PalServer.sh") },
                ["rust"] = new PlatformOverride
                {
                    Executable = "RustDedicated", DetectAll = L("RustDedicated"),
                    EnvironmentVariables = new Dictionary<string, string> { ["LD_LIBRARY_PATH"] = "./RustDedicated_Data/Plugins/x86_64" },
                },
                ["factorio"] = new PlatformOverride { Executable = "bin/x64/factorio", DetectAll = L("bin/x64/factorio") },
                ["source"] = new PlatformOverride { Executable = "srcds_run", DetectAll = L("srcds_run") },
                ["7-days-to-die"] = new PlatformOverride { Executable = "7DaysToDieServer.x86_64", DetectAll = L("7DaysToDieServer.x86_64") },
                ["ark-survival-evolved"] = new PlatformOverride
                {
                    Executable = "ShooterGame/Binaries/Linux/ShooterGameServer", DetectAll = L("ShooterGame/Binaries/Linux/ShooterGameServer"),
                },
                ["satisfactory"] = new PlatformOverride { Executable = "FactoryServer.sh", DetectAll = L("FactoryServer.sh") },
                // Pas de serveur Linux officiel : la version Windows tourne avec Wine
                ["sons-of-the-forest"] = new PlatformOverride { Wine = true },
                ["ark-survival-ascended"] = new PlatformOverride
                {
                    Wine = true,
                    Executable = "ShooterGame/Binaries/Win64/ArkAscendedServer.exe", DetectAll = L("ShooterGame/Binaries/Win64/ArkAscendedServer.exe"),
                },
                ["enshrouded"] = new PlatformOverride { Wine = true },
                ["v-rising"] = new PlatformOverride { Wine = true },
            };
            foreach (var p in list)
            {
                PlatformOverride o;
                if (!linux.TryGetValue(p.Id, out o)) continue;
                p.Linux = o;
                p.Version += 2;   // les profils enregistrés reçoivent l'information (2 : jeux Windows lancés avec Wine)
            }
        }

        private static List<GameProfile> BuildAll()
        {
            var list = new List<GameProfile>();

            // ───────────── Minecraft Forge / NeoForge récents (run.bat) ─────────────
            // Le launcher lit la ligne « java @user_jvm_args.txt @libraries/…/win_args.txt » de run.bat
            // et lance directement le bon Java avec ces arguments.
            list.Add(WithMinecraftPlayers(new GameProfile
            {
                Id = "minecraft-forge",
                Name = "Minecraft Forge / NeoForge",
                Version = 4,
                Priority = 110,
                DetectAll = L("run.bat", "user_jvm_args.txt"),
                Executable = "{java}",
                BaseArguments = "{params} {script}",
                LaunchScript = "run.bat",
                UsesJava = true,
                JavaVersionSource = "minecraft",
                Parameters = new List<ProfileParameter>
                {
                    JavaParam(),
                    P("RamMin", "RAM minimale (Mo)", "number", "", "-Xms{value}M", "Vide = valeur de user_jvm_args.txt"),
                    P("RamMax", "RAM maximale (Mo)", "number", "4096", "-Xmx{value}M", "Vide = valeur de user_jvm_args.txt"),
                    P("JvmArgs", "Arguments JVM en plus", "text", "", "{value}"),
                    End(P("NoGui", "Sans interface (nogui)", "bool", "true", "nogui")),
                },
                StopMethod = "stdin",
                StopCommand = "stop",
                StopTimeoutSeconds = 90,
                ReadyPattern = @"Done \(",
                SaveCommand = "save-all",
                SayCommand = "say {message}",
                ConfigFiles = L("server.properties", "user_jvm_args.txt", "eula.txt", "ops.json", "whitelist.json"),
                BackupPaths = L("world"),
                PortConfigFile = "server.properties",
                PortConfigKey = "server-port",
                DefaultPort = 25565,
                HasEula = true,
            }));

            // ───────────── Modpack Minecraft avec script de démarrage (start.bat, startserver.bat…) ─────────────
            list.Add(WithMinecraftPlayers(new GameProfile
            {
                Id = "minecraft-modpack",
                Name = "Minecraft (modpack avec script)",
                Version = 4,
                Priority = 101,
                DetectAll = L("mods"),
                DetectAny = L("start*.bat", "startserver*.bat", "ServerStart*.bat", "launch*.bat", "run*.bat"),
                Executable = "{java}",
                BaseArguments = "{params} {script}",
                LaunchScript = "{Script}",
                UsesJava = true,
                JavaVersionSource = "minecraft",
                Parameters = new List<ProfileParameter>
                {
                    File("Script", "Script de démarrage", "start*.bat;startserver*.bat;ServerStart*.bat;launch*.bat;run*.bat", "", "Le script fourni avec le modpack."),
                    JavaParam(),
                    P("RamMax", "RAM maximale (Mo)", "number", "", "-Xmx{value}M", "Vide = valeur du script"),
                    End(P("NoGui", "Sans interface (nogui)", "bool", "true", "nogui")),
                },
                StopMethod = "stdin",
                StopCommand = "stop",
                StopTimeoutSeconds = 120,
                ReadyPattern = @"Done \(",
                SaveCommand = "save-all",
                SayCommand = "say {message}",
                ConfigFiles = L("server.properties", "eula.txt", "user_jvm_args.txt", "variables.txt", "ops.json", "whitelist.json"),
                BackupPaths = L("world"),
                PortConfigFile = "server.properties",
                PortConfigKey = "server-port",
                DefaultPort = 25565,
                HasEula = true,
            }));

            // ───────────── Minecraft Bedrock ─────────────
            list.Add(new GameProfile
            {
                Id = "minecraft-bedrock",
                Name = "Minecraft Bedrock",
                Version = 4,
                Priority = 105,
                DetectAll = L("bedrock_server.exe"),
                Executable = "bedrock_server.exe",
                StopMethod = "stdin",
                StopCommand = "stop",
                StopTimeoutSeconds = 30,
                ReadyPattern = @"Server started",
                SayCommand = "say {message}",
                ConfigFiles = L("server.properties", "allowlist.json", "permissions.json"),
                PlayerJoinPattern = @"Player connected: (?<name>[^,]+),",
                PlayerLeavePattern = @"Player disconnected: (?<name>[^,]+),",
                PlayerCommands = Q("Expulser", "kick \"{player}\"", "Opérateur (OP)", "op \"{player}\"", "Retirer OP", "deop \"{player}\"",
                                   "Ajouter à l'allowlist", "allowlist add \"{player}\"", "Retirer de l'allowlist", "allowlist remove \"{player}\"",
                                   "Mode créatif", "gamemode creative \"{player}\"", "Mode survie", "gamemode survival \"{player}\""),
                QuickCommands = Q("Joueurs", "list", "Jour", "time set day", "Beau temps", "weather clear"),
                BackupPaths = L("worlds"),
                PortConfigFile = "server.properties",
                PortConfigKey = "server-port",
                DefaultPort = 19132,
            });

            // ───────────── Minecraft Java (Vanilla, Paper, Purpur, Spigot, Fabric…) ─────────────
            list.Add(WithMinecraftPlayers(new GameProfile
            {
                Id = "minecraft-java",
                Name = "Minecraft Java",
                Version = 4,
                Priority = 100,
                DetectAll = L("*.jar"),
                DetectAny = L("server.properties", "eula.txt", "*server*.jar", "paper*.jar", "purpur*.jar", "spigot*.jar", "folia*.jar"),
                Executable = "{java}",
                UsesJava = true,
                JavaVersionSource = "minecraft",
                Parameters = new List<ProfileParameter>
                {
                    JavaParam(),
                    P("RamMin", "RAM minimale (Mo)", "number", "1024", "-Xms{value}M"),
                    P("RamMax", "RAM maximale (Mo)", "number", "4096", "-Xmx{value}M"),
                    P("JvmArgs", "Arguments JVM en plus", "text", "", "{value}", "Ex : -XX:+UseG1GC"),
                    File("Jar", "Fichier .jar du serveur", "*.jar", "-jar \"{value}\"", "Vide = choisi automatiquement."),
                    End(P("NoGui", "Sans interface (nogui)", "bool", "true", "nogui")),
                },
                StopMethod = "stdin",
                StopCommand = "stop",
                StopTimeoutSeconds = 90,
                ReadyPattern = @"Done \(",
                SaveCommand = "save-all",
                SayCommand = "say {message}",
                ConfigFiles = L("server.properties", "eula.txt", "ops.json", "whitelist.json", "bukkit.yml", "spigot.yml", "config/paper-global.yml"),
                BackupPaths = L("world", "world_nether", "world_the_end"),
                PortConfigFile = "server.properties",
                PortConfigKey = "server-port",
                DefaultPort = 25565,
                HasEula = true,
            }));

            // ───────────── Project Zomboid ─────────────
            list.Add(new GameProfile
            {
                Id = "project-zomboid",
                Name = "Project Zomboid",
                Version = 5,
                Priority = 95,
                DetectAll = L("StartServer64.bat"),
                Executable = "StartServer64.bat",
                Parameters = new List<ProfileParameter>
                {
                    P("ServerName", "Nom du serveur (fichier .ini)", "text", "servertest", "-servername \"{value}\""),
                    P("AdminPassword", "Mot de passe admin (1er lancement)", "text", "", "-adminpassword \"{value}\""),
                },
                StopMethod = "stdin",
                StopCommand = "quit",
                StopTimeoutSeconds = 60,
                ReadyPattern = @"SERVER STARTED",
                SaveCommand = "save",
                SayCommand = "servermsg \"{message}\"",
                PlayerCommands = Q("Expulser", "kickuser \"{player}\"", "Bannir", "banuser \"{player}\"", "Débannir", "unbanuser \"{player}\"",
                                   "Admin", "setaccesslevel \"{player}\" admin", "Retirer admin", "setaccesslevel \"{player}\" none"),
                QuickCommands = Q("Sauvegarder", "save", "Joueurs", "players"),
                ConfigFiles = L(@"%USERPROFILE%\Zomboid\Server\{ServerName}.ini", @"%USERPROFILE%\Zomboid\Server\{ServerName}_SandboxVars.lua"),
                BackupPaths = L(@"%USERPROFILE%\Zomboid\Saves\Multiplayer\{ServerName}"),
                PortConfigFile = @"%USERPROFILE%\Zomboid\Server\{ServerName}.ini",
                PortConfigKey = "DefaultPort",
                DefaultPort = 16261,
                SteamAppId = "380870",
                Workshop = new WorkshopSettings { Kind = "zomboid", AppId = "108600" },
                PlayerJoinPattern = "\\[fully-connected\\].*?username=\"(?<name>[^\"]+)\"",
                PlayerLeavePattern = "\\[disconnect\\].*?username=\"(?<name>[^\"]+)\"",
            });

            // ───────────── Sons of the Forest ─────────────
            list.Add(new GameProfile
            {
                Id = "sons-of-the-forest",
                Name = "Sons of the Forest",
                Version = 4,
                Priority = 90,
                DetectAll = L("SonsOfTheForestDS.exe"),
                Executable = "SonsOfTheForestDS.exe",
                Parameters = new List<ProfileParameter>
                {
                    P("UserDataPath", "Dossier userdata", "text", "", "-userdatapath \"{value}\"",
                      "Vide = %USERPROFILE%\\AppData\\LocalLow\\Endnight\\SonsOfTheForestDS"),
                },
                StopMethod = "ctrlc",
                StopTimeoutSeconds = 30,
                ConfigFiles = L(@"%USERPROFILE%\AppData\LocalLow\Endnight\SonsOfTheForestDS\dedicatedserver.cfg",
                                @"%USERPROFILE%\AppData\LocalLow\Endnight\SonsOfTheForestDS\ownerswhitelist.txt",
                                "**/dedicatedserver.cfg"),
                BackupPaths = L(@"%USERPROFILE%\AppData\LocalLow\Endnight\SonsOfTheForestDS\Saves"),
                PortConfigFile = @"%USERPROFILE%\AppData\LocalLow\Endnight\SonsOfTheForestDS\dedicatedserver.cfg",
                PortConfigKey = "GamePort",
                DefaultPort = 8766,
                SteamAppId = "2465200",
            });

            // ───────────── Valheim ─────────────
            list.Add(new GameProfile
            {
                Id = "valheim",
                Name = "Valheim",
                Version = 4,
                Priority = 90,
                DetectAll = L("valheim_server.exe"),
                Executable = "valheim_server.exe",
                BaseArguments = "-nographics -batchmode",
                Parameters = new List<ProfileParameter>
                {
                    P("Name", "Nom du serveur", "text", "Mon serveur Valheim", "-name \"{value}\""),
                    P("Port", "Port", "number", "2456", "-port {value}"),
                    P("World", "Nom du monde", "text", "Dedicated", "-world \"{value}\""),
                    P("Password", "Mot de passe (5 caractères min.)", "text", "", "-password \"{value}\""),
                    Choice("Public", "Visible dans la liste publique", "1", "-public {value}", "1 = oui, 0 = non", "1", "0"),
                    P("Crossplay", "Crossplay (Xbox / Game Pass)", "bool", "false", "-crossplay"),
                    P("SaveDir", "Dossier des sauvegardes", "text", "", "-savedir \"{value}\"", "Vide = dossier par défaut de Valheim"),
                },
                EnvironmentVariables = new Dictionary<string, string> { { "SteamAppId", "892970" } },
                StopMethod = "ctrlc",
                StopTimeoutSeconds = 30,
                ReadyPattern = @"Game server connected",
                BackupPaths = L(@"%USERPROFILE%\AppData\LocalLow\IronGate\Valheim\worlds_local"),
                PortParameter = "Port",
                DefaultPort = 2456,
                SteamAppId = "896660",
                // Valheim écrit les arrivées (« Got character ZDOID from … ») et le nombre de connexions
                PlayerJoinPattern = @"Got character ZDOID from (?<name>.+?) : -?\d+:\d+",
                PlayerCountPattern = @"Connections (?<count>\d+) ZDOS",
            });

            // ───────────── Terraria ─────────────
            list.Add(new GameProfile
            {
                Id = "terraria",
                Name = "Terraria",
                Version = 4,
                Priority = 90,
                DetectAll = L("TerrariaServer.exe"),
                Executable = "TerrariaServer.exe",
                Parameters = new List<ProfileParameter>
                {
                    P("Config", "Fichier de config", "text", "", "-config \"{value}\"", "Ex : serverconfig.txt (vide = aucun)"),
                    P("World", "Chemin du monde (.wld)", "text", "", "-world \"{value}\"", "Sans monde, le serveur pose des questions dans la console."),
                    Choice("AutoCreate", "Créer le monde s'il n'existe pas", "", "-autocreate {value}", "1 = petit, 2 = moyen, 3 = grand", "", "1", "2", "3"),
                    P("WorldName", "Nom du monde créé", "text", "", "-worldname \"{value}\""),
                    P("Port", "Port", "number", "7777", "-port {value}"),
                    P("MaxPlayers", "Joueurs max", "number", "8", "-players {value}"),
                    P("Password", "Mot de passe", "text", "", "-pass \"{value}\""),
                },
                StopMethod = "stdin",
                StopCommand = "exit",
                StopTimeoutSeconds = 30,
                ReadyPattern = @"Server started",
                SaveCommand = "save",
                SayCommand = "say {message}",
                ConfigFiles = L("serverconfig.txt"),
                PlayerJoinPattern = @"^(?<name>.+?) has joined\.",
                PlayerLeavePattern = @"^(?<name>.+?) has left\.",
                PlayerCommands = Q("Expulser", "kick {player}", "Bannir", "ban {player}"),
                QuickCommands = Q("Sauvegarder", "save", "Joueurs", "playing", "Jour", "dawn", "Midi", "noon", "Nuit", "dusk"),
                BackupPaths = L(@"%USERPROFILE%\Documents\My Games\Terraria\Worlds"),
                PortParameter = "Port",
                DefaultPort = 7777,
            });

            // ───────────── Palworld ─────────────
            list.Add(new GameProfile
            {
                Id = "palworld",
                Name = "Palworld",
                Version = 4,
                Priority = 90,
                DetectAll = L("PalServer.exe"),
                Executable = "PalServer.exe",
                Parameters = new List<ProfileParameter>
                {
                    P("Port", "Port", "number", "8211", "-port={value}"),
                    P("Players", "Joueurs max", "number", "32", "-players={value}"),
                    P("Perf", "Optimisations multi-thread", "bool", "true", "-useperfthreads -NoAsyncLoadingThread -UseMultithreadForDS"),
                    P("PublicLobby", "Serveur communautaire (public)", "bool", "false", "-publiclobby"),
                    P("RconPort", "Port RCON", "number", "25575", "", "Console à distance : liste des joueurs, annonces, arrêt propre."),
                    P("AdminPassword", "Mot de passe admin / RCON", "text", "", "", "Vide = généré automatiquement."),
                },
                // Le launcher active le RCON dans PalWorldSettings.ini (créé depuis DefaultPalWorldSettings.ini s'il manque)
                ConfigPatches = new List<ConfigPatch>
                {
                    Patch(PalIni, "RCONEnabled", "True", "DefaultPalWorldSettings.ini"),
                    Patch(PalIni, "RCONPort", "{RconPort}"),
                    Patch(PalIni, "AdminPassword", "\"{AdminPassword}\""),
                },
                Rcon = new RconSettings
                {
                    Type = "source",
                    PortParameter = "RconPort",
                    DefaultPort = 25575,
                    PasswordParameter = "AdminPassword",
                    UseForCommands = true,
                    PlayerListCommand = "ShowPlayers",
                    PlayerListPattern = @"^(?!name,)(?<name>[^,\r\n]+),",
                },
                StopMethod = "rcon",
                StopCommand = "Save\nShutdown 5",
                StopTimeoutSeconds = 60,
                SaveCommand = "Save",
                SayCommand = "Broadcast {message}",
                QuickCommands = Q("Sauvegarder", "Save", "Joueurs", "ShowPlayers", "Infos", "Info"),
                ConfigFiles = L(PalIni, "DefaultPalWorldSettings.ini"),
                BackupPaths = L(@"Pal\Saved\SaveGames"),
                PortParameter = "Port",
                DefaultPort = 8211,
                SteamAppId = "2394010",
            });

            // ───────────── Rust ─────────────
            list.Add(new GameProfile
            {
                Id = "rust",
                Name = "Rust",
                Version = 4,
                Priority = 90,
                DetectAll = L("RustDedicated.exe"),
                Executable = "RustDedicated.exe",
                BaseArguments = "-batchmode +rcon.web 1",
                Parameters = new List<ProfileParameter>
                {
                    P("Port", "Port", "number", "28015", "+server.port {value}"),
                    P("Name", "Nom du serveur", "text", "Mon serveur Rust", "+server.hostname \"{value}\""),
                    P("Identity", "Identité (dossier de sauvegarde)", "text", "mon_serveur", "+server.identity \"{value}\""),
                    P("MaxPlayers", "Joueurs max", "number", "50", "+server.maxplayers {value}"),
                    P("Level", "Carte", "text", "Procedural Map", "+server.level \"{value}\""),
                    P("WorldSize", "Taille du monde", "number", "3500", "+server.worldsize {value}"),
                    P("Seed", "Seed", "number", "12345", "+server.seed {value}"),
                    P("RconPort", "Port RCON", "number", "28016", "+rcon.port {value}"),
                    P("RconPassword", "Mot de passe RCON", "text", "", "+rcon.password \"{value}\"", "Vide = généré automatiquement."),
                },
                Rcon = new RconSettings
                {
                    Type = "webrcon",
                    PortParameter = "RconPort",
                    DefaultPort = 28016,
                    PasswordParameter = "RconPassword",
                    UseForCommands = true,
                    PlayerListCommand = "playerlist",
                    PlayerListPattern = "\"DisplayName\"\\s*:\\s*\"(?<name>[^\"]*)\"",
                },
                StopMethod = "rcon",
                StopCommand = "server.save\nquit",
                StopTimeoutSeconds = 90,
                ReadyPattern = @"Server startup complete",
                SaveCommand = "server.save",
                SayCommand = "say {message}",
                ConfigFiles = L(@"server\{Identity}\cfg\server.cfg", @"server\{Identity}\cfg\users.cfg"),
                PlayerCommands = Q("Expulser", "kick \"{player}\"", "Bannir", "ban \"{player}\""),
                QuickCommands = Q("Sauvegarder", "server.save", "Joueurs", "status", "Jour", "env.time 12", "Nuit", "env.time 0", "Arrêter la pluie", "weather.rain 0"),
                BackupPaths = L(@"server\{Identity}"),
                PortParameter = "Port",
                DefaultPort = 28015,
                SteamAppId = "258550",
            });

            // ───────────── Factorio ─────────────
            list.Add(new GameProfile
            {
                Id = "factorio",
                Name = "Factorio",
                Version = 4,
                Priority = 90,
                DetectAll = L(@"bin\x64\factorio.exe"),
                Executable = @"bin\x64\factorio.exe",
                Parameters = new List<ProfileParameter>
                {
                    P("Save", "Partie à charger", "text", @"saves\ma_partie.zip", "--start-server \"{value}\"", "Crée-la d'abord avec --create ou depuis le jeu."),
                    P("Settings", "Fichier server-settings.json", "text", "", "--server-settings \"{value}\""),
                    P("Port", "Port", "number", "34197", "--port {value}"),
                },
                StopMethod = "stdin",
                StopCommand = "/quit",
                StopTimeoutSeconds = 30,
                ReadyPattern = @"changing state from\(CreatingGame\) to\(InGame\)",
                SaveCommand = "/server-save",
                SayCommand = "{message}",
                ConfigFiles = L(@"data\server-settings.json", "server-adminlist.json"),
                PlayerJoinPattern = @"\[JOIN\] (?<name>\S+) joined the game",
                PlayerLeavePattern = @"\[LEAVE\] (?<name>\S+) left the game",
                PlayerCommands = Q("Expulser", "/kick {player}", "Bannir", "/ban {player}", "Débannir", "/unban {player}",
                                   "Promouvoir admin", "/promote {player}", "Retirer admin", "/demote {player}"),
                QuickCommands = Q("Sauvegarder", "/server-save", "Joueurs", "/players online"),
                BackupPaths = L("saves"),
                PortParameter = "Port",
                DefaultPort = 34197,
            });

            // ───────────── Jeux Source (Garry's Mod, CS, TF2…) ─────────────
            list.Add(new GameProfile
            {
                Id = "source",
                Name = "Serveur Source (srcds)",
                Version = 5,
                Priority = 85,
                DetectAll = L("srcds.exe"),
                Executable = "srcds.exe",
                BaseArguments = "-console",
                Parameters = new List<ProfileParameter>
                {
                    P("Game", "Jeu (-game)", "text", "garrysmod", "-game {value}"),
                    P("Map", "Carte", "text", "gm_construct", "+map {value}"),
                    P("Gamemode", "Mode de jeu", "text", "", "+gamemode {value}"),
                    P("MaxPlayers", "Joueurs max", "number", "16", "+maxplayers {value}"),
                    P("Port", "Port", "number", "27015", "-port {value}"),
                    P("RconPassword", "Mot de passe RCON", "text", "", "+rcon_password \"{value}\"", "Vide = généré automatiquement."),
                },
                // Le RCON Source utilise le même port que le jeu (en TCP)
                Rcon = new RconSettings
                {
                    Type = "source",
                    PortParameter = "Port",
                    DefaultPort = 27015,
                    PasswordParameter = "RconPassword",
                    UseForCommands = true,
                    PlayerListCommand = "status",
                    PlayerListPattern = "^#\\s*\\d+\\s+(?:\\d+\\s+)?\"(?<name>[^\"]+)\"",
                },
                StopMethod = "rcon",
                StopCommand = "quit",
                StopTimeoutSeconds = 30,
                SayCommand = "say {message}",
                PlayerCommands = Q("Expulser", "kick \"{player}\""),
                QuickCommands = Q("Joueurs", "status", "Recommencer la partie", "mp_restartgame 1", "Recharger la carte", "changelevel {Map}"),
                ConfigFiles = L(@"{Game}\cfg\server.cfg"),
                BackupPaths = L(@"{Game}\data", @"{Game}\cfg"),
                PortParameter = "Port",
                DefaultPort = 27015,
                SteamAppId = "4020",
                Workshop = new WorkshopSettings { Kind = "gmod", AppId = "4000" },
            });

            // ───────────── 7 Days to Die ─────────────
            list.Add(new GameProfile
            {
                Id = "7-days-to-die",
                Name = "7 Days to Die",
                Version = 4,
                Priority = 90,
                DetectAll = L("7DaysToDieServer.exe"),
                Executable = "7DaysToDieServer.exe",
                BaseArguments = "-quit -batchmode -nographics -dedicated -logfile -",
                Parameters = new List<ProfileParameter>
                {
                    P("Config", "Fichier de config", "text", "serverconfig.xml", "-configfile={value}"),
                    P("Port", "Port (pour la vérification)", "number", "26900", ""),
                    P("TelnetPort", "Port Telnet (console à distance)", "number", "8081", ""),
                    P("TelnetPassword", "Mot de passe Telnet", "text", "", "", "Vide = généré automatiquement."),
                },
                // Le launcher active le Telnet dans serverconfig.xml : liste des joueurs, annonces, arrêt propre
                ConfigPatches = new List<ConfigPatch>
                {
                    new ConfigPatch { File = "{Config}", Format = "xml", Key = "TelnetEnabled", Value = "true" },
                    new ConfigPatch { File = "{Config}", Format = "xml", Key = "TelnetPort", Value = "{TelnetPort}" },
                    new ConfigPatch { File = "{Config}", Format = "xml", Key = "TelnetPassword", Value = "{TelnetPassword}" },
                },
                Rcon = new RconSettings
                {
                    Type = "telnet",
                    PortParameter = "TelnetPort",
                    DefaultPort = 8081,
                    PasswordParameter = "TelnetPassword",
                    UseForCommands = true,
                    PlayerListCommand = "lp",
                    PlayerListPattern = @"\d+\. id=\d+, (?<name>[^,\r\n]+),",
                },
                StopMethod = "rcon",
                StopCommand = "saveworld\nshutdown",
                StopTimeoutSeconds = 90,
                ReadyPattern = @"GameServer\.LogOn successful|StartGame done",
                SaveCommand = "saveworld",
                SayCommand = "say \"{message}\"",
                PlayerCommands = Q("Expulser", "kick \"{player}\"", "Bannir (10 ans)", "ban add \"{player}\" 10 years", "Débannir", "ban remove \"{player}\"",
                                   "Admin", "admin add \"{player}\" 0", "Retirer admin", "admin remove \"{player}\""),
                QuickCommands = Q("Sauvegarder", "saveworld", "Joueurs", "lp", "Heure", "gettime", "Jour", "settime day", "Nuit", "settime night"),
                ConfigFiles = L("{Config}", "serveradmin.xml"),
                BackupPaths = L(@"%APPDATA%\7DaysToDie\Saves"),
                PortParameter = "Port",
                DefaultPort = 26900,
                SteamAppId = "294420",
            });

            // ───────────── ARK: Survival Ascended ─────────────
            list.Add(new GameProfile
            {
                Id = "ark-survival-ascended",
                Name = "ARK: Survival Ascended",
                Version = 5,
                Priority = 90,
                DetectAll = L(@"ShooterGame\Binaries\Win64\ArkAscendedServer.exe"),
                Executable = @"ShooterGame\Binaries\Win64\ArkAscendedServer.exe",
                BaseArguments = "\"{Map}?listen?SessionName={Name}?Port={Port}?RCONEnabled=True?RCONPort={RconPort}?ServerAdminPassword={AdminPassword}\" -log",
                Parameters = new List<ProfileParameter>
                {
                    P("Map", "Carte", "text", "TheIsland_WP", ""),
                    P("Name", "Nom du serveur", "text", "Mon serveur ARK", ""),
                    P("Port", "Port", "number", "7777", ""),
                    P("RconPort", "Port RCON", "number", "27020", ""),
                    P("AdminPassword", "Mot de passe admin / RCON", "text", "", "", "Vide = généré automatiquement."),
                    P("MaxPlayers", "Joueurs max", "number", "20", "-WinLiveMaxPlayers={value}"),
                },
                Rcon = new RconSettings
                {
                    Type = "source",
                    PortParameter = "RconPort",
                    DefaultPort = 27020,
                    PasswordParameter = "AdminPassword",
                    UseForCommands = true,
                    PlayerListCommand = "ListPlayers",
                    PlayerListPattern = @"^\s*\d+\.\s*(?<name>.+?),\s*\S+\s*$",
                },
                StopMethod = "rcon",
                StopCommand = "SaveWorld\nDoExit",
                StopTimeoutSeconds = 90,
                SaveCommand = "SaveWorld",
                SayCommand = "ServerChat {message}",
                QuickCommands = Q("Sauvegarder", "SaveWorld", "Joueurs", "ListPlayers", "Jour", "SetTimeOfDay 08:00", "Nuit", "SetTimeOfDay 22:00",
                                  "Supprimer les dinos sauvages", "DestroyWildDinos"),
                ConfigFiles = L(@"ShooterGame\Saved\Config\WindowsServer\GameUserSettings.ini", @"ShooterGame\Saved\Config\WindowsServer\Game.ini"),
                BackupPaths = L(@"ShooterGame\Saved\SavedArks"),
                PortParameter = "Port",
                DefaultPort = 7777,
                SteamAppId = "2430930",
                Workshop = new WorkshopSettings { Kind = "ark-curseforge", AppId = "83374" },
            });

            // ───────────── ARK: Survival Evolved ─────────────
            list.Add(new GameProfile
            {
                Id = "ark-survival-evolved",
                Name = "ARK: Survival Evolved",
                Version = 1,
                Priority = 90,
                DetectAll = L(@"ShooterGame\Binaries\Win64\ShooterGameServer.exe"),
                Executable = @"ShooterGame\Binaries\Win64\ShooterGameServer.exe",
                BaseArguments = "\"{Map}?listen?SessionName={Name}?Port={Port}?QueryPort={QueryPort}?MaxPlayers={MaxPlayers}?RCONEnabled=True?RCONPort={RconPort}?ServerAdminPassword={AdminPassword}\" -server -log",
                Parameters = new List<ProfileParameter>
                {
                    P("Map", "Carte", "text", "TheIsland", ""),
                    P("Name", "Nom du serveur", "text", "Mon serveur ARK", ""),
                    P("Port", "Port", "number", "7777", ""),
                    P("QueryPort", "Port de requête Steam", "number", "27015", ""),
                    P("RconPort", "Port RCON", "number", "27020", ""),
                    P("AdminPassword", "Mot de passe admin / RCON", "text", "", "", "Vide = généré automatiquement."),
                    P("MaxPlayers", "Joueurs max", "number", "70", ""),
                },
                Rcon = new RconSettings
                {
                    Type = "source",
                    PortParameter = "RconPort",
                    DefaultPort = 27020,
                    PasswordParameter = "AdminPassword",
                    UseForCommands = true,
                    PlayerListCommand = "ListPlayers",
                    PlayerListPattern = @"^\s*\d+\.\s*(?<name>.+?),\s*\S+\s*$",
                },
                StopMethod = "rcon",
                StopCommand = "SaveWorld\nDoExit",
                StopTimeoutSeconds = 90,
                SaveCommand = "SaveWorld",
                SayCommand = "ServerChat {message}",
                QuickCommands = Q("Sauvegarder", "SaveWorld", "Joueurs", "ListPlayers", "Jour", "SetTimeOfDay 08:00", "Nuit", "SetTimeOfDay 22:00",
                                  "Supprimer les dinos sauvages", "DestroyWildDinos"),
                ConfigFiles = L(@"ShooterGame\Saved\Config\WindowsServer\GameUserSettings.ini", @"ShooterGame\Saved\Config\WindowsServer\Game.ini"),
                BackupPaths = L(@"ShooterGame\Saved\SavedArks"),
                PortParameter = "Port",
                DefaultPort = 7777,
                SteamAppId = "376030",
                Workshop = new WorkshopSettings { Kind = "ark-se", AppId = "346110" },
            });

            // ───────────── Enshrouded ─────────────
            list.Add(new GameProfile
            {
                Id = "enshrouded",
                Name = "Enshrouded",
                Version = 4,
                Priority = 90,
                DetectAll = L("enshrouded_server.exe"),
                Executable = "enshrouded_server.exe",
                StopMethod = "ctrlc",
                StopTimeoutSeconds = 30,
                ConfigFiles = L("enshrouded_server.json"),
                BackupPaths = L("savegame"),
                PortConfigFile = "enshrouded_server.json",
                PortConfigKey = "queryPort",
                DefaultPort = 15637,
                SteamAppId = "2278520",
                PlayerJoinPattern = @"\[server\] Player '(?<name>[^']+)' logged in",
                PlayerLeavePattern = @"\[server\] Remove Player '(?<name>[^']+)'",
            });

            // ───────────── V Rising ─────────────
            list.Add(new GameProfile
            {
                Id = "v-rising",
                Name = "V Rising",
                Version = 4,
                Priority = 90,
                DetectAll = L("VRisingServer.exe"),
                Executable = "VRisingServer.exe",
                BaseArguments = "-persistentDataPath \".\\save-data\" -logFile -",
                Parameters = new List<ProfileParameter>
                {
                    P("Name", "Nom du serveur", "text", "Mon serveur V Rising", "-serverName \"{value}\""),
                    P("Save", "Nom de la sauvegarde", "text", "world1", "-saveName \"{value}\""),
                },
                StopMethod = "ctrlc",
                StopTimeoutSeconds = 30,
                ConfigFiles = L(@"save-data\Settings\ServerHostSettings.json", @"save-data\Settings\ServerGameSettings.json"),
                BackupPaths = L(@"save-data\Saves"),
                PortConfigFile = @"save-data\Settings\ServerHostSettings.json",
                PortConfigKey = "Port",
                DefaultPort = 9876,
                SteamAppId = "1829350",
            });

            // ───────────── Satisfactory ─────────────
            list.Add(new GameProfile
            {
                Id = "satisfactory",
                Name = "Satisfactory",
                Version = 4,
                Priority = 90,
                DetectAll = L("FactoryServer.exe"),
                Executable = "FactoryServer.exe",
                BaseArguments = "-log -unattended",
                Parameters = new List<ProfileParameter>
                {
                    P("Port", "Port", "number", "7777", "-Port={value}"),
                },
                StopMethod = "ctrlc",
                StopTimeoutSeconds = 30,
                BackupPaths = L(@"%LOCALAPPDATA%\FactoryGame\Saved\SaveGames\server"),
                PortParameter = "Port",
                DefaultPort = 7777,
                SteamAppId = "1690800",
            });

            // ───────────── Personnalisé (n'importe quel exécutable) ─────────────
            list.Add(new GameProfile
            {
                Id = "custom",
                Name = "Personnalisé",
                Version = 4,
                Priority = -1000,
                Executable = "{Executable}",
                Parameters = new List<ProfileParameter>
                {
                    File("Executable", "Exécutable", "*.exe;*.bat;*.cmd", "", "Le programme à lancer."),
                    P("Arguments", "Arguments", "text", "", "{value}"),
                    P("Port", "Port (pour la vérification)", "number", "", ""),
                },
                StopMethod = "ctrlc",
                StopTimeoutSeconds = 30,
                PortParameter = "Port",
            });

            return list;
        }
    }
}
