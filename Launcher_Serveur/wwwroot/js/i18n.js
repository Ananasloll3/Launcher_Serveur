// Traduction de l'interface (anglais, chinois). Le launcher est écrit en français : chaque texte affiché est remplacé
// par sa traduction, au moment où il apparaît. Les textes viennent de Traductions/textes.tsv (servis par /i18n/<langue>.json).
// Ce qui ne doit pas être traduit (console, fichiers, champs, noms…) : [translate="no"] ou une des classes de SKIP.
(function () {
    'use strict';
    var L = window.launcher = window.launcher || {};
    var SKIP = 'script,style,textarea,input,select[data-notranslate],code,pre,.console,.console-view,.journal,.code-box,.mono,.editor,' +
               '.file-name,.notranslate,[translate="no"],[contenteditable="true"]';
    var ATTRS = ['placeholder', 'title', 'aria-label', 'alt'];
    var lang = 'fr', exact = new Map(), buckets = new Map(), cache = new Map();
    var texts = new WeakMap();   // nœud de texte → { orig, shown }
    var attrs = new WeakMap();   // élément → { attribut: { orig, shown } }
    var observer = null;

    function norm(s) { return s.replace(/[ \t]*\n[ \t]*/g, '\n').replace(/[ \t]+/g, ' ').trim(); }
    function flat(s) { return s.replace(/\s+/g, ' ').trim(); }
    function escapeRe(s) { return s.replace(/[.*+?^${}()|[\]\\]/g, '\\$&'); }

    function load(dict) {
        exact = new Map(); buckets = new Map(); cache = new Map();
        var key;
        for (key in dict.exact) if (Object.prototype.hasOwnProperty.call(dict.exact, key)) {
            exact.set(key, dict.exact[key]);
            var f = flat(key);
            if (f !== key && !exact.has(f)) exact.set(f, dict.exact[key]);
        }
        (dict.patterns || []).forEach(function (p) {
            var src = p[0], parts = src.split(/\{\d+\}/), holes = [];
            src.replace(/\{(\d+)\}/g, function (_, n) { holes.push(+n); return ''; });
            var re = new RegExp('^' + parts.map(function (x) { return escapeRe(x); }).join('([\\s\\S]*?)') + '$');
            var first = parts[0].length ? parts[0].charAt(0) : '';
            var item = { re: re, holes: holes, target: p[1], fixed: parts.join('').length };
            if (!buckets.has(first)) buckets.set(first, []);
            buckets.get(first).push(item);
        });
        // Les modèles les plus précis d'abord
        buckets.forEach(function (list) { list.sort(function (a, b) { return b.fixed - a.fixed; }); });
    }

    /** Partie variable d'un modèle : traduite si c'est un texte connu, ou une liste de textes connus (« a, b, c »). */
    function part(v) {
        var core = v.trim(), t = exact.get(core);
        if (t !== undefined) return v.replace(core, t);
        if (core.indexOf(', ') > 0) {
            var items = core.split(', '), done = 0;
            items = items.map(function (x) { var y = exact.get(x); if (y !== undefined) { done++; return y; } return x; });
            if (done > 0) return v.replace(core, items.join(lang === 'zh' ? '、' : ', '));
        }
        return v;
    }

    function byPattern(s) {
        var lists = [buckets.get(s.charAt(0)), buckets.get('')];
        for (var l = 0; l < lists.length; l++) {
            var list = lists[l];
            if (!list) continue;
            for (var i = 0; i < list.length; i++) {
                var p = list[i], m = p.re.exec(s);
                if (!m) continue;
                var values = {};
                p.holes.forEach(function (n, k) {
                    values[n] = part(m[k + 1]);
                });
                return p.target.replace(/\{(\d+)\}/g, function (_, n) { return values[n] !== undefined ? values[n] : ''; });
            }
        }
        return null;
    }

    /** Traduction d'un texte (null si inconnu). */
    function tr(s) {
        if (lang === 'fr') return null;
        var core = s.trim();
        if (core.length < 2 || !/[A-Za-zÀ-ÿ]/.test(core)) return null;
        if (cache.has(core)) return cache.get(core);
        var n = norm(core), t = exact.get(n);
        if (t === undefined) t = exact.get(flat(core));
        if (t === undefined) t = byPattern(n);
        if (t === null || t === undefined) { t = n !== flat(core) ? byPattern(flat(core)) : null; }
        // Texte sur plusieurs lignes (résumés) : ligne par ligne
        if ((t === null || t === undefined) && n.indexOf('\n') > 0) {
            var any = false, lines = n.split('\n').map(function (line) {
                var x = line.trim() ? (exact.get(line.trim()) || byPattern(line.trim())) : null;
                if (x) { any = true; return x; }
                return line;
            });
            if (any) t = lines.join('\n');
        }
        if (cache.size > 5000) cache.clear();
        cache.set(core, t === undefined ? null : t);
        return t === undefined ? null : t;
    }

    function skipped(el) {
        return el && el.closest && el.closest(SKIP) !== null;
    }

    function translateText(node) {
        var st = texts.get(node), value = node.nodeValue;
        if (!st) { st = { orig: value, shown: null }; texts.set(node, st); }
        else if (value !== st.shown) { st.orig = value; }     // Le launcher a changé le texte
        var t = lang === 'fr' ? null : tr(st.orig);
        var wanted = st.orig;
        if (t !== null) {
            var m = /^(\s*)[\s\S]*?(\s*)$/.exec(st.orig);
            wanted = m[1] + t + m[2];
        }
        st.shown = wanted;
        if (value !== wanted) node.nodeValue = wanted;
    }

    function translateAttr(el, name) {
        var map = attrs.get(el);
        if (!map) { map = {}; attrs.set(el, map); }
        var value = el.getAttribute(name), st = map[name];
        if (value === null) { delete map[name]; return; }
        if (!st) { st = map[name] = { orig: value, shown: null }; }
        else if (value !== st.shown) { st.orig = value; }
        var t = lang === 'fr' ? null : tr(st.orig);
        var wanted = t !== null ? t : st.orig;
        st.shown = wanted;
        if (value !== wanted) el.setAttribute(name, wanted);
    }

    function walk(root) {
        if (!root) return;
        if (root.nodeType === 3) { if (!skipped(root.parentElement)) translateText(root); return; }
        if (root.nodeType !== 1 && root.nodeType !== 9 && root.nodeType !== 11) return;
        if (root.nodeType === 1 && skipped(root)) return;
        var it = document.createTreeWalker(root, NodeFilter.SHOW_TEXT | NodeFilter.SHOW_ELEMENT, {
            acceptNode: function (n) {
                if (n.nodeType === 1) return n.matches(SKIP) ? NodeFilter.FILTER_REJECT : NodeFilter.FILTER_SKIP;
                return NodeFilter.FILTER_ACCEPT;
            }
        });
        var n;
        while ((n = it.nextNode())) translateText(n);
        var els = root.querySelectorAll ? root.querySelectorAll('[placeholder],[title],[aria-label],[alt]') : [];
        if (root.nodeType === 1 && root.hasAttribute) els = [root].concat(Array.prototype.slice.call(els));
        for (var i = 0; i < els.length; i++) {
            var el = els[i];
            if (el.closest && el.closest('[translate="no"],.notranslate')) continue;
            for (var a = 0; a < ATTRS.length; a++) if (el.hasAttribute(ATTRS[a])) translateAttr(el, ATTRS[a]);
        }
    }

    function onMutations(list) {
        for (var i = 0; i < list.length; i++) {
            var m = list[i];
            if (m.type === 'characterData') {
                if (!skipped(m.target.parentElement)) translateText(m.target);
            } else if (m.type === 'attributes') {
                if (!(m.target.closest && m.target.closest('[translate="no"],.notranslate'))) translateAttr(m.target, m.attributeName);
            } else {
                for (var j = 0; j < m.addedNodes.length; j++) walk(m.addedNodes[j]);
            }
        }
        observer.takeRecords();
    }

    function start() {
        if (observer) return;
        observer = new MutationObserver(onMutations);
        observer.observe(document.documentElement, { subtree: true, childList: true, characterData: true, attributes: true, attributeFilter: ATTRS });
    }

    function apply() {
        document.documentElement.lang = lang === 'zh' ? 'zh-CN' : lang;
        if (observer) observer.takeRecords();
        walk(document.body);
        if (!L.i18n.titleOrig) L.i18n.titleOrig = document.title;
        var t = tr(L.i18n.titleOrig);
        document.title = t !== null ? t : L.i18n.titleOrig;
        if (observer) observer.takeRecords();
    }

    function ready() { document.documentElement.classList.remove('i18n-pending'); }

    function storedLang() { try { return localStorage.getItem('launcher.lang'); } catch (e) { return null; } }

    L.i18n = {
        get lang() { return lang; },
        getLang: function () { return lang; },
        /** Change la langue de cette page. remember : la garder pour ce navigateur. */
        set: function (l, remember) {
            l = (l === 'en' || l === 'zh') ? l : 'fr';
            if (remember) { try { localStorage.setItem('launcher.lang', l); } catch (e) { } }
            if (l === 'fr') { lang = 'fr'; exact = new Map(); buckets = new Map(); cache = new Map(); apply(); ready(); return Promise.resolve(); }
            return fetch('i18n/' + l + '.json', { credentials: 'same-origin' })
                .then(function (r) { return r.ok ? r.json() : { exact: {}, patterns: [] }; })
                .then(function (dict) { lang = l; load(dict); start(); apply(); })
                .catch(function () { })
                .then(ready);
        },
        /** Traduit un texte (pour les messages construits en JavaScript). */
        t: function (s) { var t = tr(s); return t !== null ? t : s; },
        titleOrig: null
    };

    // Langue de départ : celle choisie dans ce navigateur, sinon celle du launcher (attribut data-lang de la page)
    // (fenêtre du launcher : data-lang-fixed, c'est le réglage du launcher qui décide)
    var fixed = document.documentElement.hasAttribute('data-lang-fixed');
    var initial = (fixed ? null : storedLang()) || document.documentElement.getAttribute('data-lang') || 'fr';
    // Sécurité : la page s'affiche même si le dictionnaire tarde
    setTimeout(ready, 1500);
    function boot() { L.i18n.set(initial, false); }
    if (document.body) boot(); else document.addEventListener('DOMContentLoaded', boot);
})();
