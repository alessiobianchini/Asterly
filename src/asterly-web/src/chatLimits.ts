/** Mirrors ChatAguiEndpoints.MaxMessageLength on the server (a longer message is rejected with 400). */
export const MAX_MESSAGE_LENGTH = 100_000
/** The remaining-characters counter appears once the draft gets this close to the limit. */
export const MESSAGE_COUNTER_THRESHOLD = 90_000
/** Messages longer than this are collapsed in the timeline behind a Show more button. */
export const COLLAPSE_CHAR_THRESHOLD = 3_000
export const COLLAPSE_LINE_THRESHOLD = 25
