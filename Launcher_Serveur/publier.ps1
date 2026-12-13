# ─────────────────────────────────────────────────────────────────────────────
#  Publie une nouvelle version du launcher sur GitHub (mises à jour automatiques)
#
#  Utilisation (dans PowerShell, depuis ce dossier) :
#      .\publier.ps1 -Version 2.1.0
#
#  La première fois seulement :
#      1. Installe l'outil Velopack :   dotnet tool install -g vpk
#      2. Crée un dépôt sur GitHub (ex : Launcher_Serveur), puis mets son adresse ci-dessous
#      3. Crée un jeton GitHub (Settings → Developer settings → Fine-grained tokens,
#         droit « Contents : Read and write » sur ce dépôt) et mets-le dans la variable
#         d'environnement GITHUB_TOKEN :   setx GITHUB_TOKEN "github_pat_..."
#         (ferme et rouvre PowerShell ensuite)
# ─────────────────────────────────────────────────────────────────────────────
param(
    [Parameter(Mandatory = $true)][string]$Version,
    [string]$Repo = "https://github.com/TON-PSEUDO/Launcher_Serveur"
)

$ErrorActionPreference = "Stop"
Set-Location $PSScriptRoot

if ($Version -notmatch '^\d+\.\d+\.\d+$') { throw "La version doit ressembler à 2.1.0" }
if ($Repo -match "TON-PSEUDO") { throw "Ouvre publier.ps1 et remplace TON-PSEUDO par ton pseudo GitHub (ligne `$Repo)." }
if (-not $env:GITHUB_TOKEN) { throw "La variable GITHUB_TOKEN est vide (voir les explications en haut du script)." }
if (-not (Get-Command vpk -ErrorAction SilentlyContinue)) { throw "vpk n'est pas installé : dotnet tool install -g vpk" }

$publish = Join-Path $PSScriptRoot "bin\publier\app"
$releases = Join-Path $PSScriptRoot "bin\publier\releases"
if (Test-Path $publish) { Remove-Item $publish -Recurse -Force }
New-Item -ItemType Directory -Force -Path $releases | Out-Null

Write-Host "1/4  Compilation de la version $Version…" -ForegroundColor Cyan
dotnet publish Launcher_Serveur.csproj -c Release -r win-x64 --self-contained true -p:Version=$Version -o $publish
if ($LASTEXITCODE -ne 0) { throw "La compilation a échoué." }

Write-Host "2/4  Récupération des versions déjà publiées (pour les mises à jour légères)…" -ForegroundColor Cyan
vpk download github --repoUrl $Repo --token $env:GITHUB_TOKEN -o $releases
# (normal si c'est la toute première publication)

Write-Host "3/4  Création de l'installateur et du paquet de mise à jour…" -ForegroundColor Cyan
vpk pack --packId Launcher_Serveur --packVersion $Version --packDir $publish --mainExe Launcher_Serveur.exe `
    --packTitle "Launcher de serveurs" --outputDir $releases
if ($LASTEXITCODE -ne 0) { throw "vpk pack a échoué." }

Write-Host "4/4  Envoi sur GitHub…" -ForegroundColor Cyan
$uploadArgs = @("upload", "github", "--repoUrl", $Repo, "--token", $env:GITHUB_TOKEN, "-o", $releases,
                "--publish", "--releaseName", "Launcher de serveurs $Version", "--tag", "v$Version")
vpk @uploadArgs
if ($LASTEXITCODE -ne 0) { throw "L'envoi sur GitHub a échoué." }

Write-Host ""
Write-Host "Version $Version publiée !" -ForegroundColor Green
Write-Host "  • Installateur pour tes amis : $releases\Launcher_Serveur-win-Setup.exe"
Write-Host "  • Les launchers déjà installés se mettront à jour tout seuls."
