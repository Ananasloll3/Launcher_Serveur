# ─────────────────────────────────────────────────────────────────────────────
#  Fabrique la version sans écran (lsrv) : Linux 64 bits, Linux ARM (Raspberry Pi…)
#  et une version de test pour Windows.
#
#  Utilisation (dans PowerShell, depuis ce dossier) :
#      .\publier-linux.ps1                 (version du projet)
#      .\publier-linux.ps1 -Version 2.1.0
#
#  Résultat dans le dossier « dist » :
#      lsrv-linux.tar.gz        à copier sur la machine Linux (contient install.sh)
#      windows-test\lsrv.exe   pour essayer sur ce PC (dans un terminal : .\lsrv run)
# ─────────────────────────────────────────────────────────────────────────────
param([string]$Version)

$ErrorActionPreference = "Stop"
Set-Location $PSScriptRoot

$dist = Join-Path $PSScriptRoot "dist"
$work = Join-Path $PSScriptRoot "bin\publier"
if (Test-Path $dist) { Remove-Item $dist -Recurse -Force }
if (Test-Path $work) { Remove-Item $work -Recurse -Force }
New-Item -ItemType Directory -Force -Path $dist | Out-Null

$extra = @()
if ($Version) {
    if ($Version -notmatch '^\d+\.\d+\.\d+$') { throw "La version doit ressembler à 2.1.0" }
    $extra = @("-p:Version=$Version")
}

$targets = @(
    @{ Rid = "linux-x64";   Name = "lsrv-linux-x64" },
    @{ Rid = "linux-arm64"; Name = "lsrv-linux-arm64" },
    @{ Rid = "win-x64";     Name = "windows-test\lsrv.exe" }
)
$i = 0
foreach ($t in $targets) {
    $i++
    Write-Host "$i/4  Compilation $($t.Rid)…" -ForegroundColor Cyan
    $out = Join-Path $work $t.Rid
    dotnet publish Launcher_Serveur.Linux.csproj -c Release -r $t.Rid -o $out @extra
    if ($LASTEXITCODE -ne 0) { throw "La compilation $($t.Rid) a échoué." }
    $exe = Get-ChildItem $out -File | Where-Object { $_.Name -eq "lsrv" -or $_.Name -eq "lsrv.exe" } | Select-Object -First 1
    $target = Join-Path $dist $t.Name
    New-Item -ItemType Directory -Force -Path (Split-Path $target) | Out-Null
    Copy-Item $exe.FullName $target
}

Write-Host "4/4  Paquet Linux…" -ForegroundColor Cyan
$pack = Join-Path $work "lsrv"
New-Item -ItemType Directory -Force -Path $pack | Out-Null
Copy-Item (Join-Path $dist "lsrv-linux-x64") $pack
Copy-Item (Join-Path $dist "lsrv-linux-arm64") $pack
# install.sh doit garder des fins de ligne Unix (LF)
$sh = [System.IO.File]::ReadAllText((Join-Path $PSScriptRoot "Packaging\install.sh")) -replace "`r`n", "`n"
[System.IO.File]::WriteAllText((Join-Path $pack "install.sh"), $sh, (New-Object System.Text.UTF8Encoding $false))
Copy-Item (Join-Path $PSScriptRoot "Packaging\LISEZ-MOI.txt") $pack
tar -czf (Join-Path $dist "lsrv-linux.tar.gz") -C $work lsrv
if ($LASTEXITCODE -ne 0) { throw "La création de lsrv-linux.tar.gz a échoué." }
Remove-Item (Join-Path $dist "lsrv-linux-x64"), (Join-Path $dist "lsrv-linux-arm64")

Write-Host ""
Write-Host "Terminé :" -ForegroundColor Green
Get-ChildItem $dist -Recurse -File | ForEach-Object { Write-Host ("  {0}  ({1:N0} Mo)" -f $_.FullName.Substring($dist.Length + 1), ($_.Length / 1MB)) }
Write-Host ""
Write-Host "Sur la machine Linux :"
Write-Host "  tar -xzf lsrv-linux.tar.gz && cd lsrv && sudo sh install.sh"
