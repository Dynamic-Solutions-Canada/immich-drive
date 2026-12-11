# Once-per-session setup hook for windows-build-tools' vm/app-test/capture-locales.sh (sourced there,
# with the app_test_* helpers loaded, the shared guest scripts already in C:\apptest, the 200%
# screenshot desktop prepared and the clock pinned). Starts the fake Immich server with the sample
# library behind its HTTPS proxy on this machine and links it into the guest
# (tests/fake-immich/vm-link.sh): the guest's hosts file points every language's server name at its
# loopback and trusts the proxy's root, both only in this throwaway session. Then installs the Windows
# App Runtime and the newest dev package built from this repo (.artifacts/windows-build, or
# CAPTURE_MSIX), and copies capture.ps1 and sample-data.json into the guest.
here="$(dirname "${BASH_SOURCE[0]}")"
link="$here/../../tests/fake-immich/vm-link.sh"

if [[ ! -f .artifacts/sample-library/library.json ]]; then
    python3 -I tests/fake-immich/fetch_sample_library.py || return 1
fi
"$link" up win11 --https --sample en-US || return 1
"$link" names win11 || return 1

msix="${CAPTURE_MSIX:-$(ls -t .artifacts/windows-build/*/artifacts/*-x64.msix 2>/dev/null | head -1 || true)}"
if [[ ! -f "$msix" ]]; then
    log "no dev package; build one with npm run package:desktop:dev, or set CAPTURE_MSIX"
    return 1
fi
log "package $(basename "$msix")"
app_test_put_runtime
app_test_put "$msix" app.msix
app_test_run '& C:\apptest\install-package.ps1 -Msix C:\apptest\app.msix' | tr -d '\r' | tail -2
app_test_put "$here/capture.ps1"
app_test_put "$here/sample-data.json"
