#!/usr/bin/env python3
"""Cherche les textes français affichés par le launcher (Razor + C#) et ajoute les nouveaux à textes.tsv.
Les phrases construites avec des « + » ou $"…{x}…" deviennent des modèles avec {0}, {1}…"""
import json, os, re, sys

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.dirname(HERE)
# Extensions officielles (dossier voisin) : leurs textes passent aussi par le launcher
EXTRA = [os.path.join(os.path.dirname(ROOT), 'Extensions')]
TSV = os.path.join(HERE, 'textes.tsv')

FRENCH = re.compile(r"[A-Za-zÀ-ÿœŒ]{2,}")
ACCENT = re.compile(r"[À-ÿœŒ«»…’]")
CODEISH = re.compile(r"^(https?:|/|\\|[\w.\-]+\.(jar|json|zip|exe|dll|txt|log|properties|yml|toml|cfg|sh|bat|lsx|css|js|png|conf|xml|ini|db)$|[\w\-]+$)", re.I)
SKIP_FILES = ('ExtensionProcess.cs', 'RpcChannel.cs', 'Protocol.cs', 'JobObject.cs')

# Mots seuls affichés tels quels (onglets, états, boutons…) : seulement des mots français, pas des identifiants
FRENCH_WORDS = set("""joueurs joueur fichiers fichier sauvegardes sauvegarde dossier paramètres configuration automatisation console
plugins mods carte diagnostic arrêté arrêter démarrer redémarrer démarrage arrêt installées installée installer installé
activé désactivé enregistrer annuler fermer ouvrir supprimer copier valider continuer retour suivant précédent oui non
lecteur modérateur propriétaire admin aucun aucune serveur serveurs monde mondes version versions chargement erreur
attention avertissement info nom adresse port mémoire processeur joueurs mot actualiser rechercher modifier ajouter
retirer réinitialiser télécharger envoyer exporter importer dupliquer renommer nouveau nouvelle dossiers jeu jeux
commande commandes statut état veille lancé lancement prêt prête terminé fini échec réussi automatique manuel
personnalisé personnalisée local internet tunnel compte comptes accès droits rôle rôles inviter invitation code codes
journal alertes alerte cloche extensions extension thème thèmes langue taille date heure minutes secondes heures jours
plus moins tout tous toutes rien inconnu inconnue autre autres sélectionner choisir parcourir vérifier
sauvegarder adresse appliquer minimale maximale minimum maximum vide choisi automatiquement ex exemple mo go ko
quitter redémarrage relancer recharger réessayer abandonner confirmer garder effacer vider afficher masquer cacher
voir lire écrire coller couper envoyé reçu reçus connecté connectés déconnecté hors ligne en marche démarré
mise jour jours semaine mois année maintenant jamais toujours souvent bientôt hier aujourd demain
""".split())

def frenchish(s):
    t = s.strip()
    if len(t) < 2 or not FRENCH.search(t):
        return False
    if '{' in t and not re.search(r"\{\d+\}", t):
        return False
    if ACCENT.search(t):
        return True
    t2 = re.sub(r"^[^\w«(]+\s*", "", t)
    if ' ' not in t2 and t2 != t and t2[:1].isupper() and t2.lower() in FRENCH_WORDS:
        return True
    if ' ' not in t:
        # Mot seul sans accent : garder les mots français courants (libellés de boutons…)
        return t[:1].isupper() and len(t) > 2 and t.isalpha() and not re.search(r"[A-Z]", t[1:]) and t.lower() in FRENCH_WORDS
    if CODEISH.match(t):
        return False
    words = re.findall(r"[a-zà-ÿ']+", t.lower())
    fr = {'le','la','les','de','des','du','un','une','et','ou','est','pour','sur','dans','avec','pas','ne','ce','cette','ton','ta','tes','il','elle','on','au','aux','en','à','qui','que','se','sa','son','ses','plus','tout','tous','serveur','serveurs','fichier','dossier','joueurs','joueur','mot','port','nom','monde','sauvegarde','sauvegardes','démarrer','arrêter','ici','si','par','sans','être'}
    return any(w in fr or w in FRENCH_WORDS for w in words)

# ───────── C# : littéraux, concaténations, chaînes interpolées ─────────

