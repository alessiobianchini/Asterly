# 0016 Generate and attest release SBOMs
Status: accepted
Date: 2026-12-21
Context: Issue 594 requires a CycloneDX SBOM for NuGet and npm dependencies and verifiable provenance without granting attestation rights to the signing or publishing jobs.
Decision: Generate `asterly-sbom.cdx.json` with the SHA-pinned Anchore SBOM action and fixed Syft version in a separate read-only-source job; attest the setup, zip and SBOM there.
Consequences: Only the attestation job receives `id-token: write` and `attestations: write`; older releases have no SBOM or provenance and action/tool upgrades require updating reviewed pins.
