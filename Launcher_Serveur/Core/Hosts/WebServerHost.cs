using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace Launcher_Serveur.Core.Hosts
{
    /// <summary>
    /// Les serveurs de ce PC vus par une personne connectée à l'interface web.
    /// Chaque action passe par RemoteHost.ExecuteAsync : mêmes droits, mêmes limites et même journal que l'accès à distance.
    /// </summary>
    public class WebServerHost : IServerHost, IDisposable
    {
        private readonly LocalServerHost local;
        private readonly RemoteHost remote;
        private readonly RemoteSession session;
        private readonly Action<string> onChanged;
        private readonly Action<string, LineVm> onLine;
        private readonly Action<AlertVm> onAlert;

        public event Action<string> Changed;
        public event Action<string, LineVm> Line;
        public event Action<AlertVm> Alert;

        public WebServerHost(LocalServerHost local, RemoteHost remote, RemoteUser user, string address)
        {
            this.local = local;
            this.remote = remote;
            session = new RemoteSession { User = user, Address = address };

            onChanged = name =>
            {
                if (name != null && !User.CanAccess(name)) return;
                var h = Changed;
                if (h != null) h(name);
            };
            onLine = (name, line) =>
            {
                bool subscribed;
                lock (session.Subscriptions) subscribed = session.Subscriptions.Contains(name);
                if (!subscribed || !User.CanAccess(name)) return;
                var h = Line;
                if (h != null) h(name, line);
            };
            onAlert = a =>
            {
                if (!LocalServerHost.CanSeeAlert(User, a)) return;
                var h = Alert;
                if (h != null) h(a);
            };
            local.Changed += onChanged;
            local.Line += onLine;
            local.Alert += onAlert;
        }

        public RemoteUser User { get { return session.User; } }
        public string Id { get { return "web"; } }
        public string Title { get { return remote.HostName; } }
        /// <summary>Vu comme « à distance » : l'interface cache tout ce qui touche au PC lui-même (dossiers, fenêtres Windows…).</summary>
        public bool IsRemote { get { return true; } }
        public RemoteRole Role { get { return User.RoleValue; } }
        public bool Connected { get { return true; } }

        public IReadOnlyList<ServerVm> Servers
        {
            get { return local.Servers.Where(s => User.CanAccess(s.Name)).Select(s => s.WithRole(User.RoleFor(s.Name))).ToList(); }
        }

        // ───────── Exécution avec contrôle des droits ─────────

        private async Task<T> Req<T>(string cmd, string server, RemoteArgs args = null)
        {
            object result = await remote.ExecuteAsync(session, new RemoteMessage { Cmd = cmd, Server = server, Args = args ?? new RemoteArgs() });
            if (result == null) return default(T);
            if (result is T) return (T)result;
            return Json.Deserialize<T>(Json.Serialize(result, false));
        }

        private Task Do(string cmd, string server, RemoteArgs args = null)
        {
            return remote.ExecuteAsync(session, new RemoteMessage { Cmd = cmd, Server = server, Args = args ?? new RemoteArgs() });
        }

        public Task RefreshAsync()
        {
            var h = Changed;
            if (h != null) h(null);
            return Task.CompletedTask;
        }

        public Task<List<AlertVm>> AlertsAsync() { return Req<List<AlertVm>>("alerts", null); }
        public Task<MachineVm> MachineAsync() { return Req<MachineVm>("machine", null); }

        public Task<DetailsVm> GetDetailsAsync(string server) { return Req<DetailsVm>("details", server); }
        public async Task<List<LineVm>> SubscribeAsync(string server) { return await Req<List<LineVm>>("subscribe", server) ?? new List<LineVm>(); }
        public Task UnsubscribeAsync(string server) { return Do("unsubscribe", server); }
        public async Task<List<StatVm>> StatsAsync(string server) { return await Req<List<StatVm>>("stats", server) ?? new List<StatVm>(); }

        public Task<StartCheckVm> CheckStartAsync(string server) { return Req<StartCheckVm>("checkstart", server); }
        public Task StartAsync(string server, bool acceptEula, bool downloadJava) { return Do("start", server, new RemoteArgs { AcceptEula = acceptEula, DownloadJava = downloadJava }); }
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
        public Task PlayerActionAsync(string server, string action, string player) { return Do("player", server, new RemoteArgs { Action = action, Player = player }); }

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

        public void Dispose()
        {
            local.Changed -= onChanged;
            local.Line -= onLine;
            local.Alert -= onAlert;
        }
    }
}
