import { useCallback, useState, type Dispatch, type SetStateAction } from 'react'
import { updateRoomTurboMode } from '../api/client'
import { TURBO_LOCK_KEY, describeLockedSetting } from '../components/settings/settingsLocks'
import { useConfirm } from '../components/ui/ConfirmDialog/useConfirm'
import type { RoomResponse } from '../types/api'
import { turboModeIsLocked, useLockedSettings } from './useLockedSettings'
import { useTurboBannerHidden } from './useTurboBannerHidden'

/** What the Turbo Mode switch of the open room shows, and the one way to flip it (button, shortcut and banner). */
export function useTurboMode({
  activeRoom,
  setRooms,
  setPageError,
}: {
  activeRoom: RoomResponse | null
  setRooms: Dispatch<SetStateAction<RoomResponse[]>>
  setPageError: (message: string | null) => void
}) {
  const confirm = useConfirm()
  const [turboAnnouncement, setTurboAnnouncement] = useState('')
  const { hidden: turboBannerHidden, hide: hideTurboBanner, show: showTurboBanner } = useTurboBannerHidden(activeRoom?.id ?? '')
  // #918: Turbo removes every approval gate, so an organization that pinned TurboMode:Allowed=false must own that
  // switch. The lock comes from the backend's own answer (GET /api/app-settings), never guessed here (#830): while
  // the read has not answered the control is inert rather than optimistically on, and when it failed the surface
  // says so with a retry instead of presenting a plainly editable permission.
  const locks = useLockedSettings()
  const turboIsLocked = turboModeIsLocked(locks)
  // Unknown answer (still reading, or a failed read) keeps the control inert rather than optimistically editable.
  const turboLockUnknown = locks.pending || locks.failed
  // Only turning Turbo *on* is the privileged action. Turning it off always reduces what runs unsupervised, so a
  // withheld answer must not strand a room that is already running (#922 review); a *confirmed* lock keeps the toggle
  // inert in both directions per #918, and its way out is the banner's Turn off, which the backend always permits.
  const turboInert = turboIsLocked || (turboLockUnknown && !activeRoom?.turboModeEnabled)
  // Review finding on #924 (F1): TurboModePolicy.Effective = roomTurboModeEnabled && IsAllowed, so a room whose stored
  // flag survived an organization pin runs nothing unsupervised. The control must report what is in effect, otherwise
  // an aria-pressed="true" toggle sits next to copy saying the organization disabled it.
  const turboEffective = Boolean(activeRoom?.turboModeEnabled) && !turboIsLocked
  const turboManagedReason = describeLockedSetting(TURBO_LOCK_KEY).reason
  // #924 review (UX finding 2): under a confirmed lock this toggle is inert in both directions, so the note has to name
  // the control that still clears the flag - the banner's Turn off. Only point at it when that banner is rendered.
  const turboExitHint =
    activeRoom?.turboModeEnabled && !turboBannerHidden ? ' Use "Turn off" in the Turbo Mode warning below.' : ''

  const handleToggleTurboMode = useCallback(async () => {
    if (!activeRoom) return
    const enabling = !activeRoom.turboModeEnabled
    // #918: the shortcut shares this entry point with the button, so the managed check lives here - guarding only
    // the markup would leave Ctrl+Shift+T flipping a permission the organization withdrew. Fail-closed for *enabling*
    // while the answer is pending or failed: unlike a text field, this control removes every approval gate, so an
    // unknown answer must not default to "allowed". Turning it *off* stays allowed in that state, because it can only
    // reduce what runs unsupervised and the control above is rendered enabled - refusing silently would be worse.
    // #924 F2: the off direction stays available even under a confirmed lock - RoomsEndpoints refuses only
    // `enabled && !IsAllowed`, because forbidding the way out would itself lock a room into the state it forbids.
    if (turboIsLocked && enabling) {
      setTurboAnnouncement(`Turbo Mode is managed by your organization. ${turboManagedReason}`)
      return
    }
    if (turboLockUnknown && enabling) {
      setTurboAnnouncement('The managed state of Turbo Mode is not available yet.')
      return
    }
    // Turbo removes every approval gate (decision 0008): turning it on takes a deliberate yes, turning it off does not.
    if (enabling) {
      const enabled = await confirm({
        title: `Turn on Turbo Mode in ${activeRoom.name}?`,
        message: 'Every tool call (terminal commands, file edits, GitHub actions) will run without approval.',
        confirmLabel: 'Turn on Turbo Mode',
      })
      if (!enabled) return
    }
    setPageError(null)
    try {
      const updated = await updateRoomTurboMode(activeRoom.id, enabling)
      setRooms((prev) => prev.map((room) => room.id === updated.id ? updated : room))
      // A fresh Turbo session shows the warning again, even if the strip was hidden during the last one.
      if (enabling) showTurboBanner()
      setTurboAnnouncement(updated.turboModeEnabled ? 'Turbo Mode is on: tools run without approval.' : 'Turbo Mode is off.')
    } catch (err: unknown) {
      setPageError(err instanceof Error ? err.message : 'Failed to update Turbo Mode.')
    }
    // The lock flags are read inside the handler (the shortcut shares it), so they belong in the dependencies: a
    // stale closure would keep answering with the pre-read "pending" verdict after the read has resolved.
  }, [activeRoom, confirm, setPageError, setRooms, showTurboBanner, turboIsLocked, turboLockUnknown, turboManagedReason])

  return {
    announcement: turboAnnouncement,
    bannerHidden: turboBannerHidden,
    hideBanner: hideTurboBanner,
    locks,
    isLocked: turboIsLocked,
    isInert: turboInert,
    isEffective: turboEffective,
    managedReason: turboManagedReason,
    exitHint: turboExitHint,
    toggle: handleToggleTurboMode,
  }
}
