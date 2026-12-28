# Releasing

How a release is built, signed and verified. Releases are cut by the maintainer; contributors do not tag or bump
versions. For the checks that run before a release, see [Development](development.md#ci).

## Release workflow

- **Desktop Release (`.github/workflows/release-desktop.yml`)**: Runs on `v*.*.*` tag pushes or `workflow_dispatch`. Before the signing certificate is touched, the gate in `.github/scripts/Assert-ReleaseChecksGreen.ps1` reads the check runs of the tagged commit with `gh api` and fails unless all four required CI checks — `.NET 11 Build & Test`, `Desktop Build`, `React Lint, Test & Build` and `UI Accessibility & Visual Regression` — are `completed` with conclusion `success`. It fails closed: a missing, queued, in-progress, skipped, cancelled or failed check blocks the release. When one commit carries several runs of a job (a re-run, or a second workflow run such as the weekly schedule), the newest one decides and it is identified from the run data itself — attempt number, then start time, then check-run id — because the commits endpoint may report no attempt number at all, so payload order alone must never pick the run; a newest run that has not finished still blocks and says to re-run the release job once CI is green. The gate is skipped on `workflow_dispatch`, which publishes nothing. Its parsing and fail-closed rules are covered without any API call by `.github/scripts/Test-ReleaseChecksGate.ps1`, which also asserts the four required names are exactly the job names in `ci.yml`, so a new CI job must be added to the gate rather than ship un-gated. Builds the Windows setup installer and standalone ZIP and uploads both as workflow artifacts; a separate `publish-release` job then downloads them with the preinstalled `gh` CLI and publishes the GitHub Release with generated notes on tag pushes. That job maps no `WINDOWS_SIGNING_*` secret and holds only `contents: write` and `actions: read`, so one leaked workflow token cannot reach both the signing key and the public release, and `.github/scripts/Test-ReleaseSigning.ps1` fails CI if the publisher ever moves back. Manual dispatch builds artifacts but does not publish a release. Release tags must point to `main`; their version overrides the shared version in `Directory.Build.props`, which is used for manual and local builds.

To build locally, use a Windows machine with the [prerequisites](development.md#prerequisites). The script builds the web client, publishes
the self-contained executable under `publish/Asterly-win-x64/`, and compiles `publish/Asterly-Setup.exe` (and a byte-identical `publish/MAFBot-Setup.exe` for builds from before the rename) when Inno
Setup 6 is installed:

```powershell
.\installer\build-standalone.ps1 -Version 1.0.0
```

To publish a release, verify the changes on `main`, create an annotated `vX.Y.Z` tag, and push it. The tag must match
that format; the workflow takes its version from the tag and publishes the ZIP and installer to GitHub Releases.

```powershell
git tag -a v1.0.0 -m "Release v1.0.0"
git push origin v1.0.0
```


## Release signing and update verification

Every release publishes a `SHA256SUMS` asset next to the installer and ZIP. Before running a downloaded
`Asterly-Setup.exe`, the in-app updater checks that its SHA-256 is listed there and refuses it otherwise.

To Authenticode-sign `Asterly.exe` and `Asterly-Setup.exe`, the maintainer adds two repository secrets
(Settings > Secrets and variables > Actions):

| Secret | Value |
|---|---|
| `WINDOWS_SIGNING_CERT_BASE64` | The code-signing certificate as a password-protected PFX, base64-encoded (`[Convert]::ToBase64String([IO.File]::ReadAllBytes('cert.pfx'))`). |
| `WINDOWS_SIGNING_CERT_PASSWORD` | The PFX password. |

A `v*` tag run **fails** if either secret is missing: it refuses to publish binaries that clients would
trust with only a checksum (issue #588). An unsigned build is allowed only for a manually triggered
`workflow_dispatch` run, which logs an "Unsigned test build" warning and must not be published. With both
secrets set, the workflow signs (SHA-256 digest, RFC 3161 timestamp) and pins the certificate subject into `Asterly.exe`: from
then on the updater also requires a valid Authenticode signature from that exact subject, so a renewed certificate
must keep the same subject. When any check fails the updater deletes the download, installs nothing and points the
user to the release page. Users can check a manual download with `Get-FileHash Asterly-Setup.exe` against `SHA256SUMS`.

Until a publicly trusted certificate is available, releases are signed with a self-signed certificate
(`CN=Asterly Release (self-signed)`). Windows does not trust it by default, so SmartScreen still shows an unknown
publisher and the in-app updater refuses a downloaded installer on a machine where the certificate is not installed as
trusted (it deletes the download and points to the release page). To use auto-update, export the certificate from the
signature of `Asterly-Setup.exe` (Properties > Digital Signatures > Details > View Certificate > Details > Copy to file)
and add it to *Trusted Publishers* and *Trusted Root Certification Authorities*, for example through Group Policy.
Otherwise install manually after checking `SHA256SUMS`. Switching to another certificate changes the pinned subject, so
the first release after that must be installed manually.

