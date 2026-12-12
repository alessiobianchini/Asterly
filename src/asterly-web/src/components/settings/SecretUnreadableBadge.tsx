import { KeyRound } from 'lucide-react'

/** Shown when a stored secret cannot be decrypted (database moved or keyring lost): it is treated as missing. */
export function SecretUnreadableBadge({ label, title = 'The stored secret cannot be decrypted on this machine and is treated as missing.' }: { label: string; title?: string }) {
  return (
    <span
      className="inline-flex items-center gap-1 rounded-full bg-rose-50 px-2 py-0.5 text-xs font-medium text-rose-700"
      title={title}
    >
      <KeyRound className="h-3 w-3" aria-hidden="true" />
      {label}
    </span>
  )
}
