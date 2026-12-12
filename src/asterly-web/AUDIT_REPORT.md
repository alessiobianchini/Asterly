# UI quality audit

Date: 2026-12-01. Related issues: #7, #23, #25.

## Outcome and boundaries

The focused accessibility/responsive fixes in #7 and the conversation-following
behavior in #23 are implemented. #25 is **partially addressed**, not a claim of
complete WCAG conformance or exhaustive visual coverage. Keep all issues open
until the PR is merged and its behavior is verified; #25 also needs the remaining
work below.

## Findings and fixes

| Area | Finding | Fix |
|---|---|---|
| Conversation | Only message/approval counts triggered smooth scrolling; streamed text growth did not. Manual reading was interrupted. | Follow content commits and ResizeObserver notifications only while within 50px of the bottom. Pause on manual scroll-up, resume near the bottom or via an explicit button, and reset following on room changes. Use immediate scrolling, not queued smooth animations. |
| Browser anchoring | Real streamed tokens moved paused history even when application scrolling was off. | Disable native scroll anchoring in the conversation; real-browser streaming tests preserve the reading position. |
| Keyboard | Settings tabs lacked arrow/Home/End navigation and linked panels. Mobile navigation needed disclosure/focus handling. | Roving tab focus, linked tabpanel, skip links, mobile navigation disclosure with Escape and focus return. |
| Names/focus | Composer, attachment input, approval comment, and assignment checkboxes needed explicit contextual names. Hidden attachment input was unreachable by keyboard. | Accessible names, keyboard-reachable file input with parent focus outline, shared high-visibility focus-visible treatment, focusable horizontally scrollable code. Mention options stay associated with the composer. |
| Contrast | Muted slate text failed on light surfaces and dark hover rows; dark Clear-button hover text used a light-theme color. Code blocks inherited inverted slate colors in dark mode. Review also caught near-identical dark pending-badge text/background that axe did not flag automatically. | Accessible muted text palette, explicit dark hover mappings, stable semantic code surfaces/ink, readable success buttons/status badges, and contrast-enhanced form borders. Badge regressions use an explicit measured 4.5:1 threshold in addition to axe. |
| Layout | Fixed-width sidebar and non-wrapping toolbar/settings rows crowded narrow screens. Long messages/code could force the layout wider. | Collapsible mobile sidebar, wrapping toolbar/settings rows, dynamic viewport height, shrinkable conversation/composer/message containers, contained keyboard-scrollable code. |
| Targets/states | Many compact controls were below 44px. Copy actions depended on hover. | Minimum 44px control/label targets, visible touch copy controls, existing disabled/loading/error semantics retained, active/disabled shared treatment. |
| Motion | Pulse/spin/transitions did not respect reduced motion consistently. | Shared motion tokens and reduced-motion overrides; streaming does not animate scrolling. |
| Tokens | Component color literals and arbitrary font/height units were scattered. | Persisted avatar presets moved to tokens.json; named micro/caption/code sizes and standard sizing utilities replace component literals. Add a source audit. |

## Verification matrix

The browser suite uses deterministic intercepted API data and the real Vite
application, Chromium, and axe-core. It does not call an LLM or modify live data.

| Surface/state | Light + dark | Widths | Evidence |
|---|---|---|---|
| Populated chat, pending approval, long URL, overflowing code | Yes | 320, 375, 768, 1024, 1440 | axe WCAG A/AA scan; containment assertions |
| Mobile sidebar expanded; desktop room-row hover; Clear hover | Yes | Same five widths where applicable | axe scans and navigation assertions |
| Bots, Rooms, LLM Endpoints, Plugins & MCP: populated lists and create forms | Yes | Same five widths | axe scans and containment assertions |
| Chat and four settings sections | Yes | 43 sampled widths from 320 to 1600, including 640/641 and 1024/1025; height 640 | Document-width sweep |
| Populated chat + four settings lists + four create forms | Yes | 375, 768, 1024, 1440 | 72 screenshot baselines |
| Sign-in and settings load failure | Yes | 375 | axe scans, containment, four screenshot baselines |
| Incremental streaming, scroll-up, threshold resume, stable page chrome | Yes | 375 and 1440 | Four controlled ReadableStream browser tests; no reading-position movement |
| Jump button, keyboard focus, mention selection, reduced motion | Covered | Browser interaction cases | Focus/selection checks; actual streaming spinner duration check |
| Threshold boundary and resize lifecycle | Theme-independent | jsdom | Focused unit tests for 50px vs 51px, pause/resume, room change, resize and observer cleanup |