def read_literal(src, i):
    """Lit un littéral C# à la position i. Retourne (texte|None si non traduisible, modèle avec {n}, fin)."""
    interp = verbatim = False
    j = i
    while src[j] in '$@':
        if src[j] == '$': interp = True
        else: verbatim = True
        j += 1
    if src.startswith('"""', j):
        end = src.find('"""', j + 3)
        return None, None, end + 3
    assert src[j] == '"'
    j += 1
    out, holes, depth = [], [], 0
    while j < len(src):
        c = src[j]
        if interp and c == '{':
            if src[j+1:j+2] == '{': out.append('{'); j += 2; continue
            # trou : jusqu'à l'accolade fermante correspondante
            k, d = j + 1, 1
            while k < len(src) and d:
                if src[k] == '{': d += 1
                elif src[k] == '}': d -= 1
                elif src[k] == '"':
                    k += 1
                    while k < len(src) and src[k] != '"':
                        if src[k] == '\\': k += 1
                        k += 1
                k += 1
            out.append('\x00')
            j = k
            continue
        if interp and c == '}' and src[j+1:j+2] == '}': out.append('}'); j += 2; continue
        if verbatim:
            if c == '"':
                if src[j+1:j+2] == '"': out.append('"'); j += 2; continue
                return ''.join(out), None, j + 1
            out.append(c); j += 1; continue
        if c == '\\':
            n = src[j+1]
            out.append({'n': '\n', 't': '\t', '"': '"', '\\': '\\', 'r': '', '0': ''}.get(n, n))
            if n == 'u':
                out[-1] = chr(int(src[j+2:j+6], 16)); j += 6; continue
            j += 2; continue
        if c == '"':
            return ''.join(out), None, j + 1
        out.append(c); j += 1
    return None, None, j

def skip_ws(src, j):
    while j < len(src) and src[j] in ' \t\r\n': j += 1
    return j

def parse_operand(src, j):
    """Saute une expression jusqu'au prochain « + », « , », « ) », « ; » ou « : » de même niveau. Retourne la fin."""
    depth = 0
    while j < len(src):
        c = src[j]
        if c in '([{': depth += 1
        elif c in ')]}':
            if depth == 0: return j
            depth -= 1
        elif depth == 0 and c in '+,;:?\n':
            return j
        elif c == '"' or (c in '$@' and src[j+1:j+2] in '"$@'):
            _, _, j = read_literal(src, j); continue
        elif c == "'":
            j += 3 if src[j+1] != '\\' else 4; continue
        j += 1
    return j

def extract_cs(src, sink, where):
    i = 0
    n = len(src)
    while i < n:
        c = src[i]
        if src.startswith('//', i):
            i = src.find('\n', i); i = n if i < 0 else i; continue
        if src.startswith('/*', i):
            i = src.find('*/', i + 2); i = n if i < 0 else i + 2; continue
        if c == "'":
            i += 3 if src[i+1:i+2] != '\\' else 4; continue
        if c == '"' or (c in '$@' and src[i+1:i+2] in '"$@'):
            # chaîne : éventuellement précédée de « x + » et suivie de « + … + "…" »
            parts, j = [], i
            k = i - 1
            while k >= 0 and src[k] in ' \t\r\n': k -= 1
            if k > 0 and src[k] == '+' and src[k-1] not in '+':
                parts.append('\x00')
            text, _, j = read_literal(src, j)
            if text is None: i = j; continue
            parts.append(text)
            if len(parts) == 2 and not text.strip(): parts = []
            while True:
                k = skip_ws(src, j)
                if k < n and src[k] == '+' and src[k+1:k+2] != '+' and src[k+1:k+2] != '=':
                    k = skip_ws(src, k + 1)
                    if k < n and (src[k] == '"' or (src[k] in '$@' and src[k+1:k+2] in '"$@')):
                        t2, _, k2 = read_literal(src, k)
                        if t2 is None: break
                        parts.append(t2); j = k2; continue
                    end = parse_operand(src, k)
                    if end == k: break
                    parts.append('\x00'); j = end; continue
                break
            whole = ''.join(parts)
            add(sink, whole, where)
            i = j
            continue
        i += 1

def add(sink, text, where):
    holes = text.count('\x00')
    idx = iter(range(holes))
    t = re.sub('\x00', lambda m: '{' + str(next(idx)) + '}', text)
    # Modèles de remplacement des expressions régulières ($1…) : même chose que {1}…
    t = re.sub(r'\$(\d)', r'{\1}', t)
    core = t.strip()
    # Placeholders seuls ou presque : rien à traduire
    if not frenchish(re.sub(r"\{\d+\}", " ", core)):
        return
    if len(core) > 1200 or core.startswith('#'):
        return
    sink.setdefault(core, set()).add(where)

# ───────── Razor : textes du balisage ─────────

ATTRS = ('title', 'placeholder', 'alt', 'aria-label', 'label', 'Title', 'Label', 'Placeholder', 'Text', 'Help', 'Subtitle', 'Confirm', 'OkText', 'Message')

