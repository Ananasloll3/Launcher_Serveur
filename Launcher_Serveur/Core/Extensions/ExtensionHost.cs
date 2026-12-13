using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Tasks;
using Launcher_Serveur.Core.Games.Minecraft;
using Launcher_Serveur.Core.Net;
using Launcher_Serveur.Core.Platform;
using Launcher_Serveur.Core.Servers;
using Launcher_Serveur.Core.Storage;
using Launcher_Serveur.Core.Updates;
using Launcher_Serveur.Sdk;
using View = Launcher_Serveur.Sdk.View;

namespace Launcher_Serveur.Core.Extensions
{
    /// <summary>Ce que voit une extension (une instance par extension).</summary>
    public class ExtensionHost : IExtensionHost, IUiRegistry, ICommandRegistry
    {
        private readonly ExtensionManager manager;
        private readonly ConditionalWeakTable<ServerInstance, ServerContext> contexts = new ConditionalWeakTable<ServerInstance, ServerContext>();

        public ExtensionHost(ExtensionManager manager, string id, bool headless)
        {
            this.manager = manager;
            ExtensionId = id;
            IsHeadless = headless;
            DataFolder = Path.Combine(ExtensionManager.Folder, ".data", id);
            Directory.CreateDirectory(DataFolder);
        }

        public string ExtensionId { get; }
        public string DataFolder { get; }
        public string LauncherVersion { get { return UpdateService.CurrentVersion; } }
        public bool IsHeadless { get; }
        public string Platform { get { return Os.Windows ? "windows" : "linux"; } }
        public HttpClient Http { get { return Network.Client; } }
        public IUiRegistry Ui { get { return this; } }
        public ICommandRegistry Commands { get { return this; } }

        public IReadOnlyList<IServerContext> Servers { get { return manager.Servers.Servers.Select(Context).ToList(); } }

        public IServerContext GetServer(string name)
        {
            var s = manager.Servers.Servers.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
            return s == null ? null : Context(s);
        }

        internal ServerContext Context(ServerInstance s) { return contexts.GetValue(s, x => new ServerContext(x, ExtensionId)); }

        public event Func<IServerContext, Task> BeforeStart;
        public event Action<IServerContext, ConsoleLineInfo> Line;
        public event Action<IServerContext, StopInfo> Stopped;

        internal async Task RaiseBeforeStart(ServerInstance s)
        {
            var handlers = BeforeStart;
            if (handlers == null) return;
            foreach (Func<IServerContext, Task> h in handlers.GetInvocationList()) await h(Context(s));
        }

        internal void RaiseLine(ServerInstance s, ConsoleLine line)
        {
            var h = Line;
            if (h == null) return;
            var info = ServerContext.ToInfo(line.Text, line.Kind);
            foreach (Action<IServerContext, ConsoleLineInfo> d in h.GetInvocationList())
            {
                try { d(Context(s), info); } catch (Exception ex) { Log("erreur sur une ligne de console : " + ex.Message); }
            }
        }

        internal void RaiseStopped(ServerInstance s, int code, bool crashed)
        {
            var h = Stopped;
            if (h == null) return;
            var info = new StopInfo { ExitCode = code, Crashed = crashed };
            foreach (Action<IServerContext, StopInfo> d in h.GetInvocationList())
            {
                try { d(Context(s), info); } catch (Exception ex) { Log("erreur à l'arrêt du serveur : " + ex.Message); }
            }
        }

        public void Alert(IServerContext server, string key, string level, string title, string message)
        {
            manager.Alerts?.RaiseExternal(server?.Name, "ext-" + ExtensionId + "-" + key, level ?? "info", title, message);
        }

        public void Add(UiSlot slot, Type component, string title = null, Func<IServerContext, bool> when = null)
        {
            if (component == null || !typeof(Microsoft.AspNetCore.Components.IComponent).IsAssignableFrom(component))
                throw new ArgumentException("Le composant doit être un composant Razor.");
            manager.AddUi(new UiContribution { ExtensionId = ExtensionId, Slot = slot, Component = component, Title = title, When = when });
        }

        public void AddView(UiSlot slot, string title, Func<ViewContext, Task<View>> render, ViewFilter filter = null)
        {
            throw new NotSupportedException("Les vues sont réservées aux extensions isolées : mets « \"api\": 2 » dans extension.json.");
        }

        public void Refresh(string serverName = null) { manager.RequestRefresh(serverName); }

        public void Add(string name, string usage, string description, Func<ICommandContext, Task<int>> run)
        {
            if (string.IsNullOrWhiteSpace(name) || run == null) throw new ArgumentException("Commande invalide.");
            manager.AddCommand(new ExtensionCommand { ExtensionId = ExtensionId, Name = name.Trim().ToLowerInvariant(), Usage = usage, Description = description, Run = run });
        }

        public bool IsPortInUse(int port) { return PortChecker.IsInUse(port); }

