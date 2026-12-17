# QemuM update protocol 1

## Release versions and the compatibility bridge

The legacy feed alpha.json points to 0.1.0-alpha.8. The previous updater
refreshes the root launcher from the verified package on a version change.
Reopen Updates after installing the bridge. Its launcher reads current.json
on codex/alpha-update-channel. Both feeds use schema 1, channel alpha and
protocol 1. A missing feed permits release discovery. Malformed metadata
stops the check. Package URLs must match the tag and repository.

Publish one complete, verified draft per version via Source checks. Keep tags
immutable and preserve the legacy feed when advancing current.json. Compare
numeric major, minor and patch first, then alpha, beta, rc and final, then
the numeric stage sequence. Build breaks ties only within a version.

Users of the released alpha.4 choose “Обновления” and explicitly reinstall the
same version once; their old updater ignores the additional build field safely.
Early local alpha.4 builds that cannot reinstall must run QemuM-Refresh.exe from
the existing release once. Thereafter newer same-version builds are shown as
updates. Checks/installations remain user-triggered: no background service or
silent termination of QEMU/manager is introduced. The FAQ documents this transition.
The channel relies on GitHub account/repository security and TLS, like the existing
release feed; SHA-256 protects integrity, not against a compromised publisher.

## Explicit reinstall of the current version

The updater offers «Переустановить текущую версию» when GitHub and the installed
version have the same number. This is opt-in. Download SHA-256 and package file
hashes are verified. An identical manifest is a no-op. A different same-version
package is prepared under staging; the prior directory is retained under
`repairs/<operation>/previous`, while active.json and data remain unchanged.
Both running.lock and update.lock are required. Durable repair.json records
the old/new manifest hashes before renaming. The launcher reconciles an interrupted
repair before startup, retains unknown files and fails closed, and restores the
prior build if the new frontend fails before readiness. A successful startup
archives the receipt; old application files remain available. This is a rename
and verification protocol, not an assertion about physical power loss.

Early locally installed alpha.4 updaters do not know this action. Download and
run `QemuM-Refresh.exe` from the release once, close the manager and explicitly
choose reinstall. It finds the default installation, fetches GitHub's package
and refreshes the protocol-1 launcher with an exact backup before repairing.
Custom locations use `--check-updates --install-root <directory>`.
Subsequent requests can use the normal Updates button. No Python or QEMU
replacement, guest termination, or VM-data migration is performed by repair.

The stable `QemuM.exe` launcher is a separate .NET Framework executable. It does
not import the frontend or depend on Python. Keep this contract when replacing
the UI, backend, language or framework. An arbitrary replacement that ignores
the contract is not compatible.

## Installation layout

- `QemuM.exe`: stable launcher and update UI.
- `active.json`: schema 1, `current` version, optional `previous`.
- `versions/<version>/`: immutable application files and `package.json`.
- `data/`: user configurations, logs, appearance and runtime state.
- `runtime/`: private dependencies, independent of application updates.
- `runtime.json`: Python executable and QEMU directory chosen at installation.
- `downloads/`, `staging/`, `health/`: updater-owned work files.

The GUI runs with `QEMUM_APP_DIR`, `QEMUM_DATA_DIR`, `QEMUM_INSTALL_DIR`,
`QEMUM_READY_FILE` and (when requested by the package) `QEMUM_PYTHON`.
The frontend writes its version to the fresh ready file only after its backend
and library are ready. It must keep the process alive for its entire UI lifetime.
Start the update UI with `<install>/QemuM.exe --check-updates`.

## Package

`package.json` contains `schema: 1`, `min_launcher_protocol: 1`,
`channel: "alpha"`, `version: "0.1.0-alpha.1"`, an EXE `entrypoint`,
`requires_python: true|false` and a `files` object mapping every relative file
name to its lowercase SHA-256. The manifest does not hash itself.
ZIP contains exactly these files plus `package.json`; no directory entries,
symlinks, duplicate/case-colliding paths or external paths.

`update.json` is a GitHub Release asset with schema, minimum protocol, channel,
version, package `url` and package `sha256`. Versions use the ordering above.
The launcher also checks the latest 100 releases.

Hashes detect corruption. Authenticity relies on HTTPS and the project's GitHub
release access: a compromised publisher could replace both package and manifest.
Protocol 1 does not claim package signatures or Authenticode signing.

## Transaction and recovery

The launcher holds `running.lock` for the entire frontend lifetime. Updates
require that lock and `update.lock`. They never terminate processes.
Download, validate and unpack into a unique staging directory; verify every file;
move into a new version directory; atomically replace `active.json`.
Existing version directories are never overwritten or automatically removed.
User data and QEMU dependencies are outside the package.

If the new frontend exits without readiness, verify and restore the previous
pointer. A frontend that hangs but remains alive is not killed or rolled back
automatically. Close it to allow the readiness failure to be handled.
Rollback restores application code, not user data. Future data migrations must
be backward compatible or implement their own verified backups/recovery before
signalling readiness. Do not silently introduce destructive migrations.

For an incompatible protocol, publish a new installer and a higher
`min_launcher_protocol`. Old launchers must refuse it with an explanation.
QEMU/Python are pinned dependencies, not automatically updated with the GUI.

The application package may include QemuM.Update.exe: a refreshed update UI
using the same protocol/core. It accepts --check-updates --install-root <root>.
The permanent launcher remains independent; no replacement of the running
launcher is needed for UI changes.


Local L2 switch helpers retain an exclusive-operation lease under
`data/stand-runtime/active/*.lock` independently of the frontend/backend.
The existing updater operation guard rejects replacement while the lease
cannot be opened exclusively. Stop network participants and finish stand
operations first; never replace or kill the live helper to bypass the guard.
A stale unlocked marker does not block updates. The switch executable and
its protocol/SHA256 manifest are included in the app payload and its file hashes.
