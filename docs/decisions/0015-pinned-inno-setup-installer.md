# 0015 Pin the Inno Setup installer
Status: accepted
Date: 2026-12-20
Context: Issue 591 found that release-desktop.yml installed Inno Setup from mutable Chocolatey metadata; the build requires Inno Setup 6.
Decision: Pin the official Inno Setup 6.7.4 installer URL and SHA-256 in installer/inno-setup-integrity.json; verify the downloaded bytes before execution and verify the installed compiler version.
Consequences: Updating Inno Setup requires reviewing the official versioned release and computing a new local SHA-256; the build continues using major version 6.
