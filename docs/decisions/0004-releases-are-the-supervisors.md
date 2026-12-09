# 0004 Releases are the supervisor's
Status: accepted
Date: 2026-12-09
Context: releases are signed with a self-signed certificate pinned by the updater; a wrong tag cannot be recalled.
Decision: bots never bump `Directory.Build.props`, tag, publish or install. The supervisor bumps the version by pull
request, tags `vX.Y.Z` with human consent, verifies SHA256SUMS and the Authenticode signature, then installs.
Consequences: a fix reaches users only when the supervisor cuts the release.
