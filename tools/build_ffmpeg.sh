#!/usr/bin/env bash
# Compila as bibliotecas do FFmpeg que o "Compartilhar tela" (H.264 por hardware e o decodificador) e o "Papel de parede"
# (vídeos MP4/MOV/MKV/WebM com som) usam, enxutas e LGPL.
# O resultado vai para src/PhantomOverlay.Core/Share/Native/<rid>/ e entra no app publicado.
#
# Uso: tools/build_ffmpeg.sh <pasta de trabalho> [linux|win|all]
# Requer: gcc, make, curl, xz, dpkg-deb (para os cabeçalhos da libva). O nasm e o llvm-mingw (compilador cruzado para o
# Windows) são baixados e montados dentro da pasta de trabalho; nada é instalado no sistema.
#
# Licença: sem --enable-gpl e sem --enable-nonfree, ou seja, LGPL 2.1 ou posterior, ligado dinamicamente (as .so/.dll
# ficam separadas e podem ser trocadas pelo usuário). Fonte: https://ffmpeg.org/releases/ffmpeg-$FF_VER.tar.xz
# (THIRD-PARTY-NOTICES.txt da pasta Native explica). Nada de libx264/x265 (GPL).
#
# O que entra:
#   Linux:   h264_nvenc (NVIDIA), h264_vaapi (Intel/AMD), decodificador h264 com aceleração NVDEC e VAAPI.
#            A codificação por software no Linux é a OpenH264 da Cisco, baixada pelo app (não é compilada aqui).
#   Windows: h264_nvenc, h264_amf (AMD), h264_mf (Media Foundation: Intel e o codificador por software do próprio
#            Windows), decodificador h264 com D3D11VA, DXVA2 e NVDEC.
#   Papel de parede (os dois): libavformat só com o protocolo de arquivo e os demuxers mov (MP4/MOV/M4V) e matroska
#            (MKV/WebM); decodificadores de vídeo h264, hevc, vp8, vp9 e av1 (o av1 do FFmpeg só decodifica pela placa),
#            com as mesmas acelerações; som aac, opus, vorbis e mp3, convertido pela libswresample.
set -euo pipefail

WORK="${1:?Uso: tools/build_ffmpeg.sh <pasta de trabalho> [linux|win|all]}"
WHAT="${2:-all}"
REPO="$(cd "$(dirname "$0")/.." && pwd)"
OUT="$REPO/src/PhantomOverlay.Core/Share/Native"
mkdir -p "$WORK/dl" "$WORK/build"
WORK="$(cd "$WORK" && pwd)"
J="$(nproc)"

FF_VER=8.1.4
NVH_VER=11.1.5.4        # NVENC API 11.1: driver NVIDIA 470.57+ (Linux) / 471.41+ (Windows)
AMF_VER=1.5.3
NASM_VER=2.16.03
LLVM_MINGW=20261215
LIBVA_DEB=2.14.0-1
LIBDRM_DEB=2.4.113-2~ubuntu0.22.04.1   # só vai no pacote: a libva-drm precisa dela, e imagens mínimas não a têm

fetch() { # url arquivo
  local f="$WORK/dl/$2"
  if [ ! -s "$f" ]; then curl -fsSL -o "$f.part" "$1"; mv "$f.part" "$f"; fi
  echo "$f"
}

FF_TAR=$(fetch "https://ffmpeg.org/releases/ffmpeg-$FF_VER.tar.xz" "ffmpeg-$FF_VER.tar.xz")
NVH_TAR=$(fetch "https://github.com/FFmpeg/nv-codec-headers/archive/refs/tags/n$NVH_VER.tar.gz" "nv-codec-headers-$NVH_VER.tar.gz")
NASM_TAR=$(fetch "https://www.nasm.us/pub/nasm/releasebuilds/$NASM_VER/nasm-$NASM_VER.tar.xz" "nasm-$NASM_VER.tar.xz")

cd "$WORK/build"
# nasm (assembly x86 do FFmpeg: sem ele o decodificador fica 2-3x mais lento)
if [ ! -x "$WORK/tools/bin/nasm" ]; then
  tar xf "$NASM_TAR"
  (cd "nasm-$NASM_VER" && ./configure --prefix="$WORK/tools" >/dev/null && make -j"$J" >/dev/null && make install >/dev/null)
fi
export PATH="$WORK/tools/bin:$PATH"

# Cabeçalhos do NVENC/NVDEC (MIT; o FFmpeg carrega o driver da NVIDIA em tempo de execução)
if [ ! -f "$WORK/nvh/lib/pkgconfig/ffnvcodec.pc" ]; then
  rm -rf "nv-codec-headers-n$NVH_VER"; tar xzf "$NVH_TAR"
  make -C "nv-codec-headers-n$NVH_VER" install PREFIX="$WORK/nvh" >/dev/null
fi

COMMON=(--enable-shared --disable-static --disable-programs --disable-doc --disable-avdevice
        --disable-avfilter --disable-network --disable-everything --disable-autodetect
        --disable-debug --enable-pic --enable-ffnvcodec --enable-nvenc --enable-nvdec --enable-swresample
        --enable-protocol=file --enable-demuxer=mov,matroska
        --enable-decoder=h264,hevc,vp8,vp9,av1,aac,opus,vorbis,mp3float
        --enable-parser=h264,hevc,vp8,vp9,av1,aac,opus,vorbis,mpegaudio --x86asmexe=nasm)

