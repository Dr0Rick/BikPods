#!/usr/bin/env bash
set -euo pipefail
src=$1
build=$2
prefix=$3

cd "$build"
"$src/configure" \
    --prefix="$prefix" \
    --toolchain=msvc --arch=x86_64 --target-os=win64 \
    --enable-shared --disable-static \
    --disable-autodetect --enable-w32threads \
    --disable-programs --disable-doc --disable-debug \
    --disable-avformat --disable-avfilter --disable-avdevice --disable-swscale --disable-postproc \
    --disable-network --disable-pixelutils --disable-iamf \
    --disable-everything --enable-decoder=aac --enable-decoder=sbc --enable-encoder=sbc \
    --enable-small --optflags=-O2 \
    --extra-cflags="-MT -guard:cf" --extra-ldflags="-NODEFAULTLIB:libucrt.lib -guard:cf" --extra-libs=ucrt.lib
make -j"$(nproc)"
make install
