#!/bin/bash
# Builds "FastVideo OMT Player.app" for macOS (Apple silicon): the player (C#, with the .NET runtime inside), libfvmac (native side),
# and OMT. Writes dist/FastVideo OMT Player.app and, on request, a .zip / .dmg.
#
#   ./build-app.sh                      ad-hoc signed app, for this Mac
#   ./build-app.sh --install            also puts it to /Applications in place of the old one
#   ./build-app.sh --identity "Developer ID Application: Name (TEAMID)" --zip --dmg --notarize
#                                       signed with a Developer ID and the hardened runtime, notarized by Apple
#
# Needs: .NET SDK 10 (~/.dotnet or in PATH), Xcode command line tools.
# Environment: MACOS_MIN (14.0, what .NET 10 asks for), SIGN_IDENTITY (as --identity), NOTARY_PROFILE (keychain profile, default srt-bridge-notary).
set -eu

APP_NAME="FastVideo OMT Player"
BUNDLE_ID="ch.fastvideo.omt-player"
EXE="fastvideo-omt-player"
export MACOS_MIN=${MACOS_MIN:-14.0}
IDENTITY=${SIGN_IDENTITY:--}
NOTARY_PROFILE=${NOTARY_PROFILE:-srt-bridge-notary}
ZIP=0 DMG=0 NOTARIZE=0 INSTALL=0
while [ $# -gt 0 ]; do
	case "$1" in
	--identity) IDENTITY="$2"; shift ;;
	--zip) ZIP=1 ;;
	--dmg) DMG=1 ;;
	--install) INSTALL=1 ;;
	--notarize) NOTARIZE=1; ZIP=1 ;;
	*) sed -n '2,16p' "$0"; exit 2 ;;
	esac
	shift
done
[ "$NOTARIZE" = 1 ] && [ "$IDENTITY" = "-" ] && { echo "--notarize needs --identity" >&2; exit 2; }

cd "$(dirname "$0")"
HERE=$(pwd)
export PATH="$HOME/.dotnet:$PATH" DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
VERSION=$(sed -n 's|.*<Version>\(.*\)</Version>.*|\1|p' fastvideo-omt-player.csproj)
DIST="$HERE/dist"
APP="$DIST/$APP_NAME.app"
FW="$APP/Contents/Frameworks"
LICENSES="$APP/Contents/Resources/licenses"

