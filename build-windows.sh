#!/bin/zsh
# Arma los instaladores de Windows (x64 y ARM64) desde una Mac o Linux: publica la app self-contained (ReadyToRun) y la
# empaqueta con NSIS (en Mac: brew install makensis). Uso: ./build-windows.sh [versión]
# Deja dist/KVP-Setup-x64.exe (PC con Intel o AMD) y dist/KVP-Setup-arm64.exe (Windows en ARM).
set -e
cd "$(dirname "$0")"
export PATH="$HOME/.dotnet:$PATH" DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
# makensis lee el script en UTF-8 solo con un locale UTF-8 (en una terminal con «C» falla con «Bad text encoding»)
export LC_ALL=en_US.UTF-8 LANG=en_US.UTF-8
VERSION="${1:-$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' Directory.Build.props | head -1)}"
R2R="${R2R:-true}"
VIVERSION="$VERSION"
while [ "$(printf '%s' "$VIVERSION" | awk -F. '{print NF}')" -lt 4 ]; do VIVERSION="$VIVERSION.0"; done
command -v makensis >/dev/null || { echo "Falta makensis (en Mac: brew install makensis)"; exit 1; }
WBD="${WORKBENCH_DIR:-workbench-dist}"
mkdir -p dist
for ARCH in x64 arm64; do
  OUT="dist/win-$ARCH"
  rm -rf "$OUT"
  dotnet publish src/TradingHub.App/TradingHub.App.csproj -c Release -r "win-$ARCH" --self-contained true -o "$OUT" -v q \
    -p:Version="$VERSION" -p:PublishReadyToRun="$R2R"
  if [ -f "$WBD/wb/index.html" ]; then
    cp -r "$WBD/wb" "$OUT/wb"
    if [ "$ARCH" = "x64" ] && [ -d "$WBD/flowmap/pyruntime" ]; then cp -r "$WBD/flowmap" "$OUT/flowmap"; fi
  fi
  FILES="dist/files-$ARCH.nsh"
  {
    echo '!macro RemoveAppFiles DIR'
    (cd "$OUT" && find . -type f | sed 's|^\./||' | sort) | while IFS= read -r f; do printf '  Delete "${DIR}\\%s"\n' "${f//\//\\}"; done
    (cd "$OUT" && find . -mindepth 1 -maxdepth 1 -type d | sed 's|^\./||' | sort) | while IFS= read -r d; do printf '  RMDir /r "${DIR}\\%s"\n' "$d"; done
    echo '!macroend'
  } >"$FILES"
  makensis -V2 -DVERSION="$VERSION" -DVIVERSION="$VIVERSION" -DARCH="$ARCH" -DSRC="$PWD/$OUT" \
    -DOUT="$PWD/dist/KVP-Setup-$ARCH.exe" -DFILELIST="$PWD/$FILES" installer/TradingHub.nsi
  echo "Listo: dist/KVP-Setup-$ARCH.exe"
done
