# 0017 Validate and publish release third-party notices
Status: accepted
Date: 2026-12-21
Context: Issue 850; the standalone build populates `src/Asterly.Desktop/obj/project.assets.json` before the generator reads the dependency graph; later release jobs receive artifacts, not that package metadata.
Decision: Run the generator's `-Check` in `build-standalone` after the self-contained publish and generator run, then stage the checked file as a release asset and in the Windows ZIP before archiving.
Consequences: Missing files or direct dependency coverage fail the release; `NEEDS REVIEW` entries remain non-fatal. Job permissions and signing boundaries do not change.
