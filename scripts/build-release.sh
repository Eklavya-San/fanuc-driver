#!/usr/bin/env bash
set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
CSPROJ_VERSION="$(sed -n 's:.*<Version>\([^<]*\)</Version>.*:\1:p' "$REPO_ROOT/fanuc/fanuc.csproj" | head -n 1)"
VERSION="${1:-${VERSION:-${CSPROJ_VERSION:-1.2.0}}}"
OUT_DIR="${OUT_DIR:-$REPO_ROOT/artifacts}"
PKG_NAME="fanuc-driver-studio-${VERSION}-linux-x64"
STAGE="${STAGE:-$OUT_DIR/stage/$PKG_NAME}"
DOTNET_ROLL_FORWARD="${DOTNET_ROLL_FORWARD:-Major}"

echo "=== Fanuc Driver Studio Linux x64 Release Build ($VERSION) ==="
echo "Repo root : $REPO_ROOT"
echo "Stage dir : $STAGE"
echo "Output dir: $OUT_DIR"

# 1. Verify prerequisites and base-driver fork submodule.
if ! command -v dotnet >/dev/null 2>&1; then
  echo "ERROR: 'dotnet' SDK not found on PATH. Install the .NET 9 SDK." >&2
  exit 1
fi

if [[ ! -f "$REPO_ROOT/base-driver/base/Bootstrap.cs" || ! -f "$REPO_ROOT/base-driver/base/MachineStatusRegistry.cs" ]]; then
  echo "ERROR: 'base-driver' submodule is missing or does not contain the fork's MachineStatusRegistry.cs." >&2
  echo "       Run: git submodule update --init --recursive" >&2
  exit 1
fi

if [[ ! -f "$REPO_ROOT/fanuc-desktop/fanuc-desktop.csproj" ]]; then
  echo "ERROR: '$REPO_ROOT/fanuc-desktop/fanuc-desktop.csproj' not found." >&2
  exit 1
fi

# 2. Run test suite.
echo "--> Running tests..."
DOTNET_ROLL_FORWARD="$DOTNET_ROLL_FORWARD" dotnet test "$REPO_ROOT/fanuc-desktop.Tests" -c Release

# 3. Clean stage directory and publish self-contained binaries.
rm -rf "$STAGE"
mkdir -p "$STAGE/drivers/linux-x64" "$STAGE/defaults" "$OUT_DIR"

echo "--> Publishing fanuc-desktop (linux-x64, self-contained)..."
dotnet publish "$REPO_ROOT/fanuc-desktop/fanuc-desktop.csproj" \
  -c Release \
  -r linux-x64 \
  --self-contained true \
  -o "$STAGE"

echo "--> Publishing fanuc sidecar (linux-x64, self-contained, LINUX64)..."
dotnet publish "$REPO_ROOT/fanuc/fanuc.csproj" \
  -c Release \
  -r linux-x64 \
  --self-contained true \
  -p:DefineConstants=LINUX64 \
  -o "$STAGE/drivers/linux-x64"

# 4. Populate defaults/ and normalize nlog.config log paths to forward slashes.
echo "--> Populating defaults/ and normalizing nlog.config..."
cp "$REPO_ROOT/examples/windows/config.system.yml" "$STAGE/defaults/config.system.yml"
cp "$REPO_ROOT/examples/windows/config.user.yml" "$STAGE/defaults/config.user.yml"
cp "$REPO_ROOT/defaults/config.machines.yml" "$STAGE/defaults/config.machines.yml"
sed 's|\.\\logs\\|logs/|g' "$REPO_ROOT/examples/windows/nlog.config" > "$STAGE/defaults/nlog.config"

if grep -q '\\logs\\' "$STAGE/defaults/nlog.config"; then
  echo "ERROR: Failed to normalize backslash log paths in $STAGE/defaults/nlog.config" >&2
  exit 1
fi

# Overwrite example config.machines.yml and backslash nlog.config copied by fanuc.csproj.
cp "$STAGE/defaults/config.machines.yml" "$STAGE/drivers/linux-x64/config.machines.yml"
cp "$STAGE/defaults/nlog.config" "$STAGE/drivers/linux-x64/nlog.config"

[[ -f "$STAGE/fanuc-desktop" ]] && chmod +x "$STAGE/fanuc-desktop"
[[ -f "$STAGE/drivers/linux-x64/fanuc" ]] && chmod +x "$STAGE/drivers/linux-x64/fanuc"

# 5. Open legal/licensing gate banner.
cat <<'EOF'

================================================================================
WARNING: OPEN FANUC FOCAS REDISTRIBUTION GATE
--------------------------------------------------------------------------------
This staged build includes Fanuc's proprietary native library:
  libfwlib32-linux-x64.so.1.0.5 (and any other libfwlib32-linux-*.so / Fwlib*.dll
  marked CopyToOutputDirectory=Always in fanuc/fanuc.csproj).

