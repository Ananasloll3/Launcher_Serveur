using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;

namespace Launcher_Serveur.Core.Hosts
{
    /// <summary>
    /// Un ensemble de serveurs à administrer : ceux de ce PC (LocalServerHost) ou ceux d'un ami (RemoteServerHost).
    /// L'interface utilise uniquement ce contrat : elle marche donc pareil en local et à distance.
    /// </summary>
    public interface IServerHost
    {
        string Id { get; }
        string Title { get; }
        bool IsRemote { get; }
        RemoteRole Role { get; }
        bool Connected { get; }

        IReadOnlyList<ServerVm> Servers { get; }

        /// <summary>Un serveur a changé (nom), ou toute la liste (null).</summary>
        event Action<string> Changed;

        /// <summary>Nouvelle ligne de console (serveur, ligne).</summary>
        event Action<string, LineVm> Line;

        /// <summary>Nouvelle alerte (mémoire, serveur qui rame, disque, crash…).</summary>
        event Action<AlertVm> Alert;

        Task<List<AlertVm>> AlertsAsync();
        /// <summary>Processeur, mémoire et disque de la machine (administrateurs).</summary>
        Task<MachineVm> MachineAsync();

        Task RefreshAsync();

        Task<DetailsVm> GetDetailsAsync(string server);
        Task<List<LineVm>> SubscribeAsync(string server);
        Task UnsubscribeAsync(string server);
        Task<List<StatVm>> StatsAsync(string server);

        Task<StartCheckVm> CheckStartAsync(string server);
        Task StartAsync(string server, bool acceptEula, bool downloadJava);
        Task StopAsync(string server);
        Task RestartAsync(string server);
        Task KillAsync(string server);
        Task BackupAsync(string server);
        Task UpdateAsync(string server);

        // Version du serveur (Minecraft : Paper, Purpur, Fabric, Vanilla)
        Task<VersionVm> VersionAsync(string server);
        /// <summary>Met à jour en arrière-plan (version vide = dernière build de la version actuelle).</summary>
        Task UpgradeAsync(string server, string version, Games.Minecraft.AddonPlanVm plan = null);
        /// <summary>Bilan des plugins/mods pour une version de Minecraft.</summary>
        Task<Games.Minecraft.CompatReportVm> AddonCompatAsync(string server, string version);
        /// <summary>Plugin/mod en attente : « resume » (installer la version compatible et réactiver) ou « forget ».</summary>
        Task<string> WaitingAddonAsync(string server, string fileName, string action);
        Task RollbackVersionAsync(string server);
        /// <summary>Proposer (ou non) les versions de test pour ce serveur.</summary>
        Task<VersionVm> SetUnstableAsync(string server, bool allow);
        /// <summary>Jeux Steam : branche bêta (vide = version normale).</summary>
        Task<DetailsVm> SetSteamBranchAsync(string server, string branch);

        /// <summary>Limites de processeur (% de la machine) et de mémoire (Mo), 0 = sans limite.</summary>
        Task<DetailsVm> SetLimitsAsync(string server, int cpuPercent, int memoryMb);

        // Monde Minecraft : retour dans le temps d'une zone et prégénération
        Task<Games.Minecraft.WorldInfoVm> WorldInfoAsync(string server);
        Task<List<Games.Minecraft.PlayerPosVm>> PlayerPositionsAsync(string server);
        Task<Games.Minecraft.ZonePreviewVm> ZonePreviewAsync(string server, string backup, Games.Minecraft.ZoneVm zone);
        /// <summary>Remet la zone comme dans la sauvegarde (arrête et relance le serveur si besoin).</summary>
        Task<string> ZoneRestoreAsync(string server, string backup, Games.Minecraft.ZoneVm zone);
        /// <summary>Annule la dernière restauration de zone.</summary>
        Task<string> ZoneUndoAsync(string server);
        Task<Games.Minecraft.PregenVm> PregenStatusAsync(string server);
        /// <summary>« install », « start », « pause », « resume », « cancel », « empty-on », « empty-off ».</summary>
        Task<string> PregenAsync(string server, string action, Games.Minecraft.PregenRequestVm request = null);

        Task CommandAsync(string server, string text);
        Task SayAsync(string server, string text);
        Task PlayerActionAsync(string server, string action, string player);

        Task<DetailsVm> SetProfileAsync(string server, string profileId);
        Task<DetailsVm> SetParamAsync(string server, string key, string value);
        Task<DetailsVm> SetExtraAsync(string server, string value);
        Task<DetailsVm> ResetParamsAsync(string server);
        Task<DetailsVm> SetAutoAsync(string server, AutoVm auto);

        Task<string> ReadConfigAsync(string server, int index);
        Task WriteConfigAsync(string server, int index, string text);

        Task<List<BackupVm>> BackupsAsync(string server);
        Task RestoreAsync(string server, string file);
        Task DeleteBackupAsync(string server, string file);

        /// <summary>Change l'icône (PNG 64×64 en base64), ou la retire (null).</summary>
        Task SetIconAsync(string server, string pngBase64);

        // Mods et plugins (Minecraft, via Modrinth)
        Task<AddonsVm> AddonsAsync(string server, bool checkUpdates);
        Task<AddonSearchPageVm> SearchAddonsAsync(string server, string query, int offset, string source = null);
        Task<string> InstallAddonAsync(string server, string projectId, string source = null);
        Task SetAddonEnabledAsync(string server, string file, bool enabled);
        Task DeleteAddonAsync(string server, string file);
        /// <summary>Met à jour un fichier, ou tous si file est null.</summary>
        Task<string> UpdateAddonsAsync(string server, string file);

        // Mods du Workshop Steam / CurseForge (autres jeux)
        Task<Games.Workshop.WorkshopVm> WorkshopAsync(string server);
        Task<string> WorkshopAddAsync(string server, string text);
        Task<List<Games.Workshop.WorkshopItemVm>> WorkshopSearchAsync(string server, string query, int page);
        Task<string> WorkshopSetAsync(string server, List<Games.Workshop.WorkshopItemVm> items);
        Task<string> WorkshopRefreshAsync(string server);

        // Fichiers du serveur (chemins relatifs à son dossier, séparés par « / »)
        Task<FolderVm> FilesAsync(string server, string path);
        Task<string> ReadFileAsync(string server, string path);
        Task WriteFileAsync(string server, string path, string text);
        Task<string> NewFolderAsync(string server, string parent, string name);
        Task<string> NewFileAsync(string server, string parent, string name);
        Task<string> RenameFileAsync(string server, string path, string newName);
        Task DeleteFileAsync(string server, string path);
        Task UploadAsync(string server, string path, Stream source, long length, Action<long> progress);
        Task DownloadAsync(string server, string path, Stream target, Action<long, long> progress);

        Task<UsersVm> UsersAsync();
        /// <summary>Retire la double authentification d'une personne (téléphone perdu) : elle la refait à sa prochaine connexion web.</summary>
        Task ResetTwoFactorAsync(string userId);
        Task<string> CreateUserAsync(string name, RemoteRole role, bool allServers, List<string> servers, Dictionary<string, string> serverRoles = null, List<string> allowedCommands = null);
        Task SetUserAsync(string userId, RemoteRole role, bool allServers, List<string> servers, Dictionary<string, string> serverRoles = null, List<string> allowedCommands = null);
        Task DeleteUserAsync(string userId);
        Task<string> RegenerateCodeAsync(string userId);
    }
}
