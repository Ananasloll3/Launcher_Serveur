using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using System.Threading.Tasks;

namespace Launcher_Serveur.Sdk
{
    // ─────────────────────────────────────────────────────────────────────────────
    //  Interface d'une extension (API 2)
    //
    //  Une extension ne fournit pas de code d'interface : elle DÉCRIT ce qu'elle veut afficher
    //  (cartes, textes, boutons, champs…) et c'est le launcher qui l'affiche, avec son propre style.
    //  Les boutons appellent du code de l'extension (dans son propre processus).
    //
    //      host.Ui.AddView(UiSlot.ServerTab, "Carte", ctx =>
    //      {
    //          var v = new View();
    //          v.Card("🗺 Carte du monde", c =>
    //          {
    //              c.Text("Une carte du monde dans le navigateur.", TextStyle.Help);
    //              c.Button("Installer", async a => { await Installer(a); a.Success("Carte installée."); }, ButtonStyle.Primary);
    //          });
    //          return v;
    //      }, ViewFilter.MinecraftJava);
    // ─────────────────────────────────────────────────────────────────────────────

    /// <summary>Style d'un texte. Se combinent : TextStyle.Dim | TextStyle.Small.</summary>
    [Flags]
    public enum TextStyle
    {
        Normal = 0,
        Dim = 1,
        Small = 2,
        Mono = 4,
        Bold = 8,
        /// <summary>Texte d'aide (petit, discret).</summary>
        Help = 16,
    }

    /// <summary>Couleur d'un message, d'une pastille ou d'une carte.</summary>
    public enum Tone
    {
        Info,
        Success,
        Warning,
        Danger,
    }

    public enum ButtonStyle
    {
        /// <summary>Bouton discret.</summary>
        Normal,
        /// <summary>Action principale.</summary>
        Primary,
        /// <summary>Action positive (installer, activer…).</summary>
        Green,
        /// <summary>Action destructrice (supprimer…).</summary>
        Danger,
    }

    public enum InputKind
    {
        Text,
        Number,
        Password,
    }

    /// <summary>Une option d'un choix (boutons radio).</summary>
    public sealed class ViewOption
    {
        public string Value { get; set; }
        public string Label { get; set; }
        /// <summary>Précision affichée en discret à côté du libellé (facultatif).</summary>
        public string Help { get; set; }
    }

