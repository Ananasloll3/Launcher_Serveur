# Launcher de serveurs

Launcher de serveurs de jeux (Minecraft, Valheim, Palworld, Rust, ARK, Sons of the Forest…)
avec administration à distance. **.NET 10 + Blazor Hybrid** : le moteur est en C#, l'interface en Razor (HTML/CSS/C#).

## Organisation

```
Program.cs / MainForm.cs   Démarrage, fenêtre qui affiche l'interface, icône de notification
Components/                Interface (Razor)
  Layout/                  Structure : barre latérale, barre du haut
  Pages/                   Tableau de bord, Paramètres, Nouveau serveur
  Server/                  Page d'un serveur et ses onglets (Console, Joueurs, Paramètres…)
  Remote/                  Partage, serveurs d'amis, personnes autorisées, invitations, réglages de l'interface web
  Web/                     Interface web (navigateur / téléphone) : page de connexion et serveurs
  Shared/                  Composants communs (modale, dialogues, notifications, graphique)
Services/                  Services de l'interface (état, dialogues, fonctions Windows, notifications)
Core/                      Moteur
  Servers/                 Un serveur (lancement, arrêt, console, stats), la liste des serveurs,
                           la veille (faux serveur Minecraft) et les modèles / duplication
  Files/                   Explorateur de fichiers (enfermé dans le dossier du serveur)
  Updates/                 Mises à jour automatiques du launcher (Velopack + GitHub)
  Games/                   Profils de jeux, détection, installation (SteamCMD, Bedrock)
    Minecraft/             Version de Minecraft, téléchargement Paper / Vanilla / Fabric, mods et plugins (Modrinth)
  Java/                    Recherche et téléchargement de Java
  Net/                     Réseau : RCON, IP, Discord, méthodes de connexion (Hamachi, UPnP…)
  Remote/                  Accès à distance : protocole chiffré, hôte, client, utilisateurs, sessions web
  Hosts/                   Couche commune « ce PC » / « PC d'un ami » / « interface web » utilisée par l'interface
  Backups/                 Sauvegardes et restauration
  Platform/                Outils Windows (processus, Ctrl+C, ports, chemins, formats)
  Storage/                 Réglages et JSON
wwwroot/                   Page hôte, CSS (thème + responsive), petit JavaScript
publier.ps1                Publie une nouvelle version sur GitHub (mises à jour automatiques)
```

## Où sont les données ?

`%AppData%\Launcher_Serveur` : réglages, profils de jeux (JSON modifiables), Java téléchargés, SteamCMD,
personnes autorisées, journal de l'accès à distance et modèles de serveur (`Templates`). Les réglages de chaque serveur sont dans
`launcher_server.json`, dans le dossier du serveur.


## Publier une mise à jour du launcher

Les launchers installés avec `Setup.exe` vérifient tout seuls les « Releases » du dépôt GitHub
indiqué dans Paramètres → Mises à jour du launcher.

**Une seule fois :**
1. `dotnet tool install -g vpk`
2. Crée un dépôt GitHub (public, ex. `Launcher_Serveur`) et mets son adresse dans `publier.ps1` (ligne `$Repo`).
3. Crée un jeton GitHub : Settings → Developer settings → Fine-grained tokens → accès à ce dépôt,
   droit « Contents : Read and write ». Puis : `setx GITHUB_TOKEN "github_pat_..."` et rouvre PowerShell.

**À chaque nouvelle version :** `.\publier.ps1 -Version 2.1.0` (un numéro plus grand à chaque fois).
L'installateur à donner à tes amis est dans `bin\publier\releases\Launcher_Serveur-win-Setup.exe`.

Lancé depuis Visual Studio, le launcher ne se met pas à jour (normal : il faut l'avoir installé avec Setup.exe).

## Interface web

« Partager mes serveurs » → « Interface web » : le launcher sert un site HTTPS (port 27580 par défaut).
On s'y connecte avec un code d'accès (les mêmes codes et rôles que l'accès à distance), ou avec son lien
personnel / QR code. Toutes les actions passent par les mêmes vérifications de droits et le même journal.

Diagnostic : lancer le launcher avec la variable d'environnement `LAUNCHER_WEB_DEBUG=1` affiche les journaux du serveur web.

## Raccourcis clavier

`Ctrl+K` palette de commandes · `?` aide · `Ctrl+1…9` onglets · `/` console · `Ctrl+Maj+D/X/R/B` démarrer, arrêter, redémarrer, sauvegarder · `Alt+↑/↓` serveur précédent / suivant.
