#!/bin/sh
# Installation de lsrv (launcher de serveurs de jeux, sans écran)
#
#   sudo sh install.sh            installe ou met à jour lsrv, et le lance au démarrage de la machine
#   sudo sh install.sh --remove   désinstalle lsrv (tes serveurs et réglages sont gardés)
#
# lsrv tourne avec ton utilisateur (pas root). Ses données sont dans ~/.local/share/lsrv.

set -e

BIN=/usr/local/bin/lsrv
UNIT=/etc/systemd/system/lsrv.service
HERE=$(cd "$(dirname "$0")" && pwd)

say()  { printf '%s\n' "$*"; }
fail() { printf '✗ %s\n' "$*" >&2; exit 1; }

[ "$(id -u)" -eq 0 ] || fail "Lance ce script avec sudo : sudo sh $0"

# L'utilisateur qui fera tourner lsrv : celui qui a tapé « sudo »
USER_NAME=${LSRV_USER:-${SUDO_USER:-}}
if [ -z "$USER_NAME" ] || [ "$USER_NAME" = "root" ]; then
    fail "Lance ce script depuis ton compte avec sudo (pas directement en root), ou indique le compte : sudo LSRV_USER=nom sh $0"
fi
USER_HOME=$(getent passwd "$USER_NAME" | cut -d: -f6)
USER_GROUP=$(id -gn "$USER_NAME")
[ -n "$USER_HOME" ] || fail "Compte « $USER_NAME » introuvable."
DATA="$USER_HOME/.local/share/lsrv"

# ───────── Désinstallation ─────────
if [ "$1" = "--remove" ] || [ "$1" = "remove" ]; then
    if [ -f "$UNIT" ]; then
        say "Arrêt de lsrv (les serveurs sont arrêtés proprement)…"
        systemctl disable --now lsrv >/dev/null 2>&1 || true
        rm -f "$UNIT"
        systemctl daemon-reload
    fi
    rm -f "$BIN"
    say "✓ lsrv est désinstallé."
    say "  Tes serveurs et réglages sont toujours dans $DATA (supprime ce dossier si tu n'en veux plus)."
    exit 0
fi

# ───────── Le bon exécutable pour cette machine ─────────
case "$(uname -m)" in
    x86_64|amd64)   ARCH=x64 ;;
    aarch64|arm64)  ARCH=arm64 ;;
    *) fail "Processeur non pris en charge : $(uname -m) (il faut un 64 bits : x86_64 ou ARM64)." ;;
esac
SRC=""
for f in "$HERE/lsrv-linux-$ARCH" "$HERE/lsrv"; do
    if [ -f "$f" ]; then SRC=$f; break; fi
done
[ -n "$SRC" ] || fail "Fichier lsrv-linux-$ARCH introuvable à côté de ce script."
if ! head -c 4 "$SRC" | grep -q "ELF"; then fail "$SRC n'est pas un exécutable Linux."; fi

command -v systemctl >/dev/null 2>&1 || fail "systemd est nécessaire pour lancer lsrv au démarrage. Sans systemd, copie juste le fichier et lance « lsrv up »."

UPDATE=0
[ -f "$BIN" ] && UPDATE=1

if [ $UPDATE -eq 1 ] && systemctl is-active --quiet lsrv; then
    say "Arrêt de lsrv pour la mise à jour (les serveurs sont arrêtés proprement)…"
    systemctl stop lsrv
fi

install -m 755 "$SRC" "$BIN"

cat > "$UNIT" <<EOF
[Unit]
Description=lsrv - launcher de serveurs de jeux
After=network-online.target
Wants=network-online.target

[Service]
Type=simple
User=$USER_NAME
Group=$USER_GROUP
Environment=LSRV_HOME=$DATA
WorkingDirectory=$USER_HOME
ExecStart=$BIN run
Restart=on-failure
RestartSec=5
# Port 80 autorisé (seulement pour obtenir un certificat avec « lsrv cert domain »)
AmbientCapabilities=CAP_NET_BIND_SERVICE
# lsrv arrête lui-même les serveurs de jeux (sauvegarde du monde) : on lui en laisse le temps
KillMode=mixed
# Permet à lsrv de limiter le processeur et la mémoire de chaque serveur (lsrv limit)
Delegate=yes
TimeoutStopSec=120

[Install]
WantedBy=multi-user.target
EOF

systemctl daemon-reload
systemctl enable --now lsrv >/dev/null 2>&1

# Attend que lsrv réponde
i=0
while [ $i -lt 30 ]; do
    if sudo -u "$USER_NAME" env LSRV_HOME="$DATA" "$BIN" status >/dev/null 2>&1; then break; fi
    sleep 1; i=$((i + 1))
done

say ""
if [ $UPDATE -eq 1 ]; then say "✓ lsrv est mis à jour ($("$BIN" version))."; else say "✓ lsrv est installé ($("$BIN" version)) et se lancera au démarrage de la machine."; fi

if ! sudo -u "$USER_NAME" env LSRV_HOME="$DATA" "$BIN" status >/dev/null 2>&1; then
    say "! lsrv ne répond pas encore. Regarde ce qui se passe avec : journalctl -u lsrv -e"
    exit 1
fi

if [ $UPDATE -eq 0 ]; then
    say ""
    say "Ouvre l'interface avec ce lien (sur ton PC ou ton téléphone) :"
    sudo -u "$USER_NAME" env LSRV_HOME="$DATA" "$BIN" link
fi

say ""
say "Commandes utiles (avec ton compte, sans sudo) :"
say "  lsrv            état des serveurs"
say "  lsrv link       lien pour ouvrir l'interface"
say "  lsrv help       toutes les commandes"

# ARK: Survival Ascended, Sons of the Forest, Enshrouded, V Rising : serveur Windows lancé avec Wine
if ! command -v wine >/dev/null 2>&1 && ! command -v wine64 >/dev/null 2>&1; then
    say ""
    say "Pour ARK: Survival Ascended, Sons of the Forest, Enshrouded et V Rising, installe aussi Wine :"
    if command -v apt-get >/dev/null 2>&1; then
        say "  sudo dpkg --add-architecture i386 && sudo apt update && sudo apt install wine wine64 xvfb"
    else
        say "  wine et xvfb, avec le gestionnaire de paquets de ta distribution"
    fi
fi

# SteamCMD (jeux Steam) a besoin des bibliothèques 32 bits
if [ "$ARCH" = "x64" ] && command -v apt-get >/dev/null 2>&1 && ! dpkg -s lib32gcc-s1 >/dev/null 2>&1; then
    say ""
    say "Pour les jeux Steam (Valheim, Rust, ARK…), installe aussi : sudo apt install lib32gcc-s1"
fi