Browser axe assertions require **zero violations** in the scanned
states; this is not a guarantee about unscanned states or arbitrary user content.

Final local verification passed: `pnpm lint`, `pnpm audit:tokens`, `pnpm test`
(80 tests), `pnpm build`, and `pnpm test:browser` (21 cases, without updating
screenshots). The suite retains 76 Windows/Chromium screenshot baselines.
After merging the Asterly branding and workspace wiki changes from main, ten
chat/sign-in baselines were intentionally refreshed for the new branding, wiki
navigation, and composer hint. The other baselines were unchanged. The merged
backend also passed its Release build and all 455 tests, with 84.91% API line
coverage against the merged 80% CI gate.
The later end-to-end testing merge retains both browser suites: `pnpm test:e2e`
runs the four real-backend flows using `playwright.config.ts`, while
`pnpm test:browser` uses `playwright.audit.config.ts` for the deterministic
Windows accessibility/visual audit.

## Component state coverage and remaining debt

| Component family | Automated coverage | Remaining work |
|---|---|---|
| Shell/navigation | Default, selected, mobile disclosure, keyboard focus, Escape/return, row hover | Screen-reader walkthrough and OS/browser combinations |
| Settings lists/forms | Default and create-editor screenshots, native controls, tab switching; existing unit tests for saves and errors | Every edit form, provider-specific subform, validation/loading/success/error combination needs its own visual baseline |
| Chat/composer | History, code overflow, mention keyboard selection, disabled send, streaming, stop control, paused/resumed following | Visual baselines for every tool/run/error/escalation permutation, attachment picker in desktop WebView |
| Approval | Pending populated card, names, focusable review target; existing approve/reject/failure unit tests | Visual baselines for submitting, approved, rejected, and long/error combinations |
| Auth/error surfaces | Sign-in and settings load error scanned and snapshotted | React ErrorBoundary crash-screen visual baseline and assistive-technology testing |
| Motion | Reduced-motion streaming spinner and immediate scroll behavior | OS-level WebView verification and all non-reduced animation states |
| Workspace wiki (merged from main) | Existing functional unit tests; source literals use shared typography tokens | Dedicated responsive, axe, keyboard, and visual coverage is not included in this audit |

Additional #25 debt:

- The application still uses Tailwind palette utilities adapted centrally for both
  themes. Converting every component to semantic-only utility names is not done.
  Existing half-step spacing tokens also remain; this is not a complete 4px-rhythm
  redesign.
- CSS custom properties remain the source of truth for theme values. tokens.json
  catalogs those variables plus spacing, typography, radius, elevation, motion,
  breakpoint, and layer references; it is not a generated single-source token
  build pipeline.
- Custom persisted avatar colors are user data and remain supported. Decorative
  avatars are hidden from assistive technology; arbitrary custom color choices
  are not certified for text contrast.
- The source-literal audit covers non-test TSX components. It detects hex/color
  function literals and raw px/rem/em values, but is not a full CSS/JS AST policy
  checker or semantic-token migration.
- Screenshots are Windows/Chromium baselines. The browser CI job uses Windows;
  Firefox, WebKit, Linux/macOS fonts, actual mobile devices, desktop WebView,
  zoom/high-contrast modes, and manual screen-reader behavior are not verified.
- Responsive sweeps sample widths; they do not mathematically prove containment
  at every possible width or for unlimited user-supplied content.

## Reproduction and maintenance

From `src\asterly-web`:

```powershell
pnpm install --frozen-lockfile
pnpm exec playwright install chromium
pnpm lint
pnpm audit:tokens
pnpm test
pnpm build
pnpm test:browser
```

Only intentionally accept reviewed UI changes with
`pnpm test:browser --update-snapshots` on Windows. The browser server is started
and stopped by Playwright, binds only to loopback, and refuses an occupied port
instead of reusing an unrelated running application. Failure traces/screenshots
are ignored locally and uploaded as CI artifacts.