DO NOT distribute this archive, .deb, or .AppImage to clients or publicly until
legal redistribution rights for Fanuc FOCAS binaries are confirmed. If
redistribution is not permitted, switch to a bring-your-own-FOCAS drop-in flow
where customers supply licensed binaries into drivers/linux-x64/.
================================================================================

EOF

# 6. Emit portable .tar.gz archive.
TARBALL="$OUT_DIR/${PKG_NAME}.tar.gz"
echo "--> Creating $TARBALL..."
tar -czf "$TARBALL" -C "$OUT_DIR/stage" "$PKG_NAME"

# 7. Emit .deb when dpkg-deb is available.
if command -v dpkg-deb >/dev/null 2>&1; then
  DEB_ROOT="$OUT_DIR/deb-root"
  DEB_FILE="$OUT_DIR/${PKG_NAME}.deb"
  echo "--> Building $DEB_FILE..."
  rm -rf "$DEB_ROOT"
  mkdir -p "$DEB_ROOT/DEBIAN" \
           "$DEB_ROOT/opt/fanuc-driver-studio" \
           "$DEB_ROOT/usr/bin" \
           "$DEB_ROOT/usr/share/applications"

  cp -a "$STAGE/." "$DEB_ROOT/opt/fanuc-driver-studio/"
  ln -s /opt/fanuc-driver-studio/fanuc-desktop "$DEB_ROOT/usr/bin/fanuc-driver-studio"

  cat > "$DEB_ROOT/DEBIAN/control" <<EOF
Package: fanuc-driver-studio
Version: ${VERSION}
Section: utils
Priority: optional
Architecture: amd64
Maintainer: MRIIOT LLC
Description: Fanuc Driver Studio desktop configurator and live telemetry monitor
 Bundles the Avalonia desktop UI, managed fanuc-driver sidecar, and baseline
 configuration defaults. Requires legal clearance for bundled FOCAS libraries
 before external distribution.
EOF

  cat > "$DEB_ROOT/usr/share/applications/fanuc-driver-studio.desktop" <<'EOF'
[Desktop Entry]
Type=Application
Name=Fanuc Driver Studio
Comment=Desktop configurator and live telemetry monitor for fanuc-driver
Exec=/usr/bin/fanuc-driver-studio
Terminal=false
Categories=Utility;Development;
EOF

  chmod 0755 "$DEB_ROOT/DEBIAN"
  chmod 0644 "$DEB_ROOT/DEBIAN/control" "$DEB_ROOT/usr/share/applications/fanuc-driver-studio.desktop"
  if dpkg-deb --help 2>&1 | grep -q -- '--root-owner-group'; then
    dpkg-deb --root-owner-group --build "$DEB_ROOT" "$DEB_FILE"
  else
    dpkg-deb --build "$DEB_ROOT" "$DEB_FILE"
  fi
  rm -rf "$DEB_ROOT"
else
  echo "--> Skipping .deb ('dpkg-deb' not found on PATH)."
fi

# 8. Emit .AppImage when appimagetool is available.
if command -v appimagetool >/dev/null 2>&1; then
  APPDIR="$OUT_DIR/AppDir"
  APPIMAGE="$OUT_DIR/${PKG_NAME}.AppImage"
  echo "--> Building $APPIMAGE..."
  rm -rf "$APPDIR"
  mkdir -p "$APPDIR/usr/bin"

  cp -a "$STAGE/." "$APPDIR/usr/bin/"

  cat > "$APPDIR/AppRun" <<'EOF'
#!/usr/bin/env bash
HERE="$(cd "$(dirname "$0")" && pwd)"
exec "$HERE/usr/bin/fanuc-desktop" "$@"
EOF
  chmod 0755 "$APPDIR/AppRun"

  cat > "$APPDIR/fanuc-driver-studio.desktop" <<'EOF'
[Desktop Entry]
Type=Application
Name=Fanuc Driver Studio
Comment=Desktop configurator and live telemetry monitor for fanuc-driver
Exec=fanuc-desktop
Icon=fanuc-driver-studio
Terminal=false
Categories=Utility;Development;
EOF

  cat > "$APPDIR/fanuc-driver-studio.svg" <<'EOF'
<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 256 256">
  <rect width="256" height="256" rx="44" fill="#1E293B"/>
  <rect x="44" y="44" width="168" height="168" rx="20" fill="#FACC15"/>
  <path d="M88 84h80v24h-52v20h44v24h-44v24H88z" fill="#0F172A"/>
</svg>
EOF

  ARCH=x86_64 appimagetool "$APPDIR" "$APPIMAGE"
  rm -rf "$APPDIR"
else
  echo "--> Skipping .AppImage ('appimagetool' not found on PATH)."
fi

echo "=== Done. Artifacts written under $OUT_DIR ==="
