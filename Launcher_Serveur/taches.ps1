# ─────────────────────────────────────────────────────────────────────────────
#  Tâches à faire sur ce PC après les modifications du launcher.
#  Claude met ce script à jour quand il reste quelque chose à faire de ton côté.
#
#  Utilisation (dans PowerShell, depuis ce dossier) :
#      .\taches.ps1                          (tout, en demandant avant chaque étape)
#      .\taches.ps1 -Linux moi@192.168.1.20  (met aussi à jour lsrv sur la machine Linux)
#      .\taches.ps1 -Oui                     (sans poser de questions)
#
#  Chaque étape peut être relancée sans risque : ce qui est déjà fait est sauté.
#
#  Étapes actuelles :
#    1. Extensions : range les anciens fichiers .razor (plus utilisés depuis l'isolation)
#       dans _a_supprimer — rien n'est supprimé.
#    2. Extensions : publie les extensions et le catalogue sur GitHub (publier-extensions.ps1).
#    3. Linux : fabrique lsrv-linux.tar.gz, puis l'installe sur la machine Linux
#       (copie + « sudo sh install.sh », qui active aussi les limites processeur/mémoire).
# ─────────────────────────────────────────────────────────────────────────────
param(
    [string]$Linux,        # adresse SSH de la machine Linux, ex : moi@192.168.1.20 (vide = demandée)
    [switch]$Oui,          # répondre oui à tout
    [switch]$SansExtensions,
    [switch]$SansLinux
)

$ErrorActionPreference = "Stop"
$racine = Split-Path $PSScriptRoot -Parent                 # dossier qui contient Launcher_Serveur, Extensions…
$extensions = Join-Path $racine "Extensions"
$linuxProjet = Join-Path $racine "Launcher_Serveur.Linux"
$corbeille = Join-Path $racine "_a_supprimer"

function Titre([string]$t) { Write-Host ""; Write-Host "──── $t" -ForegroundColor Cyan }
function Ok([string]$t) { Write-Host "  ✓ $t" -ForegroundColor Green }
function Info([string]$t) { Write-Host "  $t" }
function Attention([string]$t) { Write-Host "  ! $t" -ForegroundColor Yellow }
function Demander([string]$question) {
    if ($Oui) { return $true }
    $r = Read-Host "  $question (O/n)"
    return ($r -eq "" -or $r -match '^[oOyY]')
}

$bilan = New-Object System.Collections.ArrayList

# ───────── 1. Anciens fichiers .razor des extensions ─────────
if (-not $SansExtensions -and (Test-Path $extensions)) {
    Titre "1/3  Anciens fichiers .razor des extensions"
    # Sécurité : seulement si aucun projet d'extension n'utilise encore Razor
    $razorSdk = Get-ChildItem $extensions -Recurse -Filter *.csproj | Where-Object { $_.FullName -notmatch '\\(bin|obj)\\' } |
        Where-Object { (Get-Content $_.FullName -Raw) -match 'Microsoft\.NET\.Sdk\.Razor' }
    $fichiers = @(Get-ChildItem $extensions -Recurse -Filter *.razor | Where-Object { $_.FullName -notmatch '\\(bin|obj|\.git)\\' })
    if ($razorSdk) {
        Attention "Une extension utilise encore Razor ($($razorSdk[0].Directory.Name)) : je ne touche à rien."
        [void]$bilan.Add("Fichiers .razor : laissés (une extension utilise encore Razor)")
    }
    elseif ($fichiers.Count -eq 0) {
        Ok "Déjà fait : plus aucun fichier .razor."
        [void]$bilan.Add("Fichiers .razor : déjà rangés")
    }
    else {
        foreach ($f in $fichiers) { Info $f.FullName.Substring($extensions.Length + 1) }
        if (Demander "Ranger ces $($fichiers.Count) fichiers dans _a_supprimer ?") {
            $dest = Join-Path $corbeille ("extensions-razor-" + (Get-Date -Format "yyyy-MM-dd_HH-mm"))
            foreach ($f in $fichiers) {
                $rel = $f.FullName.Substring($extensions.Length + 1)
                $cible = Join-Path $dest $rel
                New-Item -ItemType Directory -Force -Path (Split-Path $cible) | Out-Null
                Move-Item -LiteralPath $f.FullName -Destination $cible
            }
            Ok "$($fichiers.Count) fichiers rangés dans $dest"
            [void]$bilan.Add("Fichiers .razor : $($fichiers.Count) rangés dans _a_supprimer")
        }
        else { [void]$bilan.Add("Fichiers .razor : pas faits (refusé)") }
    }
}

