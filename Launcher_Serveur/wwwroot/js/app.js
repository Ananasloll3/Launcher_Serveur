// Petites fonctions JavaScript appelées depuis Blazor (défilement de la console, focus…)
// (sans écraser ce que d'autres scripts y ont déjà mis, comme la traduction)
window.launcher = Object.assign(window.launcher || {}, {
    scrollToBottom: function (el) {
        if (el) el.scrollTop = el.scrollHeight;
    },
    focus: function (el) {
        if (el) el.focus();
    },
    // Ctrl+S dans l'éditeur de configuration
    registerSave: function (el, dotnet) {
        if (!el || el._saveHooked) return;
        el._saveHooked = true;
        el.addEventListener('keydown', function (e) {
            if (e.ctrlKey && (e.key === 's' || e.key === 'S')) {
                e.preventDefault();
                dotnet.invokeMethodAsync('SaveFromShortcut');
            }
            if (e.key === 'Tab') {
                e.preventDefault();
                var s = el.selectionStart, end = el.selectionEnd;
                el.value = el.value.substring(0, s) + '    ' + el.value.substring(end);
                el.selectionStart = el.selectionEnd = s + 4;
                el.dispatchEvent(new Event('input'));
            }
        });
    }
});

// Lit l'image choisie dans un <input type=file>, la recadre en carré et la réduit (icône de serveur).
window.launcher.readImageAsIcon = function (input, size) {
    return new Promise(function (resolve) {
        var file = input && input.files && input.files[0];
        if (!file) { resolve(null); return; }
        var reader = new FileReader();
        reader.onerror = function () { resolve(null); };
        reader.onload = function () {
            var img = new Image();
            img.onerror = function () { resolve(null); };
            img.onload = function () {
                var side = Math.min(img.width, img.height);
                var canvas = document.createElement('canvas');
                canvas.width = canvas.height = size;
                var ctx = canvas.getContext('2d');
                // Les petites images (pixel art) restent nettes
                ctx.imageSmoothingEnabled = side > size * 2;
                ctx.imageSmoothingQuality = 'high';
                ctx.drawImage(img, (img.width - side) / 2, (img.height - side) / 2, side, side, 0, 0, size, size);
                resolve(canvas.toDataURL('image/png'));
                input.value = '';
            };
            img.src = reader.result;
        };
        reader.readAsDataURL(file);
    });
};

// Zone de commande de la console : Tab / ↑ / ↓ ne quittent pas le champ et ne déplacent pas le curseur
window.launcher.hookCommandInput = function (el) {
    if (!el || el._cmdHooked) return;
    el._cmdHooked = true;
    el.addEventListener('keydown', function (e) {
        if (e.key === 'Tab' || e.key === 'ArrowUp' || e.key === 'ArrowDown') e.preventDefault();
    });
};

// Raccourcis clavier globaux : seules les combinaisons connues de l'application sont interceptées
window.launcher.registerShortcuts = function (dotnet, keys) {
    if (window._shortcutsHooked) { window._shortcutsDotnet = dotnet; window._shortcutsKeys = keys; return; }
    window._shortcutsHooked = true;
    window._shortcutsDotnet = dotnet;
    window._shortcutsKeys = keys;
    document.addEventListener('keydown', function (e) {
        var key = e.key;
        if (e.code && e.code.indexOf('Digit') === 0) key = e.code.substring(5);   // AZERTY : Ctrl+& → Ctrl+1
        else if (e.code && e.code.indexOf('Key') === 0 && (e.ctrlKey || e.altKey)) key = e.code.substring(3);
        key = (key || '').toLowerCase();
        var withMod = e.ctrlKey || e.metaKey || e.altKey;
        var combo = (e.ctrlKey || e.metaKey ? 'ctrl+' : '') + (e.altKey ? 'alt+' : '') +
                    (e.shiftKey && (withMod || key.length > 1) ? 'shift+' : '') + key;
        var t = e.target;
        var typing = t && (t.tagName === 'INPUT' || t.tagName === 'TEXTAREA' || t.tagName === 'SELECT' || t.isContentEditable);
        // Pendant la saisie, seules les combinaisons avec Ctrl / Alt comptent
        if (typing && !(e.ctrlKey || e.metaKey || e.altKey)) return;
        if (window._shortcutsKeys.indexOf(combo) < 0) return;
        e.preventDefault();
        e.stopPropagation();
        window._shortcutsDotnet.invokeMethodAsync('OnKey', combo);
    }, true);
};

