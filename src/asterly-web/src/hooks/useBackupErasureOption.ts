import { useCallback } from 'react'
import { fetchBackupCopies } from '../api/client'
import { useConfirm } from '../components/ui/ConfirmDialog/useConfirm'

/**
 * The follow-up a delete confirmation must raise (#598): backups are snapshots, so deleted
 * text stays readable in every copy taken before the delete. Removing those copies also
 * destroys restore points, which is why it is a separate opt-in and off by default.
 *
 * Resolves to exactly the file names the listing showed, so a copy written after this
 * question was asked is never removed as a side effect. Call it before the delete: a delete
 * that then fails must not have erased backups on the strength of an answer whose action
 * never ran.
 *
 * Resolves to an empty list - keeping every copy - when there are no copies, the user
 * declines, or the listing cannot be read. A failed `GET /api/rooms/backups` must neither
 * block the delete the user confirmed nor silently erase anything.
 */
export function useBackupErasureOption(): () => Promise<string[]> {
  const confirm = useConfirm()

  return useCallback(async () => {
    let names: string[]
    try {
      names = (await fetchBackupCopies()).names
    } catch {
      return []
    }
    if (names.length === 0) return []

    const copies = names.length === 1 ? 'backup copy' : 'backup copies'
    const agreed = await confirm({
      title: `Also delete ${names.length} ${copies}?`,
      message:
        'What you delete stays readable in every copy made before it, until backups prune them. Deleting these copies removes those restore points too.',
      confirmLabel: `Delete ${copies}`,
      tone: 'danger',
    })
    return agreed ? names : []
  }, [confirm])
}
