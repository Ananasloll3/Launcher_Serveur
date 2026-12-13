using System;
using System.Collections.Generic;
using System.Linq;
using Launcher_Serveur.Core.Hosts;

namespace Launcher_Serveur.Core.Games
{
    /// <summary>Commandes proposées par l'autocomplétion de la console.</summary>
    public static class CommandHints
    {
        // « <joueur> » dans le modèle : l'autocomplétion propose les joueurs connectés à cet endroit
        private static readonly string[,] Minecraft =
        {
            { "help", "Liste des commandes" },
            { "list", "Joueurs connectés" },
            { "say <message>", "Message à tous les joueurs" },
            { "tell <joueur> <message>", "Message privé" },
            { "msg <joueur> <message>", "Message privé" },
            { "kick <joueur> [raison]", "Expulser" },
            { "ban <joueur> [raison]", "Bannir" },
            { "ban-ip <joueur>", "Bannir l'adresse IP" },
            { "pardon <joueur>", "Débannir" },
            { "pardon-ip <adresse>", "Débannir une IP" },
            { "banlist", "Liste des bannis" },
            { "op <joueur>", "Donner les droits opérateur" },
            { "deop <joueur>", "Retirer les droits opérateur" },
            { "whitelist add <joueur>", "Ajouter à la liste blanche" },
            { "whitelist remove <joueur>", "Retirer de la liste blanche" },
            { "whitelist on", "Activer la liste blanche" },
            { "whitelist off", "Désactiver la liste blanche" },
            { "whitelist list", "Voir la liste blanche" },
            { "whitelist reload", "Relire la liste blanche" },
            { "gamemode survival <joueur>", "Mode survie" },
            { "gamemode creative <joueur>", "Mode créatif" },
            { "gamemode adventure <joueur>", "Mode aventure" },
            { "gamemode spectator <joueur>", "Mode spectateur" },
            { "defaultgamemode survival", "Mode de jeu par défaut" },
            { "difficulty peaceful", "Difficulté : paisible" },
            { "difficulty easy", "Difficulté : facile" },
            { "difficulty normal", "Difficulté : normale" },
            { "difficulty hard", "Difficulté : difficile" },
            { "time set day", "Mettre le jour" },
            { "time set night", "Mettre la nuit" },
            { "time set noon", "Mettre midi" },
            { "time query daytime", "Heure du jeu" },
            { "weather clear", "Beau temps" },
            { "weather rain", "Pluie" },
            { "weather thunder", "Orage" },
            { "tp <joueur> <joueur>", "Téléporter un joueur vers un autre" },
            { "teleport <joueur> <x> <y> <z>", "Téléporter à des coordonnées" },
            { "give <joueur> <objet> [nombre]", "Donner un objet (ex : minecraft:diamond)" },
            { "clear <joueur>", "Vider l'inventaire" },
            { "effect give <joueur> <effet>", "Donner un effet" },
            { "effect clear <joueur>", "Retirer les effets" },
            { "xp add <joueur> <nombre> levels", "Donner des niveaux" },
            { "kill <joueur>", "Tuer un joueur" },
            { "spawnpoint <joueur>", "Point de réapparition" },
            { "setworldspawn", "Point d'apparition du monde" },
            { "gamerule keepInventory true", "Garder l'inventaire à la mort" },
            { "gamerule doDaylightCycle false", "Bloquer le cycle jour/nuit" },
            { "gamerule doMobGriefing false", "Les monstres ne cassent plus rien" },
            { "gamerule playersSleepingPercentage 1", "Un seul joueur qui dort suffit" },
            { "gamerule doWeatherCycle false", "Bloquer la météo" },
            { "seed", "Graine du monde" },
            { "save-all", "Sauvegarder le monde" },
            { "save-off", "Couper la sauvegarde automatique" },
            { "save-on", "Rétablir la sauvegarde automatique" },
            { "worldborder set <taille>", "Taille de la bordure du monde" },
            { "locate structure <structure>", "Trouver une structure" },
            { "summon <entité>", "Faire apparaître une entité" },
            { "stop", "Arrêter le serveur" },
            { "reload", "Recharger les datapacks" },
            { "tps", "Performances (Paper)" },
            { "mspt", "Temps par tick (Paper)" },
            { "plugins", "Liste des plugins (Paper)" },
            { "version", "Version du serveur (Paper)" },
            { "timings report", "Rapport de performances (Paper)" },
            { "spark profiler", "Profilage (plugin spark)" },
        };

        public static List<CommandVm> For(ServerInstance s)
        {
            var list = new List<CommandVm>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            Action<string, string> add = (cmd, help) =>
            {
                if (!string.IsNullOrWhiteSpace(cmd) && seen.Add(cmd)) list.Add(new CommandVm { Command = cmd, Label = help ?? "" });
            };

            bool minecraft = s.Profile.Id != null && s.Profile.Id.StartsWith("minecraft", StringComparison.OrdinalIgnoreCase);
            if (minecraft)
                for (int i = 0; i < Minecraft.GetLength(0); i++) add(Minecraft[i, 0], Minecraft[i, 1]);

            // Commandes connues du profil du jeu
            foreach (var q in s.Profile.QuickCommands) add(s.Expand(q.Command), q.Label);
            foreach (var q in s.Profile.PlayerCommands) add(q.Command.Replace("\"{player}\"", "<joueur>").Replace("{player}", "<joueur>"), q.Label);
            if (!string.IsNullOrWhiteSpace(s.Profile.SayCommand))
                add(s.Profile.SayCommand.Replace("{message}", "<message>"), "Message à tous les joueurs");
            return list;
        }
    }
}