    /// <summary>
    /// Un élément d'interface, tel qu'il est envoyé au launcher. Les extensions n'ont pas à s'en servir directement :
    /// les méthodes de <see cref="Block"/> (Card, Text, Button…) le remplissent.
    /// </summary>
    public sealed class ViewNode
    {
        [JsonPropertyName("t")] public string Type { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string Text { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string Label { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string Value { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string Url { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string Id { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string Tone { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string Style { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string Action { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string Placeholder { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string Help { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string Confirm { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public double? Min { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public double? Max { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public double? Ratio { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? Checked { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? Disabled { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? Small { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public List<string> Items { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public List<ViewOption> Options { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public List<ViewNode> Children { get; set; }
    }

    /// <summary>
    /// Zone d'interface où l'on ajoute des éléments. Dans les textes, **double astérisque** met en gras.
    /// Chaque méthode retourne la zone, pour enchaîner les appels.
    /// </summary>
    public class Block
    {
        private readonly View root;

        /// <summary>Les éléments de cette zone.</summary>
        public List<ViewNode> Nodes { get; } = new List<ViewNode>();

        internal Block(View root) { this.root = root ?? (View)this; }

        private Block Add(ViewNode n) { Nodes.Add(n); return this; }

        private List<ViewNode> Build(Action<Block> content)
        {
            if (content == null) return null;
            var b = new Block(root);
            content(b);
            return b.Nodes;
        }

        // ── Mise en page ──

        /// <summary>Une carte (cadre) avec un titre facultatif. tone : couleur du bord (ex : Tone.Danger pour une alerte).</summary>
        public Block Card(string title, Action<Block> content, Tone? tone = null)
        {
            return Add(new ViewNode { Type = "card", Text = title, Tone = ToneName(tone), Children = Build(content) });
        }

        /// <summary>Un encadré discret, à l'intérieur d'une carte. highlight : mis en avant (ex : fonction activée).</summary>
        public Block Box(Action<Block> content, bool highlight = false)
        {
            return Add(new ViewNode { Type = "box", Style = highlight ? "on" : null, Children = Build(content) });
        }

        /// <summary>Un titre de section, avec à droite des boutons facultatifs.</summary>
        public Block Header(string title, Action<Block> right = null)
        {
            return Add(new ViewNode { Type = "head", Text = title, Children = Build(right) });
        }

        /// <summary>Des éléments côte à côte (boutons…).</summary>
        public Block Row(Action<Block> content)
        {
            return Add(new ViewNode { Type = "row", Children = Build(content) });
        }

        /// <summary>Des éléments les uns sous les autres.</summary>
        public Block Stack(Action<Block> content)
        {
            return Add(new ViewNode { Type = "stack", Children = Build(content) });
        }

        public Block Separator()
        {
            return Add(new ViewNode { Type = "separator" });
        }

        // ── Textes ──

        public Block Title(string text)
        {
            return Add(new ViewNode { Type = "title", Text = text });
        }

        public Block Text(string text, TextStyle style = TextStyle.Normal)
        {
            return Add(new ViewNode { Type = "text", Text = text, Style = StyleName(style) });
        }

        /// <summary>Un message encadré, avec des boutons facultatifs à la suite.</summary>
        public Block Notice(string text, Tone tone = Tone.Info, Action<Block> buttons = null)
        {
            return Add(new ViewNode { Type = "notice", Text = text, Tone = ToneName(tone), Children = Build(buttons) });
        }

        /// <summary>Une petite pastille (ex : « activé »).</summary>
        public Block Badge(string text, Tone tone = Tone.Info)
        {
            return Add(new ViewNode { Type = "badge", Text = text, Tone = ToneName(tone) });
        }

        /// <summary>Une liste à puces.</summary>
        public Block List(IEnumerable<string> items)
        {
            return Add(new ViewNode { Type = "list", Items = items?.ToList() ?? new List<string>() });
        }

        /// <summary>Un extrait de texte brut (ligne de console, configuration…).</summary>
        public Block Code(string text)
        {
            return Add(new ViewNode { Type = "code", Text = text });
        }

        /// <summary>Une ligne à cliquer pour copier une valeur (adresse, lien…).</summary>
        public Block CopyRow(string label, string value)
        {
            return Add(new ViewNode { Type = "copy", Label = label, Value = value });
        }

        /// <summary>Un lien, ouvert dans le navigateur.</summary>
        public Block Link(string label, string url)
        {
            return Add(new ViewNode { Type = "link", Label = label, Url = url });
        }

        /// <summary>Une barre de progression (ratio entre 0 et 1).</summary>
        public Block Progress(double ratio, string text = null)
        {
            return Add(new ViewNode { Type = "progress", Ratio = Math.Max(0, Math.Min(1, ratio)), Text = text });
        }

        /// <summary>Un journal (lignes de texte), par exemple le résultat d'une installation.</summary>
        public Block Log(IEnumerable<string> lines)
        {
            return Add(new ViewNode { Type = "log", Items = lines?.ToList() ?? new List<string>() });
        }

        // ── Actions et champs ──

        /// <summary>
        /// Un bouton. onClick s'exécute dans l'extension ; l'interface est ensuite redessinée.
        /// confirm : si renseigné, une confirmation est demandée avant (texte de la question).
        /// </summary>
        public Block Button(string label, Func<ActionContext, Task> onClick, ButtonStyle style = ButtonStyle.Normal,
                            bool small = false, bool disabled = false, string confirm = null)
        {
            return Add(new ViewNode
            {
                Type = "button", Label = label, Action = root.Register(onClick), Style = style == ButtonStyle.Normal ? null : style.ToString().ToLowerInvariant(),
                Small = small ? true : (bool?)null, Disabled = disabled ? true : (bool?)null, Confirm = confirm,
            });
        }

        /// <summary>Une case à cocher. onChange (facultatif) s'exécute dès qu'on la coche ou décoche.</summary>
        public Block Toggle(string id, string label, bool value, Func<ActionContext, Task> onChange = null, string help = null)
        {
            return Add(new ViewNode { Type = "toggle", Id = id, Label = label, Checked = value, Help = help, Action = onChange == null ? null : root.Register(onChange) });
        }

        /// <summary>Un champ de saisie. Sa valeur se lit dans les actions : ctx.Value(id).</summary>
        public Block Input(string id, string label, string value, InputKind kind = InputKind.Text, string placeholder = null,
                           string help = null, double? min = null, double? max = null)
        {
            return Add(new ViewNode
            {
                Type = "input", Id = id, Label = label, Value = value, Style = kind == InputKind.Text ? null : kind.ToString().ToLowerInvariant(),
                Placeholder = placeholder, Help = help, Min = min, Max = max,
            });
        }

        /// <summary>Un choix parmi plusieurs options (boutons radio). onChange (facultatif) s'exécute à chaque choix.</summary>
        public Block Choice(string id, string value, IEnumerable<ViewOption> options, Func<ActionContext, Task> onChange = null)
        {
            return Add(new ViewNode { Type = "choice", Id = id, Value = value, Options = options?.ToList() ?? new List<ViewOption>(), Action = onChange == null ? null : root.Register(onChange) });
        }

        private static string ToneName(Tone? tone) { return tone == null ? null : tone.Value.ToString().ToLowerInvariant(); }

        private static string StyleName(TextStyle s)
        {
            if (s == TextStyle.Normal) return null;
            return string.Join(" ", Enum.GetValues(typeof(TextStyle)).Cast<TextStyle>().Where(f => f != TextStyle.Normal && s.HasFlag(f)).Select(f => f.ToString().ToLowerInvariant()));
        }
    }

    /// <summary>Ce qu'affiche une extension à un endroit du launcher. Une vue vide n'affiche rien.</summary>
    public sealed class View : Block
    {
        private readonly Dictionary<string, Func<ActionContext, Task>> actions = new Dictionary<string, Func<ActionContext, Task>>();

        public View() : base(null) { }

        public bool IsEmpty { get { return Nodes.Count == 0; } }

        /// <summary>Les actions (boutons…) de cette vue, par identifiant. Utilisé par le launcher.</summary>
        public IReadOnlyDictionary<string, Func<ActionContext, Task>> Actions { get { return actions; } }

        internal string Register(Func<ActionContext, Task> action)
        {
            if (action == null) return null;
            string id = "a" + (actions.Count + 1);
            actions[id] = action;
            return id;
        }
    }

    /// <summary>Quels serveurs sont concernés par une vue (évalué par le launcher, sans appeler l'extension).</summary>
    public sealed class ViewFilter
    {
        /// <summary>Seulement les serveurs Minecraft Java.</summary>
        public bool MinecraftJavaOnly { get; set; }
        /// <summary>Seulement ces jeux (identifiants de profil, ex : « minecraft », « valheim »). Vide : tous.</summary>
        public List<string> Games { get; set; } = new List<string>();

        public static ViewFilter All { get { return new ViewFilter(); } }
        public static ViewFilter MinecraftJava { get { return new ViewFilter { MinecraftJavaOnly = true }; } }
        public static ViewFilter ForGames(params string[] games) { return new ViewFilter { Games = games.ToList() }; }

        public bool Matches(bool isMinecraftJava, string gameId)
        {
            if (MinecraftJavaOnly && !isMinecraftJava) return false;
            return Games == null || Games.Count == 0 || Games.Any(g => string.Equals(g, gameId, StringComparison.OrdinalIgnoreCase));
        }
    }

    /// <summary>Valeurs saisies dans une vue (cases, champs, choix), par identifiant.</summary>
    public class FormValues
    {
        private readonly IReadOnlyDictionary<string, string> values;

        public FormValues(IReadOnlyDictionary<string, string> values)
        {
            this.values = values ?? new Dictionary<string, string>();
        }

        public IReadOnlyDictionary<string, string> Values { get { return values; } }

        public string Value(string id, string fallback = null)
        {
            string v;
            return id != null && values.TryGetValue(id, out v) && v != null ? v : fallback;
        }

        public bool IsChecked(string id, bool fallback = false)
        {
            string v = Value(id);
            return v == null ? fallback : v == "true";
        }

        public int? Number(string id)
        {
            int n;
            return int.TryParse(Value(id), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out n) ? n : (int?)null;
        }
    }

    /// <summary>Contexte d'affichage d'une vue.</summary>
    public sealed class ViewContext : FormValues
    {
        public ViewContext(UiSlot slot, IServerContext server, bool isDesktop, IReadOnlyDictionary<string, string> values) : base(values)
        {
            Slot = slot;
            Server = server;
            IsDesktop = isDesktop;
        }

        public UiSlot Slot { get; }
        /// <summary>Le serveur affiché (null dans les Paramètres).</summary>
        public IServerContext Server { get; }
        /// <summary>Affiché dans la fenêtre du launcher (sinon : dans un navigateur, depuis l'interface web).</summary>
        public bool IsDesktop { get; }
    }

    /// <summary>Ce que le launcher fournit pendant une action (bouton, case…).</summary>
    public sealed class ActionCallbacks
    {
        public Action<string, bool> Toast { get; set; }
        public Func<string, string, string, Task<bool>> Confirm { get; set; }
        public Func<string, string, Task> Alert { get; set; }
        public Action<string> Copy { get; set; }
        public Action<string> OpenUrl { get; set; }
        public Action<string> Log { get; set; }
    }

    /// <summary>Contexte d'une action : valeurs saisies, serveur, et de quoi répondre à l'utilisateur.</summary>
    public sealed class ActionContext : FormValues
    {
        private readonly ActionCallbacks ui;

        public ActionContext(IServerContext server, IReadOnlyDictionary<string, string> values, ActionCallbacks ui) : base(values)
        {
            Server = server;
            this.ui = ui ?? new ActionCallbacks();
        }

        /// <summary>Le serveur affiché (null dans les Paramètres).</summary>
        public IServerContext Server { get; }

        /// <summary>Redessiner la vue après l'action (oui par défaut).</summary>
        public bool Refresh { get; set; } = true;

        /// <summary>Message de réussite (petite bulle).</summary>
        public void Success(string message) { ui.Toast?.Invoke(message, false); }

        /// <summary>Message d'erreur (petite bulle).</summary>
        public void Error(string message) { ui.Toast?.Invoke(message, true); }

        /// <summary>Demande une confirmation à l'utilisateur.</summary>
        public Task<bool> ConfirmAsync(string title, string message, string okLabel = "OK")
        {
            return ui.Confirm != null ? ui.Confirm(title, message, okLabel) : Task.FromResult(false);
        }

        /// <summary>Affiche un message à valider.</summary>
        public Task AlertAsync(string title, string message)
        {
            return ui.Alert != null ? ui.Alert(title, message) : Task.CompletedTask;
        }

        /// <summary>Copie un texte dans le presse-papiers de l'utilisateur.</summary>
        public void Copy(string text) { ui.Copy?.Invoke(text); }

        /// <summary>Ouvre un lien dans le navigateur de l'utilisateur.</summary>
        public void OpenUrl(string url) { ui.OpenUrl?.Invoke(url); }

        /// <summary>Ajoute une ligne au journal affiché pendant l'action (pour les actions longues : installation…).</summary>
        public void Log(string line) { ui.Log?.Invoke(line); }
    }
}
