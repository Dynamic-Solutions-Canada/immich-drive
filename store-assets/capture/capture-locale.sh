# Per-language capture hook for windows-build-tools' vm/app-test/capture-locales.sh (run in a fresh
# bash with set -Eeuo pipefail and the app_test_* helpers, with LOCALE and CAPTURE_OUT set, after the
# language switch, restart and 200% prepare). Restarts the fake Immich server with this language's
# people and album names and reopens the tunnel into the guest (the restart closed it), then runs
# capture.ps1 in the desktop session: it resets the app to a fresh install's state, connects to this
# language's server name and captures every scene. Copies every raw capture the manifest names, with
# its .json sidecar, to "$CAPTURE_OUT/$LOCALE"; a language that did not finish copies nothing.
here="$(dirname "${BASH_SOURCE[0]}")"

# The raw captures the manifest takes from one locale's folder, as base names without .png, once each
# (the hero and its screenshot can share a capture).
capture_names() {
    python3 -I - "$here/../manifest.json" <<'PY'
import json, os, sys
names = []
for entry in json.load(open(sys.argv[1], encoding="utf-8"))["microsoft"]:
    source = entry["source"]
    if "{locale}" in source:
        name = os.path.splitext(os.path.basename(source))[0]
        if name not in names:
            names.append(name)
print("\n".join(names))
PY
}

rm -f "$CAPTURE_OUT/$LOCALE"/*-dark.png "$CAPTURE_OUT/$LOCALE"/*-dark.json
"$here/../../tests/fake-immich/vm-link.sh" up win11 --https --sample "$LOCALE"

# capture.ps1 takes no arguments (app_test_ui), so its inputs go in a file beside it.
input="$(mktemp --suffix=.json)"
printf '{ "locale": "%s", "scale": 200 }\n' "$LOCALE" > "$input"
app_test_put "$input" capture-input.json
rm -f "$input"

out="$(app_test_ui 'C:\apptest\capture.ps1' | tr -d '\r')"
echo "$out"
if ! grep -q "^capture finished: $LOCALE\$" <<<"$out"; then
    # Keep what the failed run did capture, apart from the real set, for review.
    mkdir -p "$CAPTURE_OUT/$LOCALE/failed"
    app_test_get 'out/*' "$CAPTURE_OUT/$LOCALE/failed/" || true
    echo "capture-locale.sh: $LOCALE did not finish; its partial shots are in $CAPTURE_OUT/$LOCALE/failed" >&2
    exit 1
fi

for name in $(capture_names); do
    app_test_get "out/$name.png" "$CAPTURE_OUT/$LOCALE/$name.png"
    app_test_get "out/$name.json" "$CAPTURE_OUT/$LOCALE/$name.json"
done
echo "capture-locale.sh: $LOCALE: captures in $CAPTURE_OUT/$LOCALE"
