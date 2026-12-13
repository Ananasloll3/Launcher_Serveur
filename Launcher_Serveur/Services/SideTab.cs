namespace Launcher_Serveur.Services
{
    /// <summary>Un onglet d'une page à onglets (Paramètres, Partager mes serveurs, Extensions…).</summary>
    public class SideTab
    {
        public string Id { get; set; }
        public string Icon { get; set; }
        public string Name { get; set; }
        /// <summary>Petite ligne sous le nom.</summary>
        public string Sub { get; set; }
        /// <summary>Phrase d'explication affichée en haut de l'onglet.</summary>
        public string Description { get; set; }
        /// <summary>Petit nombre à droite (ex : extensions installées).</summary>
        public string Badge { get; set; }

        public SideTab() { }
        public SideTab(string id, string icon, string name, string sub, string description, string badge = null)
        {
            Id = id; Icon = icon; Name = name; Sub = sub; Description = description; Badge = badge;
        }
    }
}
