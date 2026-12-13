using System.Collections.Generic;
using Launcher_Serveur.Sdk;

namespace Launcher_Serveur.Core.Extensions.Isolation
{
    /// <summary>Un serveur, tel qu'il est envoyé à une extension isolée.</summary>
    public class ServerSnapshot
    {
        public string Name { get; set; }
        public string Folder { get; set; }
        public string GameId { get; set; }
        public string GameName { get; set; }
        public bool McJava { get; set; }
        public bool Running { get; set; }
        public int? Port { get; set; }
    }

    /// <summary>Une vue déclarée par une extension isolée.</summary>
    public class ViewDecl
    {
        public string Key { get; set; }
        public UiSlot Slot { get; set; }
        public string Title { get; set; }
        public ViewFilter Filter { get; set; }
    }

    public class CommandDecl
    {
        public string Name { get; set; }
        public string Usage { get; set; }
        public string Description { get; set; }
    }

    /// <summary>Ce que l'extension ajoute au launcher, et les événements qu'elle écoute.</summary>
    public class Contributions
    {
        public List<ViewDecl> Views { get; set; } = new List<ViewDecl>();
        public List<CommandDecl> Commands { get; set; } = new List<CommandDecl>();
        public bool Line { get; set; }
        public bool BeforeStart { get; set; }
        public bool Stopped { get; set; }
    }

    public class InitParams
    {
        public string Id { get; set; }
        public string DataFolder { get; set; }
        public bool Headless { get; set; }
    }

    public class RenderResult
    {
        public string Id { get; set; }
        public List<ViewNode> Nodes { get; set; }
    }
}
