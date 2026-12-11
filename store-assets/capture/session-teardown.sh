# Teardown hook for windows-build-tools' vm/app-test/capture-locales.sh (run at the end of every
# capture run, even a failed one): close the tunnel into the guest and remove the fake Immich server
# and its proxy from this machine, so nothing from the session keeps running.
"$(dirname "${BASH_SOURCE[0]}")/../../tests/fake-immich/vm-link.sh" down win11
