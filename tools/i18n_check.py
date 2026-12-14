#!/usr/bin/env python3
"""Confere as traduções do PhantomOverlay.

Uso:  python tools/i18n_check.py [arquivos .axaml/.cs ...]      (sem arquivos = todos em src/)
      python tools/i18n_check.py --suspects arquivo.cs ...       (lista textos em português fora de L.T/L.F)

O texto em português é a chave. Para cada arquivo, junta:
  - .axaml: atributos Text, Content, Header, PlaceholderText, Watermark, ToolTip.Tip, Title, OnContent, OffContent
            e texto dentro de <Run>/<TextBlock>, quando não é binding ({...}) e tem letras;
  - .cs:    literais passados a L.T("...") e L.F("...").
e confere se cada um existe em src/PhantomOverlay.Core/i18n/*.en.json e *.es.json (todos os arquivos somados),
se os {0} {1:F1}... batem entre original e tradução e se há JSON inválido. Código de saída 1 se faltar algo.
"""
import glob
import json
import os
import re
import sys

ROOT = os.path.abspath(os.path.join(os.path.dirname(__file__), '..'))
I18N = os.path.join(ROOT, 'src', 'PhantomOverlay.Core', 'i18n')
LANGS = ['en', 'es']

ATTRS = ['Text', 'Content', 'Header', 'PlaceholderText', 'Watermark', 'ToolTip.Tip', 'Title', 'OnContent', 'OffContent']
ATTR_RE = re.compile(r'\s(?:' + '|'.join(re.escape(a) for a in ATTRS) + r')="([^"]*)"')
INNER_RE = re.compile(r'<(?:Run|TextBlock|Span|Bold|Italic)\b[^>]*>([^<]+)<')
CS_CALL_RE = re.compile(r'\bL\.[TF]\(\s*(@?)"((?:[^"\\]|\\.|"")*)"')
LETTER_RE = re.compile(r'[A-Za-zÀ-ÿ]')
PLACEHOLDER_RE = re.compile(r'\{(\d+)(?:[,:][^}]*)?\}')
PT_HINT_RE = re.compile(r'[ãõçáéíóúâêôàÃÕÇÁÉÍÓÚÂÊÔ]|\b(?:não|você|para|com|sem|uma|um|de|do|da|dos|das|em|no|na|ao|os|as|que|por|se|mais|ou|é|está|clique|abrir|fechar|salvar|erro|arquivo|pasta|disco|teste|nenhum|nenhuma)\b', re.I)


def xml_unescape(s):
    return (s.replace('&lt;', '<').replace('&gt;', '>').replace('&quot;', '"').replace('&apos;', "'")
             .replace('&#10;', '\n').replace('&#xA;', '\n').replace('&amp;', '&'))


def cs_unescape(s, verbatim):
    if verbatim:
        return s.replace('""', '"')
    out, i = [], 0
    esc = {'n': '\n', 't': '\t', 'r': '\r', '"': '"', '\\': '\\', '0': '\0', "'": "'"}
    while i < len(s):
        c = s[i]
        if c == '\\' and i + 1 < len(s):
            n = s[i + 1]
            if n == 'u' and i + 5 < len(s):
                out.append(chr(int(s[i + 2:i + 6], 16))); i += 6; continue
            out.append(esc.get(n, n)); i += 2; continue
        out.append(c); i += 1
    return ''.join(out)


def wanted(s):
    s = s.strip()
    return bool(s) and not s.startswith('{') and LETTER_RE.search(s) is not None


def keys_of(path):
    text = open(path, encoding='utf-8-sig').read()
    found = []
    if path.endswith('.axaml'):
        for m in ATTR_RE.finditer(text):
            v = xml_unescape(m.group(1))
            if wanted(v):
                found.append(v.strip())
        for m in INNER_RE.finditer(text):
            v = xml_unescape(m.group(1))
            if wanted(v):
                found.append(' '.join(v.split()))
    else:
        for m in CS_CALL_RE.finditer(text):
            v = cs_unescape(m.group(2), m.group(1) == '@')
            if v.strip() and LETTER_RE.search(v):  # em .cs, "{0} de {1}" também é texto (não binding)
                found.append(v)
    return found


def load_dicts(installer=False):
    """installer=True: só os installer.*.json (o instalador tem dicionário próprio); senão todos os outros."""
    dicts, problems = {}, []
    for lang in LANGS:
        d = {}
        for f in sorted(glob.glob(os.path.join(I18N, f'*.{lang}.json'))):
            if os.path.basename(f).startswith('installer.') != installer:
                continue
            try:
                part = json.load(open(f, encoding='utf-8-sig'))
            except Exception as e:
                problems.append(f'JSON inválido: {os.path.relpath(f, ROOT)}: {e}')
                continue
            for k, v in part.items():
                if k in d and d[k] != v:
                    problems.append(f'[{lang}] chave com traduções diferentes em arquivos diferentes: {k!r}')
                d[k] = v
        dicts[lang] = d
    return dicts, problems


def suspects(path):
    """Literais em .cs que parecem português e não estão dentro de L.T/L.F (nem em Trace/Log/comentários)."""
    out = []
    for no, line in enumerate(open(path, encoding='utf-8-sig'), 1):
        code = line.split('//')[0] if '"' not in line.split('//')[0][-1:] else line
        if re.search(r'Trace\.|Debug\.|Log\(|LogFile|\bthrow new\b.*Exception\(\$?"(?:[A-Z_]+)"', code):
            continue
        for m in re.finditer(r'(\$?@?)"((?:[^"\\]|\\.)*)"', code):
            lit = m.group(2)
            if not wanted(lit) or not PT_HINT_RE.search(lit):
                continue
            before = code[:m.start()]
            if re.search(r'L\.[TF]\(\s*$', before):
                continue
            out.append(f'{os.path.relpath(path, ROOT)}:{no}: {m.group(1)}"{lit[:90]}"')
    return out


def main(argv):
    try:
        sys.stdout.reconfigure(encoding='utf-8')
    except Exception:
        pass
    if argv and argv[0] == '--suspects':
        files = argv[1:]
        rows = [s for f in files for s in suspects(f)]
        print('\n'.join(rows) if rows else 'Nenhum texto suspeito.')
        return 0
    files = argv or [f for f in glob.glob(os.path.join(ROOT, 'src', '**', '*.*'), recursive=True)
                     if f.endswith(('.axaml', '.cs')) and os.sep + 'obj' + os.sep not in f and os.sep + 'bin' + os.sep not in f]
    app_dicts, problems = load_dicts()
    inst_dicts, p2 = load_dicts(installer=True)
    problems += p2
    missing = 0
    for f in files:
        dicts = inst_dicts if 'PhantomOverlay.Installer' in f else app_dicts
        for k in dict.fromkeys(keys_of(f)):
            for lang in LANGS:
                t = dicts[lang].get(k)
                if t is None:
                    missing += 1
                    print(f'falta [{lang}] {os.path.relpath(f, ROOT)}: {k!r}')
                elif sorted(PLACEHOLDER_RE.findall(t)) != sorted(PLACEHOLDER_RE.findall(k)):
                    problems.append(f'[{lang}] marcadores diferentes em {k!r} -> {t!r}')
    for p in problems:
        print(p)
    total = sum(len(set(keys_of(f))) for f in files)
    print(f'{len(files)} arquivo(s), {total} texto(s), {missing} tradução(ões) faltando, {len(problems)} problema(s).')
    return 1 if missing or problems else 0


if __name__ == '__main__':
    sys.exit(main(sys.argv[1:]))