build_linux() {
  local P="$WORK/out-linux" S="$WORK/sysroot-linux"
  # libva (MIT): cabeçalhos e .so de ligação. Em tempo de execução vale a libva do sistema; a cópia que vai no pacote só
  # carrega quando o sistema não tem (sem ela, a libavutil/libavcodec nem abririam).
  if [ ! -f "$S/usr/include/va/va.h" ]; then
    mkdir -p "$S"
    for p in libva-dev libva2 libva-drm2; do
      local deb; deb=$(fetch "http://archive.ubuntu.com/ubuntu/pool/universe/libv/libva/${p}_${LIBVA_DEB}_amd64.deb" "${p}_${LIBVA_DEB}_amd64.deb")
      dpkg-deb -x "$deb" "$S"
    done
  fi
  rm -rf "ffmpeg-linux"; mkdir ffmpeg-linux; tar xf "$FF_TAR" -C ffmpeg-linux --strip-components=1
  (cd ffmpeg-linux && PKG_CONFIG_PATH="$WORK/nvh/lib/pkgconfig:$S/usr/lib/x86_64-linux-gnu/pkgconfig" PKG_CONFIG_SYSROOT_DIR= \
    ./configure --prefix="$P" "${COMMON[@]}" --enable-pthreads --enable-vaapi \
      --enable-encoder=h264_nvenc,h264_vaapi \
      --enable-hwaccel=h264_nvdec,h264_vaapi,hevc_nvdec,hevc_vaapi,vp8_nvdec,vp8_vaapi,vp9_nvdec,vp9_vaapi,av1_nvdec,av1_vaapi \
      --extra-cflags="-I$S/usr/include" --extra-ldflags="-L$S/usr/lib/x86_64-linux-gnu" >"$WORK/configure-linux.log" \
    && make -j"$J" >/dev/null && make install >/dev/null)
  local dst="$OUT/linux-x64"; rm -rf "$dst"; mkdir -p "$dst"
  for l in avutil avcodec avformat swresample swscale; do
    local f; f=$(cd "$P/lib" && ls lib$l.so.[0-9]* | grep -E '\.so\.[0-9]+$')
    cp -L "$P/lib/$f" "$dst/$f"; strip --strip-unneeded "$dst/$f"
  done
  if [ ! -f "$S/usr/lib/x86_64-linux-gnu/libdrm.so.2" ]; then
    dpkg-deb -x "$(fetch "http://archive.ubuntu.com/ubuntu/pool/main/libd/libdrm/libdrm2_${LIBDRM_DEB}_amd64.deb" "libdrm2_${LIBDRM_DEB}_amd64.deb")" "$S"
  fi
  for f in libva.so.2 libva-drm.so.2 libdrm.so.2; do cp -L "$S/usr/lib/x86_64-linux-gnu/$f" "$dst/$f"; done
  ls -la "$dst"
}

build_win() {
  local P="$WORK/out-win" TC="$WORK/llvm-mingw-$LLVM_MINGW-ucrt-ubuntu-22.04-x86_64"
  if [ ! -x "$TC/bin/x86_64-w64-mingw32-gcc" ]; then
    local t; t=$(fetch "https://github.com/mstorsjo/llvm-mingw/releases/download/$LLVM_MINGW/llvm-mingw-$LLVM_MINGW-ucrt-ubuntu-22.04-x86_64.tar.xz" "llvm-mingw-$LLVM_MINGW.tar.xz")
    tar xf "$t" -C "$WORK"
  fi
  local amf; amf=$(fetch "https://github.com/GPUOpen-LibrariesAndSDKs/AMF/releases/download/v$AMF_VER/AMF-headers-v$AMF_VER.tar.gz" "AMF-headers-v$AMF_VER.tar.gz")
  rm -rf "$WORK/amf"; mkdir -p "$WORK/amf"; tar xzf "$amf" -C "$WORK/amf" --strip-components=1
  rm -rf "ffmpeg-win"; mkdir ffmpeg-win; tar xf "$FF_TAR" -C ffmpeg-win --strip-components=1
  (cd ffmpeg-win && PATH="$TC/bin:$PATH" PKG_CONFIG_PATH="$WORK/nvh/lib/pkgconfig" \
    ./configure --prefix="$P" "${COMMON[@]}" --enable-cross-compile --target-os=mingw32 --arch=x86_64 \
      --cross-prefix=x86_64-w64-mingw32- --pkg-config=pkg-config --enable-w32threads --enable-d3d11va --enable-dxva2 \
      --enable-mediafoundation --enable-amf --enable-encoder=h264_nvenc,h264_amf,h264_mf \
      --enable-hwaccel=h264_nvdec,h264_d3d11va,h264_d3d11va2,h264_dxva2,hevc_nvdec,hevc_d3d11va,hevc_d3d11va2,hevc_dxva2 \
      --enable-hwaccel=vp9_nvdec,vp9_d3d11va,vp9_d3d11va2,vp9_dxva2,av1_nvdec,av1_d3d11va,av1_d3d11va2,av1_dxva2,vp8_nvdec \
      --extra-cflags="-I$WORK/amf" >"$WORK/configure-win.log" \
    && PATH="$TC/bin:$PATH" make -j"$J" >/dev/null && PATH="$TC/bin:$PATH" make install >/dev/null)
  local dst="$OUT/win-x64"; rm -rf "$dst"; mkdir -p "$dst"
  for l in avutil avcodec avformat swresample swscale; do
    local f; f=$(cd "$P/bin" && ls $l-*.dll)
    cp "$P/bin/$f" "$dst/$f"; "$TC/bin/x86_64-w64-mingw32-strip" --strip-unneeded "$dst/$f"
  done
  ls -la "$dst"
}

case "$WHAT" in
  linux) build_linux ;;
  win) build_win ;;
  all) build_linux; build_win ;;
  *) echo "Alvo inválido: $WHAT (linux, win ou all)" >&2; exit 1 ;;
esac
