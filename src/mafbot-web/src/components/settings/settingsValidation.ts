export interface NamedSetting {
  id: string
  name: string
}

function normalizeName(name: string): string {
  return name.trim().toLowerCase()
}

export function findDuplicateName<T extends NamedSetting>(
  entries: T[],
  name: string,
  editingId?: string | null,
): T | null {
  const normalizedName = normalizeName(name)
  if (!normalizedName) return null

  return entries.find(
    (entry) => entry.id !== editingId && normalizeName(entry.name) === normalizedName,
  ) ?? null
}

export function getDuplicateNameIds<T extends NamedSetting>(entries: T[]): Set<string> {
  const counts = new Map<string, number>()
  for (const entry of entries) {
    const name = normalizeName(entry.name)
    if (name) counts.set(name, (counts.get(name) ?? 0) + 1)
  }

  return new Set(
    entries
      .filter((entry) => {
        const name = normalizeName(entry.name)
        return name !== '' && (counts.get(name) ?? 0) > 1
      })
      .map((entry) => entry.id),
  )
}
