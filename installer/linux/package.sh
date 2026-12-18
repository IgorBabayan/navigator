#!/usr/bin/env bash
# Packages a published Linux build as an AppImage and a portable tar.gz.
# Usage: installer/linux/package.sh <version> <rid> <appimage-arch> <publish-dir> <output-dir> [variant]
#   e.g. installer/linux/package.sh 1.2.3 linux-x64 x86_64 publish/linux-x64 dist
#        installer/linux/package.sh 1.2.3 linux-x64 x86_64 publish/linux-x64-aot dist aot
# The optional variant "aot" packages the native (Native AOT) build: the files are named
# Navigator-<version>-<rid>-aot.AppImage / .tar.gz, which is how the updater and the release tool tell them apart.
# The AppImage structure follows the approach of the ED Assistant workflow (same author), see docs/SOURCE_ORIGINALITY.md.
set -euo pipefail

VERSION="$1"; RID="$2"; ARCH="$3"; PUBLISH="$4"; OUT="$5"; VARIANT="${6:-}"
case "$VARIANT" in
  "")  PACKAGE="Navigator-$VERSION-$RID" ;;
  aot) PACKAGE="Navigator-$VERSION-$RID-aot" ;;
  *) echo "::error::Unknown package variant '$VARIANT' (expected nothing or 'aot')"; exit 1 ;;
esac
HERE="$(cd "$(dirname "$0")" && pwd)"
ROOT="$(cd "$HERE/../.." && pwd)"
APP_ID="io.github.igorbabayan.Navigator"
mkdir -p "$OUT"
OUT="$(cd "$OUT" && pwd)"
WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT

# NuGet-extracted runtime files can arrive as rwxr--r-- / rw-------. appimagetool audits the AppDir and emits one
# "::warning::Problem i/N" annotation per file not readable by everyone, program not executable by everyone, or
# setuid/setgid entry. One recursive chmod (a single process, no per-file forks) fixes all of them.
normalize_permissions() {
  chmod -R u+rw,go-w,a+rX,u-s,g-s "$1"
}

test -x "$PUBLISH/Navigator" || { echo "::error::$PUBLISH/Navigator missing or not executable"; exit 1; }

# ── Portable archive ─────────────────────────────────────────────
PORTABLE="$WORK/Navigator"
cp -a "$PUBLISH/." "$PORTABLE/"
touch "$PORTABLE/.navigator-portable"
chmod +x "$PORTABLE/Navigator"
normalize_permissions "$PORTABLE"
tar -C "$WORK" -czf "$OUT/$PACKAGE.tar.gz" Navigator

# ── AppImage ─────────────────────────────────────────────────────
APPDIR="$WORK/Navigator.AppDir"
mkdir -p "$APPDIR/usr/bin" "$APPDIR/usr/share/applications" "$APPDIR/usr/share/icons/hicolor/256x256/apps"
cp -a "$PUBLISH/." "$APPDIR/usr/bin/"
chmod +x "$APPDIR/usr/bin/Navigator"
cp "$ROOT/src/Navigator.App/Assets/navigator-256.png" "$APPDIR/$APP_ID.png"
cp "$ROOT/src/Navigator.App/Assets/navigator-256.png" "$APPDIR/.DirIcon"
cp "$ROOT/src/Navigator.App/Assets/navigator-256.png" "$APPDIR/usr/share/icons/hicolor/256x256/apps/$APP_ID.png"
sed "s/@VERSION@/$VERSION/" "$HERE/$APP_ID.desktop" > "$APPDIR/$APP_ID.desktop"
cp "$APPDIR/$APP_ID.desktop" "$APPDIR/usr/share/applications/"

cat > "$APPDIR/AppRun" <<'EOF'
#!/bin/sh
HERE="$(dirname "$(readlink -f "$0")")"
exec "$HERE/usr/bin/Navigator" "$@"
EOF
chmod +x "$APPDIR/AppRun"
normalize_permissions "$APPDIR"

# Pinned release, verified by hash: the upstream "continuous" tag is rebuilt in place, so it can never be pinned.
# To upgrade: change the version and both hashes (sha256sum of each downloaded appimagetool-<arch>.AppImage).
APPIMAGETOOL_VERSION="1.9.1"
case "$ARCH" in
  x86_64)  APPIMAGETOOL_SHA256="ed4ce84f0d9caff66f50bcca6ff6f35aae54ce8135408b3fa33abfc3cb384eb0" ;;
  aarch64) APPIMAGETOOL_SHA256="f0837e7448a0c1e4e650a93bb3e85802546e60654ef287576f46c71c126a9158" ;;
  *) echo "::error::No pinned appimagetool hash for architecture '$ARCH'"; exit 1 ;;
esac
TOOL="$WORK/appimagetool"
curl -fsSL -o "$TOOL" "https://github.com/AppImage/appimagetool/releases/download/$APPIMAGETOOL_VERSION/appimagetool-$ARCH.AppImage"
echo "$APPIMAGETOOL_SHA256  $TOOL" | sha256sum -c --quiet - || { echo "::error::appimagetool $APPIMAGETOOL_VERSION ($ARCH) failed hash verification"; exit 1; }
chmod +x "$TOOL"
export ARCH VERSION
"$TOOL" --appimage-extract-and-run --no-appstream "$APPDIR" "$OUT/$PACKAGE.AppImage"
chmod +x "$OUT/$PACKAGE.AppImage"

ls -la "$OUT"