# ───────── 2. Publication des extensions ─────────
if (-not $SansExtensions -and (Test-Path (Join-Path $extensions "publier-extensions.ps1"))) {
    Titre "2/3  Publication des extensions sur GitHub"
    Info "Compile les extensions, crée la release et envoie catalogue.json (et le rangement de l'étape 1)."
    if (Demander "Publier maintenant ?") {
        & (Join-Path $extensions "publier-extensions.ps1")
        if ($LASTEXITCODE -and $LASTEXITCODE -ne 0) { throw "La publication des extensions a échoué (voir les messages au-dessus)." }
        Ok "Extensions publiées."
        [void]$bilan.Add("Extensions : publiées")
    }
    else { [void]$bilan.Add("Extensions : pas publiées (refusé)") }
}

# ───────── 3. lsrv sur la machine Linux ─────────
if (-not $SansLinux -and (Test-Path (Join-Path $linuxProjet "publier-linux.ps1"))) {
    Titre "3/3  Mise à jour de lsrv sur la machine Linux"
    $paquet = Join-Path $linuxProjet "dist\lsrv-linux.tar.gz"
    if (Demander "Fabriquer le paquet Linux (quelques minutes) ?") {
        & (Join-Path $linuxProjet "publier-linux.ps1")
        if ($LASTEXITCODE -and $LASTEXITCODE -ne 0) { throw "La fabrication de lsrv a échoué." }
        Set-Location $PSScriptRoot
    }
    if (-not (Test-Path $paquet)) {
        Attention "Pas de paquet : étape sautée."
        [void]$bilan.Add("lsrv : pas fait (paquet absent)")
    }
    else {
        if (-not $Linux -and -not $Oui) {
            Info "Adresse SSH de la machine Linux (ex : moi@192.168.1.20), ou Entrée pour le faire à la main :"
            $Linux = Read-Host "  Adresse"
        }
        $ssh = Get-Command ssh -ErrorAction SilentlyContinue
        $scp = Get-Command scp -ErrorAction SilentlyContinue
        if ($Linux -and $Linux -notmatch '^[A-Za-z0-9._-]+@[A-Za-z0-9.:_-]+$') {
            Attention "Adresse « $Linux » pas reconnue (attendu : utilisateur@machine)."
            $Linux = ""
        }
        if ($Linux -and $ssh -and $scp) {
            $ErrorActionPreference = "Continue"
            Info "Copie du paquet vers $Linux…"
            scp $paquet "${Linux}:lsrv-linux.tar.gz"
            if ($LASTEXITCODE -ne 0) { throw "La copie vers $Linux a échoué (machine allumée ? SSH activé ?)." }
            Info "Installation (le mot de passe sudo peut être demandé)…"
            ssh -t $Linux "rm -rf lsrv && tar -xzf lsrv-linux.tar.gz && cd lsrv && sudo sh install.sh"
            if ($LASTEXITCODE -ne 0) { throw "L'installation sur $Linux a échoué (voir les messages au-dessus)." }
            $ErrorActionPreference = "Stop"
            Ok "lsrv est à jour sur $Linux."
            [void]$bilan.Add("lsrv : mis à jour sur $Linux")
        }
        else {
            if ($Linux -and -not $ssh) { Attention "SSH n'est pas installé sur ce PC (Paramètres → Applications → Fonctionnalités facultatives → Client OpenSSH)." }
            Info "À faire à la main : copie ce fichier sur la machine Linux"
            Info "  $paquet"
            Info "puis lance là-bas :"
            Info "  tar -xzf lsrv-linux.tar.gz && cd lsrv && sudo sh install.sh"
            [void]$bilan.Add("lsrv : paquet prêt, installation à faire à la main")
        }
    }
}

Titre "Bilan"
foreach ($b in $bilan) { Info $b }
Write-Host ""
