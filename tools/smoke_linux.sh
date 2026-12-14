#!/usr/bin/env bash
# Teste de fumaça do app publicado para Linux: abre numa tela virtual (Xvfb) com --screenshot, que navega até uma tela,
# salva a janela e sai. Falha se o app fechar com erro (ex.: assembly faltando no pacote, como na v0.21.1) ou não salvar.
# Uso: tools/smoke_linux.sh <pasta do app publicado> [Tela]     (Tela padrão: Sensors)
# Requer xvfb-run (pacote xvfb).
set -euo pipefail

APPDIR="${1:?Uso: tools/smoke_linux.sh <pasta do app publicado> [Tela]}"
PAGE="${2:-Sensors}"
APP="$APPDIR/PhantomOverlay"
[ -x "$APP" ] || { echo "Não achei o executável: $APP" >&2; exit 1; }
command -v xvfb-run >/dev/null 2>&1 || { echo "xvfb-run não encontrado (instale o pacote xvfb)." >&2; exit 1; }

OUT="$(mktemp -d)"
trap 'rm -rf "$OUT"' EXIT
SHOT="$OUT/shot.png"
LOG="$OUT/app.log"

set +e
timeout 120 xvfb-run -a -s "-screen 0 1600x1000x24" "$APP" --screenshot "$SHOT" "$PAGE" >"$LOG" 2>&1
code=$?
set -e

fail() {
  echo "FALHOU: $1" >&2
  echo "----- saída do app -----" >&2
  cat "$LOG" >&2 || true
  [ -f "$SHOT.err.txt" ] && { echo "----- $SHOT.err.txt -----" >&2; cat "$SHOT.err.txt" >&2; }
  exit 1
}

[ "$code" -eq 0 ] || fail "o app saiu com código $code"
grep -q "Unhandled exception" "$LOG" && fail "exceção não tratada"
[ -f "$SHOT.err.txt" ] && fail "erro ao capturar a tela $PAGE"
[ -s "$SHOT" ] || fail "a captura da tela $PAGE não foi salva"
echo "OK: o app abriu e mostrou a tela $PAGE ($(stat -c %s "$SHOT") bytes)."