// Interface web : enregistre un fichier envoyé par le serveur (téléchargement du navigateur)
window.launcher.downloadStream = async function (fileName, streamRef) {
    var buffer = await streamRef.arrayBuffer();
    var url = URL.createObjectURL(new Blob([buffer]));
    var a = document.createElement('a');
    a.href = url;
    a.download = fileName || 'fichier';
    document.body.appendChild(a);
    a.click();
    a.remove();
    setTimeout(function () { URL.revokeObjectURL(url); }, 30000);
};

// Interface web : jeton de session gardé dans le navigateur
window.launcher.webSession = {
    get: function () { try { return localStorage.getItem('launcher.session'); } catch (e) { return null; } },
    set: function (v) { try { localStorage.setItem('launcher.session', v); } catch (e) { } },
    clear: function () { try { localStorage.removeItem('launcher.session'); } catch (e) { } },
    // Lien d'accès « https://…/#c=CODE » : on lit le code puis on l'efface de la barre d'adresse
    takeLinkCode: function () {
        var h = location.hash || '';
        if (h.indexOf('#c=') !== 0) return null;
        history.replaceState(null, '', location.pathname);
        return decodeURIComponent(h.substring(3));
    }
};

// Menus déroulants (« Plus ▾ », cloche…) : placés par rapport à la fenêtre pour ne jamais être coupés
// par le bord de la page ni passer sous la barre latérale.
(function () {
    function place(menu) {
        var dropdown = menu.closest('.dropdown');
        var button = dropdown && dropdown.querySelector(':scope > .btn');
        if (!button) return;
        var r = button.getBoundingClientRect();
        var vw = window.innerWidth, vh = window.innerHeight, margin = 8;
        menu.style.maxHeight = '';
        var w = Math.min(menu.offsetWidth, vw - margin * 2);
        var h = menu.offsetHeight;
        // Ouvert vers la droite depuis le bouton s'il y a la place, sinon vers la gauche ; toujours dans la fenêtre
        var left = r.left + w <= vw - margin ? r.left : r.right - w;
        left = Math.max(margin, Math.min(left, vw - w - margin));
        // En dessous s'il y a la place, sinon au-dessus, sinon on limite la hauteur
        var below = vh - r.bottom - margin - 6, above = r.top - margin - 6;
        var top;
        if (h <= below || below >= above) { top = r.bottom + 6; if (h > below) menu.style.maxHeight = below + 'px'; }
        else { top = Math.max(margin, r.top - 6 - Math.min(h, above)); if (h > above) menu.style.maxHeight = above + 'px'; }
        menu.style.left = left + 'px';
        menu.style.top = top + 'px';
    }
    function placeAll() { document.querySelectorAll('.dropdown-menu').forEach(place); }
    // Au plus une vérification par image affichée, quel que soit le nombre de changements dans la page
    var pending = false;
    function schedule() {
        if (pending) return;
        pending = true;
        requestAnimationFrame(function () {
            pending = false;
            var menus = document.getElementsByClassName('dropdown-menu');
            for (var i = 0; i < menus.length; i++) place(menus[i]);
        });
    }
    new MutationObserver(function () { schedule(); }).observe(document.documentElement, { childList: true, subtree: true });
    window.addEventListener('resize', schedule);
    document.addEventListener('scroll', function () { if (document.getElementsByClassName('dropdown-menu').length) schedule(); }, true);
    if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', placeAll); else placeAll();
})();

// Version sans écran : télécharge un fichier préparé par le launcher (lien à usage unique)
window.launcher.downloadUrl = function (url, fileName) {
    var a = document.createElement('a');
    a.href = url;
    a.download = fileName || '';
    document.body.appendChild(a);
    a.click();
    a.remove();
};
// Version sans écran : copier, ouvrir un lien
window.launcher.copyText = async function (text) {
    try { await navigator.clipboard.writeText(text); return true; }
    catch (e) {
        try {
            var t = document.createElement('textarea');
            t.value = text; t.style.position = 'fixed'; t.style.opacity = '0';
            document.body.appendChild(t); t.select();
            var ok = document.execCommand('copy'); t.remove(); return ok;
        } catch (e2) { return false; }
    }
};
window.launcher.openUrl = function (url) { window.open(url, '_blank', 'noopener'); };

// Échap ferme le menu déroulant ouvert, sinon la fenêtre du dessus (comme un clic à côté)
document.addEventListener('keydown', function (e) {
    if (e.key !== 'Escape' || e.defaultPrevented) return;
    var menus = document.querySelectorAll('.dropdown-backdrop');
    if (menus.length) { menus[menus.length - 1].click(); e.preventDefault(); return; }
    var modals = document.querySelectorAll('.modal-backdrop');
    if (modals.length) { modals[modals.length - 1].click(); e.preventDefault(); }
});
