/**
 * Where a remembered verdict comes from (#959).
 *
 * The plugin test outcome (#954) and the rejected-endpoint-key flag (#955) are both kept in `localStorage`, which
 * browsers partition by origin - scheme, host *and* port. The desktop host prefers port 5288 and falls back to an
 * ephemeral one when it is taken (`TrayApplicationContext.cs:812-829`), and `127.0.0.1` and `localhost` are different
 * origins, so a remembered verdict can simply be absent on the next launch, with nothing in the row saying the app
 * did not re-check it. The fix for that is #960 (keep the address stable); this string is what the UI says in the
 * meantime, so a remembered fact is never mistaken for a fresh one.
 */
export const REMEMBERED_VERDICT_NOTE =
  'Remembered in this browser for the address Asterly was opened on; it is not carried over if the app starts on a different address.'

/** The badge's own wording, with the disclosure appended when the fact came from storage rather than this visit. */
export function withRememberedNote(baseTitle: string, remembered: boolean): string {
  return remembered ? `${baseTitle} ${REMEMBERED_VERDICT_NOTE}` : baseTitle
}
