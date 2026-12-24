#!/usr/bin/env bash
# Uso: scripts/pubblica-aggiornamento.sh <apk firmato> "note di rilascio"
# Copia l'APK in docs/update, scrive latest.json e controlla package, versione e firma.
set -euo pipefail
APK="$1"; NOTES="${2:-}"
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
BT="${ANDROID_HOME:-$HOME/android-sdk}/build-tools/36.0.0"
INFO=$("$BT/aapt2" dump badging "$APK" | head -1)
PKG=$(sed -n "s/.*name='\([^']*\)'.*/\1/p" <<<"$INFO")
CODE=$(sed -n "s/.*versionCode='\([^']*\)'.*/\1/p" <<<"$INFO")
VER=$(sed -n "s/.*versionName='\([^']*\)'.*/\1/p" <<<"$INFO")
[ "$PKG" = "it.jdrivecompare.app" ] || { echo "Package inatteso: $PKG"; exit 1; }
CERT=$("$BT/apksigner" verify --print-certs "$APK" 2>/dev/null | grep "SHA-256" | head -1 | awk '{print $NF}')
EXPECTED_CERT="b0926e0d5602b0ddbb865e43eb5f822ecb8470f329a6e3fc99fcde8710344db9"
[ "$CERT" = "$EXPECTED_CERT" ] || { echo "Firma diversa da quella attesa: $CERT"; exit 1; }
NAME="JDriveCompare-$VER.apk"
mkdir -p "$ROOT/docs/update"
rm -f "$ROOT"/docs/update/JDriveCompare-*.apk
cp "$APK" "$ROOT/docs/update/$NAME"
SHA=$(sha256sum "$APK" | cut -d' ' -f1)
SIZE=$(stat -c %s "$APK")
python3 - "$ROOT/docs/update/latest.json" "$VER" "$CODE" "$NOTES" "$NAME" "$SHA" "$SIZE" <<'PY'
import json, sys
p, ver, code, notes, name, sha, size = sys.argv[1:]
json.dump({"version": ver, "build": int(code), "notes": notes,
           "apkUrl": f"https://raw.githubusercontent.com/gennaro-russo/JDriveCompare/main/docs/update/{name}",
           "sha256": sha, "size": int(size)}, open(p, "w"), ensure_ascii=False, indent=2)
PY
echo "Pubblicato $NAME (build $CODE, $SIZE byte). Ora: git add -A && git add -f docs/update && git commit && git push"