# ---- program and libraries ----
native/build.sh
rm -rf "${DIST:?}/publish" "${DIST:?}/${APP_NAME:?}.app"
dotnet publish -c Release -o "$DIST/publish" -v quiet
mkdir -p "$APP/Contents/MacOS" "$FW" "$LICENSES"
cp "$DIST/publish/$EXE" "$APP/Contents/MacOS/"
cp bin/libfvmac.dylib third_party/omt/libomt.dylib third_party/omt/libvmx.dylib "$FW/"
chmod u+w "$FW"/*.dylib
# the libraries find each other in Frameworks
for f in "$FW"/*.dylib; do otool -l "$f" | grep -q "path @loader_path " || install_name_tool -add_rpath @loader_path "$f" 2>/dev/null; done

cp LICENSE "$LICENSES/LICENSE-fastvideo-omt-player.txt"
cp mac/THIRD-PARTY-NOTICES.txt "$LICENSES/"
cp licence/OMT-LICENSE.txt "$LICENSES/"
DOTNET=$(dirname "$(command -v dotnet)")
cp "$DOTNET/LICENSE.txt" "$LICENSES/dotnet-LICENSE.txt"
cp "$DOTNET/ThirdPartyNotices.txt" "$LICENSES/dotnet-ThirdPartyNotices.txt"

# nothing may point outside macOS and the app; the lowest macOS is the highest of all parts
bad=0
for f in "$APP/Contents/MacOS/$EXE" "$FW"/*.dylib; do
	for d in $(otool -L "$f" | awk '/^\t/ {print $1}'); do
		case "$d" in
		/usr/lib/*|/System/*) ;;
		@rpath/*|@loader_path/*) [ -f "$FW/$(basename "$d")" ] || [ "$(basename "$d")" = "$(basename "$f")" ] || { echo "error: $(basename "$f") needs $d" >&2; bad=1; } ;;
		*) [ "$(basename "$d")" = "$(basename "$f")" ] || { echo "error: $(basename "$f") needs $d" >&2; bad=1; } ;;
		esac
	done
done
[ "$bad" = 0 ] || exit 1
minos=$( (echo "$MACOS_MIN"; for f in "$APP/Contents/MacOS/$EXE" "$FW"/*.dylib; do otool -l "$f" | awk '/minos/ {print $2}'; done) | sort -t. -k1,1n -k2,2n | tail -1)
echo "version $VERSION, lowest macOS: $minos"

# ---- icon, Info.plist ----
ICONSET="$DIST/AppIcon.iconset"
rm -rf "${DIST:?}/AppIcon.iconset"; mkdir -p "$ICONSET"
for s in 16 32 128 256 512; do
	sips -z $s $s logo/icon.png --out "$ICONSET/icon_${s}x${s}.png" >/dev/null
	sips -z $((s * 2)) $((s * 2)) logo/icon.png --out "$ICONSET/icon_${s}x${s}@2x.png" >/dev/null
done
iconutil -c icns "$ICONSET" -o "$APP/Contents/Resources/AppIcon.icns"
rm -rf "${DIST:?}/AppIcon.iconset"
cat > "$APP/Contents/Info.plist" <<PLIST
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
	<key>CFBundleName</key><string>$APP_NAME</string>
	<key>CFBundleDisplayName</key><string>$APP_NAME</string>
	<key>CFBundleIdentifier</key><string>$BUNDLE_ID</string>
	<key>CFBundleExecutable</key><string>$EXE</string>
	<key>CFBundleIconFile</key><string>AppIcon</string>
	<key>CFBundlePackageType</key><string>APPL</string>
	<key>CFBundleShortVersionString</key><string>$VERSION</string>
	<key>CFBundleVersion</key><string>$VERSION</string>
	<key>CFBundleInfoDictionaryVersion</key><string>6.0</string>
	<key>LSMinimumSystemVersion</key><string>$minos</string>
	<key>LSApplicationCategoryType</key><string>public.app-category.video</string>
	<key>NSHighResolutionCapable</key><true/>
	<key>NSSupportsAutomaticTermination</key><false/>
	<key>NSSupportsSuddenTermination</key><false/>
	<key>NSHumanReadableCopyright</key><string>Copyright © 2026 Peter Aellig / Nicos Manadis. OMT: MIT. .NET: MIT. See licenses.</string>
	<key>NSAppTransportSecurity</key><dict><key>NSAllowsLocalNetworking</key><true/></dict>
	<key>NSLocalNetworkUsageDescription</key><string>FastVideo OMT Player receives picture and sound over OMT and NDI from senders on your network.</string>
	<key>NSBonjourServices</key><array><string>_omt._tcp</string><string>_ndi._tcp</string></array>
</dict>
</plist>
PLIST
printf 'APPL????' > "$APP/Contents/PkgInfo"
plutil -lint "$APP/Contents/Info.plist" >/dev/null

# ---- signing ----
if [ "$IDENTITY" = "-" ]; then SIGN=(codesign --force --sign -) # no hardened runtime: it would refuse libraries without a Team ID
else SIGN=(codesign --force --sign "$IDENTITY" --timestamp --options runtime); fi
# .NET compiles while it runs; NDI is loaded from NDI Tools (another vendor's signature)
ENT="$DIST/entitlements.plist"
cat > "$ENT" <<'PLIST'
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
	<key>com.apple.security.cs.allow-jit</key><true/>
	<key>com.apple.security.cs.allow-unsigned-executable-memory</key><true/>
	<key>com.apple.security.cs.disable-library-validation</key><true/>
</dict>
</plist>
PLIST
for f in "$FW"/*.dylib; do "${SIGN[@]}" "$f"; done
"${SIGN[@]}" --entitlements "$ENT" "$APP"
codesign --verify --deep --strict "$APP"
echo "built: $APP ($(du -sh "$APP" | cut -f1))"

# ---- to pass on (existing files of the same version are replaced) ----
BASE="FastVideo-OMT-Player-$VERSION-macOS"
make_zip() { ditto -c -k --keepParent "$APP" "$DIST/$BASE.zip"; echo "zip: $DIST/$BASE.zip"; }
[ "$ZIP" = 1 ] && make_zip
if [ "$NOTARIZE" = 1 ]; then
	xcrun notarytool submit "$DIST/$BASE.zip" --keychain-profile "$NOTARY_PROFILE" --wait
	xcrun stapler staple "$APP"
	make_zip # again, with the ticket
fi
if [ "$DMG" = 1 ]; then
	STAGE=$(mktemp -d "$DIST/dmg.XXXXXX")
	ditto "$APP" "$STAGE/$APP_NAME.app"
	ln -s /Applications "$STAGE/Applications"
	hdiutil create -volname "$APP_NAME $VERSION" -srcfolder "$STAGE" -ov -format UDZO "$DIST/$BASE.dmg" >/dev/null
	rm -rf "${STAGE:?}"
	[ "$IDENTITY" != "-" ] && codesign --force --sign "$IDENTITY" --timestamp "$DIST/$BASE.dmg"
	if [ "$NOTARIZE" = 1 ]; then
		xcrun notarytool submit "$DIST/$BASE.dmg" --keychain-profile "$NOTARY_PROFILE" --wait
		xcrun stapler staple "$DIST/$BASE.dmg"
	fi
	(cd "$DIST" && shasum -a 256 "$BASE.dmg" > "$BASE.dmg.sha256")
	echo "dmg: $DIST/$BASE.dmg"
fi

# the build folder is not made known to macOS: every known copy is one more entry in the permissions for the local network
LSREGISTER=/System/Library/Frameworks/CoreServices.framework/Frameworks/LaunchServices.framework/Support/lsregister
"$LSREGISTER" -u "$APP" >/dev/null 2>&1 || true
if [ "$INSTALL" = 1 ]; then
	TARGET="${INSTALL_DIR:-/Applications}/$APP_NAME.app"
	pgrep -f "$TARGET/Contents/MacOS/$EXE" >/dev/null && { echo "not installed: the player is running, quit it first" >&2; exit 1; }
	[ -e "$TARGET" ] && mv "$TARGET" "$HOME/.Trash/$APP_NAME $(date +%Y-%m-%d-%H%M%S).app"
	ditto "$APP" "$TARGET"
	"$LSREGISTER" -f "$TARGET"
	echo "installed: $TARGET"
fi
