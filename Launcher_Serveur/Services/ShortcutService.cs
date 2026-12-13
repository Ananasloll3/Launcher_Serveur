using System;
using System.Collections.Generic;
using Microsoft.JSInterop;

namespace Launcher_Serveur.Services
{
    /// <summary>
    /// Raccourcis clavier. Le JavaScript transmet les touches connues ; les composants s'abonnent à Pressed.
    /// La palette (Ctrl+K) passe aussi par ici pour lancer ses actions (« action:start »…).
    /// </summary>
    public class ShortcutService
    {
        public class Shortcut
        {
            public string Keys;      // ce que transmet le JavaScript, ex : « ctrl+k »
            public string Label;     // ex : « Ctrl + K »
            public string Help;
            public string Group;
        }

        public static readonly List<Shortcut> All = new List<Shortcut>
        {
            new Shortcut { Group = "Partout", Keys = "ctrl+k", Label = "Ctrl + K", Help = "Palette de commandes : aller à un serveur, lancer une action…" },
            new Shortcut { Group = "Partout", Keys = "?", Label = "?", Help = "Afficher cette aide" },
            new Shortcut { Group = "Partout", Keys = "ctrl+n", Label = "Ctrl + N", Help = "Nouveau serveur" },
            new Shortcut { Group = "Partout", Keys = "ctrl+,", Label = "Ctrl + ,", Help = "Paramètres" },
            new Shortcut { Group = "Partout", Keys = "ctrl+h", Label = "Ctrl + H", Help = "Tableau de bord" },
            new Shortcut { Group = "Partout", Keys = "alt+arrowdown", Label = "Alt + ↓", Help = "Serveur suivant" },
            new Shortcut { Group = "Partout", Keys = "alt+arrowup", Label = "Alt + ↑", Help = "Serveur précédent" },
            new Shortcut { Group = "Serveur ouvert", Keys = "ctrl+shift+d", Label = "Ctrl + Maj + D", Help = "Démarrer" },
            new Shortcut { Group = "Serveur ouvert", Keys = "ctrl+shift+x", Label = "Ctrl + Maj + X", Help = "Arrêter" },
            new Shortcut { Group = "Serveur ouvert", Keys = "ctrl+shift+r", Label = "Ctrl + Maj + R", Help = "Redémarrer" },
            new Shortcut { Group = "Serveur ouvert", Keys = "ctrl+shift+b", Label = "Ctrl + Maj + B", Help = "Sauvegarder" },
            new Shortcut { Group = "Serveur ouvert", Keys = "ctrl+1", Label = "Ctrl + 1 … 9", Help = "Aller à l'onglet 1 à 9 (Console, Joueurs…)" },
            new Shortcut { Group = "Serveur ouvert", Keys = "/", Label = "/", Help = "Écrire une commande dans la console" },
            new Shortcut { Group = "Serveur ouvert", Keys = "ctrl+f", Label = "Ctrl + F", Help = "Filtrer la console" },
            new Shortcut { Group = "Console", Keys = "", Label = "Tab", Help = "Compléter la commande ou le pseudo" },
            new Shortcut { Group = "Console", Keys = "", Label = "↑ / ↓", Help = "Commandes précédentes" },
            new Shortcut { Group = "Éditeurs", Keys = "", Label = "Ctrl + S", Help = "Enregistrer le fichier" },
            new Shortcut { Group = "Fenêtres", Keys = "", Label = "Échap", Help = "Fermer la palette ou l'aide" },
        };

        /// <summary>Touches que le JavaScript doit intercepter.</summary>
        public static string[] HandledKeys()
        {
            var keys = new List<string>();
            foreach (var s in All) if (!string.IsNullOrEmpty(s.Keys)) keys.Add(s.Keys);
            for (int i = 2; i <= 9; i++) keys.Add("ctrl+" + i);
            return keys.ToArray();
        }

        public event Action<string> Pressed;

        /// <summary>Onglets du serveur affiché (pour que la palette ne propose que ceux qui existent).</summary>
        public List<string> ServerTabs { get; set; } = new List<string>();

        private DotNetObjectReference<ShortcutService> self;
        public DotNetObjectReference<ShortcutService> Reference { get { return self ?? (self = DotNetObjectReference.Create(this)); } }

        [JSInvokable]
        public void OnKey(string keys)
        {
            Raise(keys);
        }

        public void Raise(string keys)
        {
            var h = Pressed;
            if (h != null) h(keys);
        }
    }
}