        public async Task<IReadOnlyList<KeyValuePair<string, string>>> GetAddressesAsync()
        {
            var list = new List<KeyValuePair<string, string>>();
            foreach (var a in ConnectionMethods.GetLocalAddresses()) list.Add(new KeyValuePair<string, string>(a.Method, a.Address));
            string pub = await Network.GetPublicIpAsync();
            if (pub != null && !list.Any(x => x.Value == pub)) list.Add(new KeyValuePair<string, string>("Internet", pub));
            return list;
        }

        public void Log(string message) { Console.WriteLine("[" + ExtensionId + "] " + message); }
    }

    /// <summary>Un serveur vu par une extension.</summary>
    public class ServerContext : IServerContext
    {
        private readonly ServerInstance s;
        private readonly string extensionId;

        public ServerContext(ServerInstance s, string extensionId)
        {
            this.s = s;
            this.extensionId = extensionId;
            Addons = new AddonAdapter(s);
        }

        public ServerInstance Instance { get { return s; } }
        public string Name { get { return s.Name; } }
        public string Folder { get { return s.WorkDir; } }
        public string GameId { get { return s.Profile?.Id; } }
        public string GameName { get { return s.Profile?.Name; } }
        public bool IsMinecraftJava
        {
            get { return s.Profile != null && s.Profile.UsesJava && string.Equals(s.Profile.JavaVersionSource, "minecraft", StringComparison.OrdinalIgnoreCase); }
        }
        public bool IsRunning { get { return s.IsProcessAlive; } }
        public int? Port { get { return s.GetPort(); } }
        public IAddonManager Addons { get; }
        public IDictionary<string, string> LaunchEnvironment { get { return s.LaunchEnvironment; } }

        public Task SendCommandAsync(string command)
        {
            s.SendCommand(command);
            return Task.CompletedTask;
        }

        public void Info(string message) { s.Info(message); }
        public void Warn(string message) { s.WarnPublic(message); }
        public Task RestartAsync() { s.Restart(); return Task.CompletedTask; }

        public IReadOnlyList<ConsoleLineInfo> RecentLines(int count)
        {
            return s.GetLogSnapshot(count).Select(raw =>
            {
                string text;
                var kind = ServerInstance.DecodeKind(raw, out text);
                return ToInfo(text, kind);
            }).ToList();
        }

        internal static ConsoleLineInfo ToInfo(string text, LineKind kind)
        {
            return new ConsoleLineInfo { Text = text, Kind = kind.ToString().ToLowerInvariant() };
        }

        private static readonly JsonSerializerOptions DataJson = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };

        public T GetData<T>() where T : class
        {
            string json;
            if (s.Settings.ExtensionData == null || !s.Settings.ExtensionData.TryGetValue(extensionId, out json) || string.IsNullOrEmpty(json)) return null;
            try { return JsonSerializer.Deserialize<T>(json, DataJson); }
            catch { return null; }
        }

        public void SetData<T>(T data) where T : class
        {
            if (s.Settings.ExtensionData == null) s.Settings.ExtensionData = new Dictionary<string, string>();
            if (data == null) s.Settings.ExtensionData.Remove(extensionId);
            else s.Settings.ExtensionData[extensionId] = JsonSerializer.Serialize(data);
            s.SaveSettings();
        }
    }

    /// <summary>Plugins et mods d'un serveur, par le gestionnaire du launcher (Modrinth).</summary>
    public class AddonAdapter : IAddonManager
    {
        private readonly ServerInstance s;
        public AddonAdapter(ServerInstance s) { this.s = s; }

        private AddonContext Ctx { get { return ModManager.GetContext(s); } }
        public bool Supported { get { return Ctx.Supported; } }
        public string Reason { get { return Ctx.Reason; } }
        public string Loader { get { return Ctx.LoaderName; } }
        public string GameVersion { get { return Ctx.GameVersion; } }
        public string FolderName { get { return Ctx.FolderName; } }
        public string FolderPath { get { var c = Ctx; return c.FolderName == null ? null : Path.Combine(s.WorkDir, c.FolderName); } }

        public IReadOnlyList<string> Files
        {
            get
            {
                string f = FolderPath;
                if (f == null || !Directory.Exists(f)) return new List<string>();
                return Directory.GetFiles(f, "*.jar").Concat(Directory.GetFiles(f, "*.jar" + ModManager.DisabledSuffix)).Select(Path.GetFileName).OrderBy(n => n).ToList();
            }
        }

        public Task InstallFromModrinthAsync(string projectSlug, Action<string> log)
        {
            return ModManager.InstallAsync(s, projectSlug, log ?? (_ => { }));
        }

        public async Task<int> UpdateAsync(string fileNamePrefix, Action<string> log)
        {
            var list = await ModManager.ListAsync(s, true);
            int n = 0;
            foreach (var a in list.Installed.Where(a => a.UpdateAvailable && a.FileName.StartsWith(fileNamePrefix ?? "", StringComparison.OrdinalIgnoreCase)))
            {
                var done = await ModManager.UpdateAsync(s, a.FileName, log ?? (_ => { }));
                n += done.Count;
            }
            return n;
        }

        public void SetEnabled(string fileName, bool enabled) { ModManager.SetEnabled(s, fileName, enabled); }
    }
}
