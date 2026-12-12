import { readdirSync, readFileSync } from 'node:fs'
import { join } from 'node:path'

const violations = []
const literals = /#[\da-f]{3,8}\b|\b(?:rgb|rgba|hsl|hsla)\(|\b\d*\.?\d+(?:px|rem|em)\b/gi

function scan(directory) {
  for (const entry of readdirSync(directory, { withFileTypes: true })) {
    const path = join(directory, entry.name)
    if (entry.isDirectory()) {
      scan(path)
    } else if (entry.name.endsWith('.tsx') && !entry.name.endsWith('.test.tsx')) {
      readFileSync(path, 'utf8').split('\n').forEach((line, index) => {
        const matches = line.match(literals)
        if (matches) violations.push(`${path}:${index + 1}: ${matches.join(', ')}`)
      })
    }
  }
}

scan('src')
if (violations.length) {
  console.error(`Move component color/spacing/typography literals into tokens:\n${violations.join('\n')}`)
  process.exitCode = 1
} else {
  console.log('No hardcoded component colors or arbitrary spacing/typography units.')
}
