using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Launcher_Serveur.Core.Hosts
{
    /// <summary>Les serveurs d'un ami, administrés à distance via une connexion chiffrée.</summary>
    public class RemoteServerHost : IServerHost, IDisposable
    {
        private RemoteClient client;
        private List<ServerVm> servers = new List<ServerVm>();
        private readonly object sync = new object();
        private Timer poll;

        public SavedConnection Connection { get; private set; }

        public event Action<string> Changed;
        public event Action<string, LineVm> Line;
        public event Action<AlertVm> Alert;

        public async Task<List<AlertVm>> AlertsAsync() { return await Req<List<AlertVm>>("alerts", null) ?? new List<AlertVm>(); }
        public event Action Disconnected;

        public RemoteServerHost(RemoteClient client, SavedConnection connection)
        {
            this.client = client;
            Connection = connection;
            Hook(client);
            // La liste complète est relue régulièrement ; les changements d'état arrivent aussi en direct
            poll = new Timer(async _ => { try { await RefreshAsync(); } catch { } }, null, 10000, 10000);
        }

        private void Hook(RemoteClient c)
        {
            c.EventReceived += OnEvent;
            c.Disconnected += OnClientDisconnected;
        }

        private void OnClientDisconnected()
        {
            // Plus de nouvelles de la machine : on n'affiche pas des états de serveurs périmés
            lock (sync) servers = new List<ServerVm>();
            RaiseChanged(null);
            SafeEvents.Raise(Disconnected);
        }

        /// <summary>Après une reconnexion : la machine reste la même dans l'interface, seule la connexion change.</summary>
        public async Task SwapAsync(RemoteClient fresh)
        {
            var old = client;
            if (old != null)
            {
                old.EventReceived -= OnEvent;
                old.Disconnected -= OnClientDisconnected;
                try { old.Dispose(); } catch { }
            }
            client = fresh;
            Hook(fresh);
            Status = null;
            try { await RefreshAsync(); } catch { }
            RaiseChanged(null);
        }

        /// <summary>Pourquoi la machine n'est pas connectée (« Reconnexion dans 30 s… »), null si tout va bien.</summary>
        public string Status { get; private set; }

        public void SetStatus(string text)
        {
            Status = text;
            RaiseChanged(null);
        }

        /// <summary>Le client actuel (pour savoir s'il a été remplacé).</summary>
        public RemoteClient Client { get { return client; } }

        public string Id { get { return Connection.Id; } }
        public string Title { get { return string.IsNullOrWhiteSpace(Connection.Name) ? client.HostName ?? "?" : Connection.Name; } }
        public bool IsRemote { get { return true; } }
        public RemoteRole Role { get { return client.Role; } }
        public bool Connected { get { return client.IsConnected; } }
        public string UserName { get { return client.UserName; } }
        public string ConnectionInfo { get { return client.ConnectedMethod + " (" + client.ConnectedAddress + ")"; } }

        public IReadOnlyList<ServerVm> Servers
        {
            get { lock (sync) return servers.ToList(); }
        }

        private void RaiseChanged(string name)
        {
            SafeEvents.Raise(Changed, name);
        }

        private void OnEvent(RemoteMessage e)
        {
            switch (e.Event)
            {
                case "alert":
                {
                    var a = e.DataAs<AlertVm>();
                    var h = Alert;
                    if (a != null) SafeEvents.Raise(h, a);
                    break;
                }
                case "line":
                {
                    var h = Line;
                    if (h != null) SafeEvents.Raise(h, e.Server, e.DataAs<LineVm>());
                    break;
                }
                case "summary":
                {
                    var vm = e.DataAs<ServerVm>();
                    if (vm == null) break;
                    lock (sync)
                    {
                        int i = servers.FindIndex(s => s.Name == vm.Name);
                        if (i >= 0) servers[i] = vm;
                    }
                    RaiseChanged(vm.Name);
                    break;
                }
                case "list":
                {
                    var ignored = RefreshAsync();
                    break;
                }
            }
        }

        public async Task RefreshAsync()
        {
            if (!client.IsConnected) return;
            var list = await client.RequestAsync<List<ServerVm>>("list") ?? new List<ServerVm>();
            lock (sync) servers = list;
            RaiseChanged(null);
        }

        private Task<T> Req<T>(string cmd, string server, RemoteArgs args = null) { return client.RequestAsync<T>(cmd, server, args); }
        private Task Do(string cmd, string server, RemoteArgs args = null) { return client.RequestAsync(cmd, server, args); }

        public Task<DetailsVm> GetDetailsAsync(string server) { return Req<DetailsVm>("details", server); }
        public async Task<List<LineVm>> SubscribeAsync(string server) { return await Req<List<LineVm>>("subscribe", server) ?? new List<LineVm>(); }
        public Task UnsubscribeAsync(string server) { return Do("unsubscribe", server); }
        public async Task<List<StatVm>> StatsAsync(string server) { return await Req<List<StatVm>>("stats", server) ?? new List<StatVm>(); }

        public Task<StartCheckVm> CheckStartAsync(string server) { return Req<StartCheckVm>("checkstart", server); }
        public Task StartAsync(string server, bool acceptEula, bool downloadJava)
        {
            return Do("start", server, new RemoteArgs { AcceptEula = acceptEula, DownloadJava = downloadJava });
        }
        public Task StopAsync(string server) { return Do("stop", server); }
        public Task RestartAsync(string server) { return Do("restart", server); }
        public Task KillAsync(string server) { return Do("kill", server); }
        public Task BackupAsync(string server) { return Do("backup", server); }
        public Task UpdateAsync(string server) { return Do("update", server); }
        public Task<VersionVm> VersionAsync(string server) { return Req<VersionVm>("version", server); }
        public Task UpgradeAsync(string server, string version, Games.Minecraft.AddonPlanVm plan = null) { return Do("upgrade", server, new RemoteArgs { Value = version, Plan = plan }); }
        public Task<Games.Minecraft.CompatReportVm> AddonCompatAsync(string server, string version) { return Req<Games.Minecraft.CompatReportVm>("addoncompat", server, new RemoteArgs { Value = version }); }
        public Task<string> WaitingAddonAsync(string server, string fileName, string action) { return Req<string>("addonwaiting", server, new RemoteArgs { File = fileName, Action = action }); }
        public Task RollbackVersionAsync(string server) { return Do("rollback", server); }
        public Task<VersionVm> SetUnstableAsync(string server, bool allow) { return Req<VersionVm>("setunstable", server, new RemoteArgs { Value = allow ? "1" : "0" }); }
        public Task<DetailsVm> SetSteamBranchAsync(string server, string branch) { return Req<DetailsVm>("setbranch", server, new RemoteArgs { Value = branch ?? "" }); }
        public Task<DetailsVm> SetLimitsAsync(string server, int cpuPercent, int memoryMb) { return Req<DetailsVm>("setlimits", server, new RemoteArgs { Cpu = cpuPercent, Memory = memoryMb }); }
        public Task<Games.Minecraft.WorldInfoVm> WorldInfoAsync(string server) { return Req<Games.Minecraft.WorldInfoVm>("worldinfo", server); }
        public Task<List<Games.Minecraft.PlayerPosVm>> PlayerPositionsAsync(string server) { return Req<List<Games.Minecraft.PlayerPosVm>>("playerpos", server); }
        public Task<Games.Minecraft.ZonePreviewVm> ZonePreviewAsync(string server, string backup, Games.Minecraft.ZoneVm zone) { return Req<Games.Minecraft.ZonePreviewVm>("zonepreview", server, new RemoteArgs { File = backup, Zone = zone }); }
        public Task<string> ZoneRestoreAsync(string server, string backup, Games.Minecraft.ZoneVm zone) { return Req<string>("zonerestore", server, new RemoteArgs { File = backup, Zone = zone }); }
        public Task<string> ZoneUndoAsync(string server) { return Req<string>("zoneundo", server); }
        public Task<Games.Minecraft.PregenVm> PregenStatusAsync(string server) { return Req<Games.Minecraft.PregenVm>("pregen", server); }
        public Task<string> PregenAsync(string server, string action, Games.Minecraft.PregenRequestVm request = null) { return Req<string>("pregenaction", server, new RemoteArgs { Action = action, Pregen = request }); }

        public Task CommandAsync(string server, string text) { return Do("command", server, new RemoteArgs { Text = text }); }
        public Task SayAsync(string server, string text) { return Do("say", server, new RemoteArgs { Text = text }); }
        public Task PlayerActionAsync(string server, string action, string player)
        {
            return Do("player", server, new RemoteArgs { Action = action, Player = player });
        }

        public Task<DetailsVm> SetProfileAsync(string server, string profileId) { return Req<DetailsVm>("setprofile", server, new RemoteArgs { ProfileId = profileId }); }
        public Task<DetailsVm> SetParamAsync(string server, string key, string value) { return Req<DetailsVm>("setparam", server, new RemoteArgs { Key = key, Value = value }); }
        public Task<DetailsVm> SetExtraAsync(string server, string value) { return Req<DetailsVm>("setextra", server, new RemoteArgs { Value = value }); }
        public Task<DetailsVm> ResetParamsAsync(string server) { return Req<DetailsVm>("resetparams", server); }
        public Task<DetailsVm> SetAutoAsync(string server, AutoVm auto) { return Req<DetailsVm>("setauto", server, new RemoteArgs { Auto = auto }); }

        public Task<string> ReadConfigAsync(string server, int index) { return Req<string>("readconfig", server, new RemoteArgs { Index = index }); }
        public Task WriteConfigAsync(string server, int index, string text) { return Do("writeconfig", server, new RemoteArgs { Index = index, Text = text }); }

        public async Task<List<BackupVm>> BackupsAsync(string server) { return await Req<List<BackupVm>>("backups", server) ?? new List<BackupVm>(); }
        public Task RestoreAsync(string server, string file) { return Do("restore", server, new RemoteArgs { File = file }); }
        public Task DeleteBackupAsync(string server, string file) { return Do("deletebackup", server, new RemoteArgs { File = file }); }

        public Task SetIconAsync(string server, string pngBase64) { return Do("seticon", server, new RemoteArgs { Data = pngBase64 }); }
        public Task<AddonsVm> AddonsAsync(string server, bool checkUpdates) { return Req<AddonsVm>("addons", server, new RemoteArgs { Check = checkUpdates }); }
        public Task<AddonSearchPageVm> SearchAddonsAsync(string server, string query, int offset, string source = null) { return Req<AddonSearchPageVm>("addonsearch", server, new RemoteArgs { Text = query, Offset = offset, Source = source }); }
        public Task<string> InstallAddonAsync(string server, string projectId, string source = null) { return Req<string>("addoninstall", server, new RemoteArgs { ProjectId = projectId, Source = source }); }
        public Task SetAddonEnabledAsync(string server, string file, bool enabled) { return Do("addonenable", server, new RemoteArgs { File = file, Enabled = enabled }); }
        public Task DeleteAddonAsync(string server, string file) { return Do("addondelete", server, new RemoteArgs { File = file }); }
        public Task<string> UpdateAddonsAsync(string server, string file) { return Req<string>("addonupdate", server, new RemoteArgs { File = file }); }
        public Task<Games.Workshop.WorkshopVm> WorkshopAsync(string server) { return Req<Games.Workshop.WorkshopVm>("workshop", server, new RemoteArgs()); }
        public Task<string> WorkshopAddAsync(string server, string text) { return Req<string>("workshopadd", server, new RemoteArgs { Text = text }); }
        public Task<List<Games.Workshop.WorkshopItemVm>> WorkshopSearchAsync(string server, string query, int page) { return Req<List<Games.Workshop.WorkshopItemVm>>("workshopsearch", server, new RemoteArgs { Text = query, Offset = page }); }
        public Task<string> WorkshopSetAsync(string server, List<Games.Workshop.WorkshopItemVm> items) { return Req<string>("workshopset", server, new RemoteArgs { Workshop = items }); }
        public Task<string> WorkshopRefreshAsync(string server) { return Req<string>("workshoprefresh", server, new RemoteArgs()); }

        public Task<FolderVm> FilesAsync(string server, string path) { return Req<FolderVm>("files", server, new RemoteArgs { Path = path }); }
        public Task<string> ReadFileAsync(string server, string path) { return Req<string>("fileread", server, new RemoteArgs { Path = path }); }
        public Task WriteFileAsync(string server, string path, string text) { return Do("filesave", server, new RemoteArgs { Path = path, Text = text }); }
        public Task<string> NewFolderAsync(string server, string parent, string name) { return Req<string>("filenewfolder", server, new RemoteArgs { Path = parent, Name = name }); }
        public Task<string> NewFileAsync(string server, string parent, string name) { return Req<string>("filenewfile", server, new RemoteArgs { Path = parent, Name = name }); }
        public Task<string> RenameFileAsync(string server, string path, string newName) { return Req<string>("filerename", server, new RemoteArgs { Path = path, Name = newName }); }
        public Task DeleteFileAsync(string server, string path) { return Do("filedelete", server, new RemoteArgs { Path = path }); }

        public async Task UploadAsync(string server, string path, Stream source, long length, Action<long> progress)
        {
            var buffer = new byte[LocalServerHost.ChunkSize];
            long offset = 0;
            while (true)
            {
                int read = 0;
                while (read < buffer.Length)
                {
                    int n = await source.ReadAsync(buffer, read, buffer.Length - read);
                    if (n <= 0) break;
                    read += n;
                }
                bool last = read < buffer.Length;
                await Do("fileupload", server, new RemoteArgs { Path = path, Offset = offset, Data = Convert.ToBase64String(buffer, 0, read), Final = last });
                offset += read;
                if (progress != null) progress(offset);
                if (last) break;
            }
        }

        public async Task DownloadAsync(string server, string path, Stream target, Action<long, long> progress)
        {
            long length = await Req<long>("filelength", server, new RemoteArgs { Path = path });
            long offset = 0;
            while (offset < length)
            {
                string data = await Req<string>("filechunk", server, new RemoteArgs { Path = path, Offset = offset, Count = LocalServerHost.ChunkSize });
                var chunk = Convert.FromBase64String(data ?? "");
                if (chunk.Length == 0) break;
                await target.WriteAsync(chunk, 0, chunk.Length);
                offset += chunk.Length;
                if (progress != null) progress(offset, length);
            }
        }

        public Task<UsersVm> UsersAsync() { return Req<UsersVm>("users", null); }
        public Task ResetTwoFactorAsync(string userId) { return Do("reset2fa", null, new RemoteArgs { UserId = userId }); }
        public Task<string> CreateUserAsync(string name, RemoteRole role, bool allServers, List<string> servers, Dictionary<string, string> serverRoles = null, List<string> allowedCommands = null)
        {
            return Req<string>("createuser", null, new RemoteArgs { Name = name, Role = role.ToString(), AllServers = allServers, Servers = servers, ServerRoles = serverRoles, AllowedCommands = allowedCommands });
        }
        public Task SetUserAsync(string userId, RemoteRole role, bool allServers, List<string> servers, Dictionary<string, string> serverRoles = null, List<string> allowedCommands = null)
        {
            return Do("setuser", null, new RemoteArgs { UserId = userId, Role = role.ToString(), AllServers = allServers, Servers = servers, ServerRoles = serverRoles, AllowedCommands = allowedCommands });
        }
        public Task DeleteUserAsync(string userId) { return Do("deleteuser", null, new RemoteArgs { UserId = userId }); }
        public Task<string> RegenerateCodeAsync(string userId) { return Req<string>("regentoken", null, new RemoteArgs { UserId = userId }); }

        public Task<MachineVm> MachineAsync() { return Req<MachineVm>("machine", null); }

        public void Dispose()
        {
            if (poll != null) { poll.Dispose(); poll = null; }
            client.EventReceived -= OnEvent;
            client.Disconnected -= OnClientDisconnected;
            client.Dispose();
        }
    }
}