def extract_razor(src, sink, where):
    src = re.sub(r"@\*.*?\*@", "", src, flags=re.S)
    # Le code C# (blocs @code / @functions) est traité comme du C#
    for m in re.finditer(r"@(code|functions)\s*\{", src):
        extract_cs(src[m.end():], sink, where)
        src = src[:m.start()]
        break
    # Expressions et blocs C# dans le balisage : leurs chaînes
    extract_cs_in_markup(src, sink, where)
    # Textes entre balises
    markup = re.sub(r"<script.*?</script>|<style.*?</style>", "", src, flags=re.S)
    for m in re.finditer(r">([^<>]+)<", markup):
        seg = m.group(1)
        for piece in split_razor(seg):
            add(sink, re.sub(r"\s+", " ", piece), where)
    for m in re.finditer(r"\b(" + "|".join(ATTRS) + r")=\"([^\"@]*)\"", markup):
        add(sink, re.sub(r"\s+", " ", m.group(2)), where)

def split_razor(seg):
    """Coupe un texte de balisage aux expressions Razor (@x, @x.y, @(...), @if…) : chaque morceau est un nœud de texte."""
    out, buf, i = [], [], 0
    while i < len(seg):
        c = seg[i]
        if c == '@' and i + 1 < len(seg) and seg[i+1] == '@':
            buf.append('@'); i += 2; continue
        if c == '@':
            out.append(''.join(buf)); buf = []
            i += 1
            if i < len(seg) and seg[i] == '(':
                d = 0
                while i < len(seg):
                    if seg[i] == '(': d += 1
                    elif seg[i] == ')':
                        d -= 1
                        if d == 0: i += 1; break
                    i += 1
            else:
                while i < len(seg) and (seg[i].isalnum() or seg[i] in '_.'):
                    i += 1
                # appel de méthode : @Format(x)
                if i < len(seg) and seg[i] == '(':
                    d = 0
                    while i < len(seg):
                        if seg[i] == '(': d += 1
                        elif seg[i] == ')':
                            d -= 1
                            if d == 0: i += 1; break
                        i += 1
                if out and False: pass
            continue
        if c in '{}' or seg.startswith('else', i) and (i == 0 or not seg[i-1].isalpha()):
            out.append(''.join(buf)); buf = []; i += 1 if c in '{}' else 4; continue
        buf.append(c); i += 1
    out.append(''.join(buf))
    return [o for o in out if o.strip()]

def extract_cs_in_markup(src, sink, where):
    # Chaînes dans @( … ), @if ( … ), @onclick="…", attributs avec @
    for m in re.finditer(r'@\(|@if\s*\(|@foreach\s*\(|@switch|="@|=@\(|@\w+\(', src):
        start = m.end() - 1
        # on prend jusqu'à la fin de ligne : suffisant pour les littéraux
        end = src.find('\n', start)
        extract_cs(src[start:end if end > 0 else len(src)], sink, where)
    # Lignes C# dans des blocs @{ … } ou @if { … var x = "…" }
    for line in src.split('\n'):
        t = line.strip()
        if re.match(r'^(var |string |bool |int |if \(|else|case |return |\w+\.\w+\(|\w+ = )', t) and '"' in t and not t.startswith('<'):
            extract_cs(t, sink, where)

def main():
    sink = {}
    roots = [ROOT] + [r for r in EXTRA if os.path.isdir(r)]
    for base, _, files in (w for r in roots for w in os.walk(r)):
        if '/obj' in base or '/bin' in base or '/wwwroot' in base or '/Properties' in base:
            continue
        for f in files:
            p = os.path.join(base, f)
            rel = os.path.relpath(p, os.path.dirname(ROOT))
            if '/_' in '/' + rel.replace(os.sep, '/') and 'Extensions' in rel: continue
            if f in SKIP_FILES: continue
            if f in ('extension.json', 'catalogue.json'):
                # Noms et descriptions des extensions officielles (affichés sur la page Extensions)
                try:
                    data = json.load(open(p, encoding='utf-8'))
                    for e in (data.get('extensions', []) if f == 'catalogue.json' else [data]):
                        for k in ('name', 'description'):
                            if e.get(k): sink.setdefault(e[k].strip(), set()).add(rel)
                except Exception:
                    pass
                continue
            if f.endswith('.razor'):
                extract_razor(open(p, encoding='utf-8').read(), sink, rel)
            elif f.endswith('.cs'):
                extract_cs(open(p, encoding='utf-8').read(), sink, rel)
    items = sorted(sink.items(), key=lambda kv: (sorted(kv[1])[0], kv[0]))
    known, lines = set(), open(TSV, encoding='utf-8').read().split('\n')
    for line in lines:
        if line and not line.startswith('#'):
            known.add(line.split('\t')[0])
    enc = lambda t: t.replace('\\', '\\\\').replace('\t', '\\t').replace('\n', '\\n')
    new = [k for k, _ in items if enc(k) not in known]
    if '--liste' in sys.argv:
        for k in new: print(enc(k))
        return
    if new:
        with open(TSV, 'a', encoding='utf-8') as o:
            for k in new: o.write(enc(k) + '\t\t\n')
    print(len(items), "textes trouvés,", len(new), "nouveaux ajoutés à textes.tsv (à traduire : colonnes vides)")

main()
