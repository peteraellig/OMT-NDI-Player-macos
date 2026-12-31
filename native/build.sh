#!/bin/sh
# Builds bin/libfvmac.dylib, the native macOS side of the player (window, Metal, CoreAudio).
set -eu
cd "$(dirname "$0")"
MACOS_MIN=${MACOS_MIN:-14.0}
ARCH=${ARCH:-arm64}
mkdir -p ../bin
clang++ -arch "$ARCH" -mmacosx-version-min="$MACOS_MIN" -std=c++20 -O2 -fobjc-arc -fvisibility=hidden -Wall -Wno-deprecated-declarations \
	-dynamiclib -install_name @rpath/libfvmac.dylib app.mm audio.mm video.mm -o ../bin/libfvmac.dylib \
	-framework Cocoa -framework WebKit -framework Metal -framework QuartzCore -framework CoreAudio -framework AudioToolbox -framework CoreFoundation
echo "built bin/libfvmac.dylib"
