function parseConfigObject(configJson: string): Record<string, unknown> | null {
  try {
    const parsed = JSON.parse(configJson || '{}') as unknown
    if (parsed && typeof parsed === 'object' && !Array.isArray(parsed)) {
      return parsed as Record<string, unknown>
    }
    return null
  } catch {
    return null
  }
}

export function parseConfigMap(configJson: string): Record<string, string> {
  const parsed = parseConfigObject(configJson)
  if (!parsed) {
    return {}
  }
  const out: Record<string, string> = {}
  for (const [k, v] of Object.entries(parsed)) {
    if (typeof v === 'string') out[k] = v
  }
  return out
}

export function updateConfigKey(configJson: string, key: string, value: string): string {
  const parsed = parseConfigObject(configJson)
  if (!parsed) {
    return configJson
  }
  parsed[key] = value
  return JSON.stringify(parsed, null, 2)
}

const SECRET_PLACEHOLDER = '***'

// Mirrors PluginConfigHelper.IsSecretKey on the server, so the JSON view hides exactly what the API redacts.
function isSecretConfigKey(key: string): boolean {
  const k = key.toLowerCase()
  return (
    ['token', 'secret', 'password', 'apikey', 'api_key', 'credential', 'connectionstring'].some((p) => k.includes(p)) ||
    k === 'pat' ||
    k === 'authorization'
  )
}

// The Config JSON textarea shows secrets as *** so a typed token is not readable on screen (issue 282). The real value
// stays in the form state; the masked fields above are where it is typed.
export function maskConfigSecrets(configJson: string): string {
  const parsed = parseConfigObject(configJson)
  if (!parsed) {
    return configJson
  }
  let changed = false
  for (const [key, value] of Object.entries(parsed)) {
    if (isSecretConfigKey(key) && typeof value === 'string' && value !== '' && value !== SECRET_PLACEHOLDER) {
      parsed[key] = SECRET_PLACEHOLDER
      changed = true
    }
  }
  return changed ? JSON.stringify(parsed, null, 2) : configJson
}

// A *** left in the edited text means "keep the value held in the form" (a typed token, or the server's own ***).
export function unmaskConfigSecrets(edited: string, current: string): string {
  const parsedEdited = parseConfigObject(edited)
  const parsedCurrent = parseConfigObject(current)
  if (!parsedEdited || !parsedCurrent) {
    return edited
  }
  let changed = false
  for (const [key, value] of Object.entries(parsedEdited)) {
    const held = parsedCurrent[key]
    if (isSecretConfigKey(key) && value === SECRET_PLACEHOLDER && typeof held === 'string') {
      parsedEdited[key] = held
      changed = true
    }
  }
  return changed ? JSON.stringify(parsedEdited, null, 2) : edited
}
