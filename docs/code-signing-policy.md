# Code signing policy

Who may sign Asterly, what gets signed, and how a signed release is built.

## Status

Asterly is preparing an application to the [SignPath Foundation](https://signpath.org/) for a free open source
code signing certificate. It has **not** been accepted, and no release is signed by the foundation. Current releases
carry a self-signed certificate, which Windows does not trust by default; see
[Releasing](releasing.md#release-signing-and-update-verification).

If the application is accepted, this statement applies to the releases signed that way:

> Free code signing provided by [SignPath.io](https://about.signpath.io/), certificate by
> [SignPath Foundation](https://signpath.org/).

Windows would then show SignPath Foundation as the publisher.

## Team roles

| Role | Who |
|---|---|
| Authors (may change the source without further review) | [@alessiobianchini](https://github.com/alessiobianchini) |
| Reviewers (review every change from anyone else) | [@alessiobianchini](https://github.com/alessiobianchini) |
| Approvers (approve each signing request) | [@alessiobianchini](https://github.com/alessiobianchini) |

Every member must use multi-factor authentication for GitHub and for SignPath.

## What is signed

- Only `Asterly.exe` and `Asterly-Setup.exe`, built from this repository. Third-party components keep their own
  signature or stay unsigned; they are listed in [THIRD-PARTY-NOTICES.txt](../THIRD-PARTY-NOTICES.txt).
- Only builds of a version tag that points to `main`, made by the
  [release workflow](../.github/workflows/release-desktop.yml) on GitHub-hosted runners after the required checks pass.
- Never a build made on a developer's machine.

Under the SignPath program, each release also needs a manual approval before it is signed.

## Privacy policy

The project operates no server, receives no data and has no telemetry. Asterly does contact other systems:

- the LLM endpoint, plugins and Telegram bridge that you configure. They receive the content needed to work, such as
  chat messages, under their own privacy policies;
- GitHub, to check for updates. An administrator can turn this off with the `Updates:Enabled` machine policy.

[Data handling](data-handling.md) lists every destination, what is sent and when.

## Changes to your system

Besides its program folder and data folder, Asterly adds an uninstall entry, a Start menu shortcut, an optional
start-at-sign-in entry and the `AsterlyWatchdog` scheduled task, which restarts the app after an unexpected exit. You can
[turn the task off](resilience.md#unexpected-exits). [Uninstalling](admin-guide.md#uninstall) removes all of these except your
data, and that page explains how to delete it.

## Report a problem

If you think a signed file is malicious or was not built from this repository, follow [SECURITY.md](../SECURITY.md).
