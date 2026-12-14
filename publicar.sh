#!/usr/bin/env bash
# Gera o instalador do PhantomOverlay para Linux, igual ao GitHub Actions (.github/workflows/publicar.yml):
#   1. publica o app (pasta self-contained, não arquivo único)
#   2. compacta a pasta (payload .zip)
#   3. publica o instalador (arquivo único) com o payload embutido
# Saída em ../PhantomOverlay-dist/ (ou $PHANTOM_DIST):
#   PhantomOverlay-Setup-linux-x64, PhantomOverlay-portable-linux-x64.tar.gz, SHA256SUMS.txt
# Uso: ./publicar.sh [linux-x64|linux-arm64]
# A versão vem de <Version> em src/PhantomOverlay.App/PhantomOverlay.App.csproj (ou da variável VERSION, se definida).
set -euo pipefail
cd "$(dirname "$0")"

RID="${1:-linux-x64}"
if [ -z "${VERSION:-}" ]; then
  VERSION="$(dotnet msbuild src/PhantomOverlay.App/PhantomOverlay.App.csproj -nologo -getProperty:Version | tr -d '[:space:]')"
fi
[ -n "$VERSION" ] || { echo "Não consegui ler a versão do PhantomOverlay.App.csproj." >&2; exit 1; }

WORK="$PWD/artifacts"
APPDIR="$WORK/app-$RID"
PAYLOAD="$WORK/app-$RID.zip"
SETUPDIR="$WORK/setup-$RID"
OUT="${PHANTOM_DIST:-$PWD/../PhantomOverlay-dist}"
SETUP="PhantomOverlay-Setup-$RID"
PORTABLE="PhantomOverlay-portable-$RID.tar.gz"

echo "PhantomOverlay $VERSION ($RID)"
rm -rf "$WORK" src/PhantomOverlay.App/obj/Release src/PhantomOverlay.Installer/obj/Release

echo "[1/4] Publicando o app ..."
dotnet publish src/PhantomOverlay.App/PhantomOverlay.App.csproj -c Release -r "$RID" --self-contained true \
  -p:PublishSingleFile=false -p:DebugType=None -p:Version="$VERSION" -o "$APPDIR" -nologo -v q
# Símbolos nativos (SkiaSharp/HarfBuzz) não servem ao usuário.
find "$APPDIR" \( -name '*.pdb' -o -name '*.dbg' \) -delete
chmod +x "$APPDIR/PhantomOverlay"
if command -v xvfb-run >/dev/null 2>&1; then
  echo "      teste de fumaça ..."
  tools/smoke_linux.sh "$APPDIR"
else
  echo "      (sem xvfb-run: pulei o teste de fumaça; instale o pacote xvfb)"
fi

echo "[2/4] Compactando o pacote ..."
if command -v zip >/dev/null 2>&1; then
  (cd "$APPDIR" && zip -qr -X "$PAYLOAD" .)
else
  python3 - "$APPDIR" "$PAYLOAD" <<'PY'
import os, sys, zipfile
src, dst = sys.argv[1], sys.argv[2]
with zipfile.ZipFile(dst, "w", zipfile.ZIP_DEFLATED) as z:
    for root, _dirs, files in os.walk(src):
        for f in files:
            full = os.path.join(root, f)
            z.write(full, os.path.relpath(full, src))
PY
fi

echo "[3/4] Publicando o instalador com o app embutido ..."
dotnet publish src/PhantomOverlay.Installer/PhantomOverlay.Installer.csproj -c Release -r "$RID" --self-contained true \
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=None -p:Version="$VERSION" \
  -p:PayloadZip="$PAYLOAD" -o "$SETUPDIR" -nologo -v q

echo "[4/4] Montando a pasta de saída ..."
mkdir -p "$OUT"
rm -f "$OUT"/PhantomOverlay-Setup-* "$OUT"/PhantomOverlay-portable-* "$OUT/SHA256SUMS.txt"
cp "$SETUPDIR/PhantomOverlay-Setup" "$OUT/$SETUP"
chmod +x "$OUT/$SETUP"
# Versão portátil: a mesma pasta do app + LEIA-ME (sem install.json, então não se atualiza sozinha).
cp LEIA-ME.txt "$APPDIR/LEIA-ME.txt"
tar -C "$APPDIR" -czf "$OUT/$PORTABLE" .
(cd "$OUT" && sha256sum PhantomOverlay-* > SHA256SUMS.txt)

echo
echo "Pronto: $OUT"
ls -l "$OUT"
cat "$OUT/SHA256SUMS.txt"
