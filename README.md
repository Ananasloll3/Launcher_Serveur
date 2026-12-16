# Launcher de serveurs

Lance et gère tes serveurs de jeux (Minecraft Java et Bedrock, Valheim, Palworld, Rust, ARK, Sons of the Forest…) depuis une seule interface, sur Windows ou sur une machine Linux sans écran, et partage leur gestion avec tes amis.

## Le dépôt

| Dossier | Contenu |
| --- | --- |
| [`Launcher_Serveur/`](Launcher_Serveur/README.md) | Le launcher Windows (.NET 10, Blazor Hybrid) : le moteur en C# et l'interface en Razor. |
| `Launcher_Serveur.Linux/` | `lsrv`, la version Linux sans écran : le même moteur, piloté dans un navigateur ou avec la commande `lsrv`. |
| `Launcher_Serveur.Sdk/` | Le SDK des extensions (les extensions elles-mêmes sont dans le dépôt [Launcher_Serveur_Extensions](https://github.com/Ananasloll3/Launcher_Serveur_Extensions)). |

Les trois dossiers doivent rester côte à côte : le launcher et `lsrv` utilisent le SDK par un chemin relatif.

## Ce que fait le launcher

- **Serveurs** : reconnaissance du jeu, installation (SteamCMD, Paper, Purpur, Fabric, Forge, NeoForge, Bedrock), Java trouvé ou téléchargé tout seul, console, joueurs, fichiers, configuration.
- **Minecraft** : mise à jour en un clic avec retour arrière, vérification et mise à jour des plugins et mods avant de changer de version, TPS en direct, retour dans le temps d'une zone, prégénération du monde, modpack des joueurs.
- **Sauvegardes** : automatiques, restauration complète ou d'une seule zone, copies vers un autre disque ou le cloud.
- **Automatisation** : démarrage avec le launcher, redémarrage après un crash, redémarrage programmé, veille quand personne ne joue et réveil à la connexion.
- **Ressources** : limites de processeur et de mémoire par serveur, alerte d'espace disque, alertes de lag.
- **À plusieurs** : accès à distance chiffré avec rôles (lecteur, modo, admin, owner), plusieurs machines dans une même fenêtre, interface web (téléphone) avec double authentification, bot Discord.
- **Extensions** : carte du monde, pont Bedrock ↔ Java, analyse des crashs, thèmes.
- **Langues** : français, anglais, chinois (`Launcher_Serveur/Traductions/textes.tsv`).

## Compiler

Il faut le SDK .NET 10.

```
dotnet build Launcher_Serveur.Sdk
dotnet build Launcher_Serveur            # Windows
dotnet build Launcher_Serveur.Linux      # Linux (lsrv)
```

Publier une version : `Launcher_Serveur/publier.ps1` (Windows) et `Launcher_Serveur.Linux/publier-linux.ps1` (Linux).
L'installation de `lsrv` est expliquée dans `Launcher_Serveur.Linux/Packaging/LISEZ-MOI.txt`.
