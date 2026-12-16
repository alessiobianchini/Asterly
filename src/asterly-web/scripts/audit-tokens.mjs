import { readdirSync, readFileSync } from 'node:fs'
import { join } from 'node:path'
import { pathToFileURL } from 'node:url'

const literalPatterns = [
  { kind: 'color', pattern: /#[\da-f]{3,8}\b/gi },
  { kind: 'color', pattern: /\b(?:rgb|rgba|hsl|hsla)\(/gi },
  { kind: 'length', pattern: /\b\d*\.?\d+(?:px|rem|em)\b/gi },
]

// Returns the line with comments removed. A `//` inside a string literal is not a
// comment, and `inBlockComment` carries `/* ... */` state across lines so a reference
// such as (issue 570) in prose is never scanned as code.
export function removeComments(line, inBlockComment = false) {
  let code = ''
  let quote = null
  for (let index = 0; index < line.length; index++) {
    const char = line[index]
    if (inBlockComment) {
      if (char === '*' && line[index + 1] === '/') {
        inBlockComment = false
        index++
      }
      continue
    }
    if (quote) {
      code += char
      if (char === '\\') {
        code += line[++index] ?? ''
      } else if (char === quote) {
        quote = null
      }
      continue
    }
    if (char === "'" || char === '"' || char === '`') {
      quote = char
      code += char
      continue
    }
    if (char === '/' && line[index + 1] === '/') break
    if (char === '/' && line[index + 1] === '*') {
      inBlockComment = true
      index++
      continue
    }
    code += char
  }
  return { code, inBlockComment }
}

export function findLiterals(code) {
  const found = []
  for (const { kind, pattern } of literalPatterns) {
    for (const match of code.matchAll(pattern)) found.push({ token: match[0], kind })
  }
  return found.sort((a, b) => a.token.localeCompare(b.token))
}

export function scanFileText(text) {
  const violations = []
  let inBlockComment = false
  text.split('\n').forEach((line, index) => {
    const stripped = removeComments(line, inBlockComment)
    inBlockComment = stripped.inBlockComment
    for (const { token, kind } of findLiterals(stripped.code)) {
      violations.push({ line: index + 1, token, kind })
    }
  })
  return violations
}

function scan(directory, violations) {
  for (const entry of readdirSync(directory, { withFileTypes: true })) {
    const path = join(directory, entry.name)
    if (entry.isDirectory()) {
      scan(path, violations)
    } else if (entry.name.endsWith('.tsx') && !entry.name.endsWith('.test.tsx')) {
      for (const { line, token, kind } of scanFileText(readFileSync(path, 'utf8'))) {
        violations.push(`${path}:${line}: ${kind} literal ${token}`)
      }
    }
  }
  return violations
}

if (import.meta.url === pathToFileURL(process.argv[1] ?? '').href) {
  const violations = scan('src', [])
  if (violations.length) {
    console.error(`Move these component literals into design tokens:\n${violations.join('\n')}`)
    process.exitCode = 1
  } else {
    console.log('No hardcoded component colors or arbitrary spacing/typography units.')
  }
}
