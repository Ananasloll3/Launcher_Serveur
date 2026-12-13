using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace Launcher_Serveur.Core.Games
{
    /// <summary>Installe des serveurs : jeux Steam via SteamCMD (téléchargé automatiquement) et Minecraft Bedrock.</summary>
    public static class GameInstaller
    {
        private const string SteamCmdZip = "https://steamcdn-a.akamaihd.net/client/installer/steamcmd.zip";
        private const string SteamCmdLinux = "https://steamcdn-a.akamaihd.net/client/installer/steamcmd_linux.tar.gz";
        private const string BedrockLinks = "https://net-secondary.web.minecraft-services.net/api/v1.0/download/links";

        public static string DefaultSteamCmdFolder { get { return Path.Combine(AppSettings.AppDataFolder, "steamcmd"); } }

        /// <summary>Vérifie que SteamCMD est disponible, sinon le télécharge dans le dossier du launcher.</summary>
        public static async Task<string> EnsureSteamCmdAsync(AppSettings app, Action<string> log)
        {
            if (!string.IsNullOrWhiteSpace(app.SteamCmdPath) && File.Exists(app.SteamCmdPath)) return app.SteamCmdPath;

            string folder = DefaultSteamCmdFolder;
            string exe = Path.Combine(folder, Os.Windows ? "steamcmd.exe" : "steamcmd.sh");
            if (!File.Exists(exe) && !Os.Windows)
            {
                log("Téléchargement de SteamCMD…");
                Directory.CreateDirectory(folder);
                string tgz = Os.PrivateTempFile("steamcmd.tar.gz");
                await DownloadFileAsync(SteamCmdLinux, tgz, null);
                await Task.Run(() =>
                {
                    using (var file = File.OpenRead(tgz))
                    using (var gz = new GZipStream(file, CompressionMode.Decompress))
                        System.Formats.Tar.TarFile.ExtractToDirectory(gz, folder, true);
                    try { File.Delete(tgz); } catch { }
                });
                Os.MakeExecutable(exe);
                Os.MakeExecutable(Path.Combine(folder, "linux32", "steamcmd"));
                log("SteamCMD installé dans " + folder + " (il a besoin des bibliothèques 32 bits : sudo apt install lib32gcc-s1).");
            }
            if (!File.Exists(exe))
            {
                log("Téléchargement de SteamCMD…");
                Directory.CreateDirectory(folder);
                string zip = Os.PrivateTempFile("steamcmd.zip");
                await DownloadFileAsync(SteamCmdZip, zip, null);
                await Task.Run(() =>
                {
                    using (var archive = ZipFile.OpenRead(zip))
                        foreach (var entry in archive.Entries)
                            if (!string.IsNullOrEmpty(entry.Name)) entry.ExtractToFile(Path.Combine(folder, entry.Name), true);
                    try { File.Delete(zip); } catch { }
                });
                log("SteamCMD installé dans " + folder);
            }
            app.SteamCmdPath = exe;
            app.Save();
            return exe;
        }

        /// <summary>Installe ou met à jour un serveur Steam. progress reçoit un pourcentage (0-100).</summary>
        /// <param name="windowsBuild">Sous Linux : télécharge la version Windows (jeux lancés avec Wine).</param>
        /// <summary>branch : branche bêta de SteamCMD (vide = version normale).</summary>
        public static async Task<bool> InstallSteamAppAsync(string steamCmd, string appId, string folder, Action<string> log, Action<double> progress, bool windowsBuild = false, string branch = null)
        {
            // Le nom de branche finit sur la ligne de commande : lettres, chiffres, . _ - seulement
            if (!string.IsNullOrWhiteSpace(branch) && !Regex.IsMatch(branch, @"^[A-Za-z0-9._-]{1,64}$")) throw new ArgumentException("Nom de branche Steam invalide : " + branch);
            // « -beta public » remet la version normale si une branche avait été choisie avant
            string beta = string.IsNullOrWhiteSpace(branch) ? " -beta public" : " -beta " + branch.Trim();
            Directory.CreateDirectory(folder);
            var psi = new ProcessStartInfo
            {
                FileName = steamCmd,
                Arguments = (windowsBuild && !Platform.Os.Windows ? "+@sSteamCmdForcePlatformType windows " : "")
                            + "+force_install_dir \"" + folder.TrimEnd('\\', '/') + "\" +login anonymous +app_update " + appId + beta + " validate +quit",
                WorkingDirectory = Path.GetDirectoryName(steamCmd),
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            bool success = false;
            var progressRegex = new Regex(@"progress:\s*([\d.]+)", RegexOptions.IgnoreCase);
            using (var p = new Process { StartInfo = psi })
            {
                DataReceivedEventHandler onLine = (s, e) =>
                {
                    if (string.IsNullOrWhiteSpace(e.Data)) return;
                    string line = e.Data.Trim();
                    var m = progressRegex.Match(line);
                    double value;
                    if (m.Success && double.TryParse(m.Groups[1].Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out value))
                    {
                        if (progress != null) progress(Math.Min(100, value));
                        string what = line.IndexOf("verifying", StringComparison.OrdinalIgnoreCase) >= 0 ? "Vérification" :
                                      line.IndexOf("downloading", StringComparison.OrdinalIgnoreCase) >= 0 ? "Téléchargement" : "Installation";
                        log(what + " : " + value.ToString("0.0") + " %");
                    }
                    else log(line);
                    if (line.IndexOf("Success! App", StringComparison.OrdinalIgnoreCase) >= 0) success = true;
                };
                p.OutputDataReceived += onLine;
                p.ErrorDataReceived += onLine;
                p.Start();
                p.BeginOutputReadLine();
                p.BeginErrorReadLine();
                await Task.Run(() => p.WaitForExit());
                if (!success && p.ExitCode == 0 && Directory.EnumerateFileSystemEntries(folder).Any()) success = true;
            }
            return success;
        }

        /// <summary>Télécharge et extrait la dernière version du serveur Minecraft Bedrock (Windows).</summary>
        /// <summary>preview : version Preview (bêta) du serveur Bedrock.</summary>
        public static async Task<string> InstallBedrockAsync(string folder, Action<string> log, Action<double> progress, bool preview = false)
        {
            log(preview ? "Recherche de la dernière version Preview de Bedrock…" : "Recherche de la dernière version de Bedrock…");
            string wanted = (preview ? "serverBedrockPreview" : "serverBedrock") + (Os.Windows ? "Windows" : "Linux");
            string json = await Network.Client.GetStringAsync(BedrockLinks);
            var data = Json.ParseObject(json);
            var result = data != null ? data["result"] as Dictionary<string, object> : null;
            var links = result != null ? result["links"] as IEnumerable : null;
            string url = null;
            if (links != null)
                foreach (var l in links)
                {
                    var d = l as Dictionary<string, object>;
                    if (d != null && Convert.ToString(d["downloadType"]) == wanted) url = Convert.ToString(d["downloadUrl"]);
                }
            if (url == null) throw new Exception("Lien de téléchargement Bedrock introuvable.");

            var version = Regex.Match(url, @"bedrock-server-([\d.]+)\.zip");
            string number = version.Success ? version.Groups[1].Value : "";
            if (preview) log("Téléchargement de Bedrock Preview " + number + "…");
            else log("Téléchargement de Bedrock " + number + "…");
            Directory.CreateDirectory(folder);
            string zip = Os.PrivateTempFile("bedrock.zip");
            await DownloadFileAsync(url, zip, progress);
            log("Extraction…");
            await Task.Run(() =>
            {
                ZipFile.ExtractToDirectory(zip, folder);
                try { File.Delete(zip); } catch { }
                Os.MakeExecutable(Path.Combine(folder, "bedrock_server"));
            });
            return version.Success ? version.Groups[1].Value : "";
        }

        public static async Task DownloadFileAsync(string url, string path, Action<double> progress)
        {
            using (var response = await Network.Client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead))
            {
                response.EnsureSuccessStatusCode();
                long total = response.Content.Headers.ContentLength ?? 0;
                using (var input = await response.Content.ReadAsStreamAsync())
                using (var output = File.Create(path))
                {
                    var buffer = new byte[81920];
                    long done = 0;
                    int read;
                    while ((read = await input.ReadAsync(buffer, 0, buffer.Length)) > 0)
                    {
                        await output.WriteAsync(buffer, 0, read);
                        done += read;
                        if (progress != null && total > 0) progress(done * 100.0 / total);
                    }
                }
            }
        }
    }
}
