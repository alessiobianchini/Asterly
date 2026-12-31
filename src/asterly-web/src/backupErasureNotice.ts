/**
 * The one wording for "a backup copy survived the erasure" (#1071). A delete that succeeded
 * still has to say that what was deleted stays readable in a copy the server could not remove,
 * so every surface that reports a delete - the chat page and the rooms settings - renders this
 * same sentence instead of each page inventing its own.
 */
export function backupCopiesKeptNotice(count: number): string | null {
  if (count <= 0) return null
  return count === 1
    ? '1 backup copy could not be deleted. What you deleted is still readable in it.'
    : `${count} backup copies could not be deleted. What you deleted is still readable in them.`
}
