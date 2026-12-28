import { memo, useEffect, useRef, useState, type ReactNode } from 'react'
import { Check, Copy } from 'lucide-react'
import type { WikiLink } from '../types/api'

// C0 controls (0x00-0x1F, which includes tab, LF and CR) and DEL (0x7F). Scanned by code point so this
// file's own source stays free of control characters.
function hasControlCharacter(value: string): boolean {
  for (let index = 0; index < value.length; index += 1) {
    const code = value.charCodeAt(index)
    if (code <= 0x1f || code === 0x7f) {
      return true
    }
  }
  return false
}

// Returns the parsed URL instead of a boolean so the caller renders exactly the value that was validated.
// Two inputs are rejected before the protocol check, because the WHATWG parser rewrites them into a URL
// whose origin differs from the text the reader sees: control characters (it deletes tab/CR/LF and
// percent-encodes DEL) and embedded credentials (which let model-authored link text hide the destination).
// Issue 994, CodeQL js/xss-through-dom.
function safeHttpUrl(raw: string): URL | null {
  if (hasControlCharacter(raw)) {
    return null
  }
  try {
    const parsed = new URL(raw)
    if (parsed.protocol !== 'http:' && parsed.protocol !== 'https:') {
      return null
    }
    return parsed.username === '' && parsed.password === '' ? parsed : null
  } catch {
    return null
  }
}

function renderInline(text: string, onWikiLink?: (target: string) => void, wikiLinks?: WikiLink[]): ReactNode[] {
  const parts: ReactNode[] = []
  const regex = /(`[^`]+`|\*\*[^*]+\*\*|\[\[[^\]]+\]\]|\[[^\]]+\]\([^)]+\)|@[a-zA-Z0-9_-]{2,32})/g
  let lastIndex = 0
  let match: RegExpExecArray | null
  let key = 0

  while ((match = regex.exec(text)) !== null) {
    if (match.index > lastIndex) {
      parts.push(text.slice(lastIndex, match.index))
    }
    const token = match[0]
    if (token.startsWith('`') && token.endsWith('`')) {
      parts.push(
        <code
          key={key++}
          className="rounded bg-slate-200/80 px-1 py-0.5 font-mono text-code text-slate-900"
        >
          {token.slice(1, -1)}
        </code>,
      )
    } else if (token.startsWith('**') && token.endsWith('**')) {
      parts.push(
        <strong key={key++} className="font-semibold">
          {token.slice(2, -2)}
        </strong>,
      )
    } else if (token.startsWith('[[') && token.endsWith(']]')) {
      const wikiMatch = token.match(/^\[\[([^\]|]+)(?:\|([^\]]+))?\]\]$/)
      if (!wikiMatch || !onWikiLink) {
        parts.push(token)
      } else {
        const target = wikiMatch[1].trim()
        const link = wikiLinks?.find((item) => item.target.toLowerCase() === target.toLowerCase())
        const isBroken = link?.isBroken ?? true
        parts.push(
          <button
            key={key++}
            type="button"
            onClick={() => onWikiLink(target)}
            title={isBroken ? `Create missing wiki page: ${target}` : `Open wiki page: ${target}`}
            className={`font-medium underline decoration-dotted underline-offset-2 ${
              isBroken
                ? 'text-rose-600 hover:text-rose-700'
                : 'text-indigo-600 hover:text-indigo-700'
            }`}
          >
            {wikiMatch[2]?.trim() || target}
          </button>,
        )
      }
    } else if (token.startsWith('[')) {
      const linkMatch = token.match(/^\[([^\]]+)\]\(([^)]+)\)$/)
      const safeUrl = linkMatch && safeHttpUrl(linkMatch[2].trim())
      if (safeUrl) {
        parts.push(
          <a
            key={key++}
            href={safeUrl.href}
            target="_blank"
            rel="noopener noreferrer"
            className="font-medium text-indigo-600 underline decoration-indigo-300 underline-offset-2 hover:text-indigo-700"
          >
            {linkMatch[1]}
          </a>,
        )
      } else {
        parts.push(token)
      }
    } else if (token.startsWith('@')) {
      parts.push(
        <span key={key++} className="font-semibold text-indigo-600">
          {token}
        </span>,
      )
    }
    lastIndex = match.index + token.length
  }

  if (lastIndex < text.length) {
    parts.push(text.slice(lastIndex))
  }

  return parts
}

function CodeBlock({ lang, code }: { lang: string; code: string }) {
  const [copied, setCopied] = useState(false)
  const timerRef = useRef<number | null>(null)

  useEffect(() => {
    return () => {
      if (timerRef.current !== null) {
        window.clearTimeout(timerRef.current)
      }
    }
  }, [])

  async function handleCopy() {
    try {
      await navigator.clipboard.writeText(code)
      setCopied(true)
      if (timerRef.current !== null) {
        window.clearTimeout(timerRef.current)
      }
      timerRef.current = window.setTimeout(() => {
        setCopied(false)
        timerRef.current = null
      }, 1500)
    } catch {
      // Ignore clipboard errors in restricted environments.
    }
  }

  return (
    <div className="maf-code my-2 overflow-hidden rounded-lg border">
      <div className="maf-code-header flex items-center justify-between border-b px-3 py-1 text-caption">
        <span className="font-mono">{lang || 'code'}</span>
        <button
          type="button"
          onClick={() => void handleCopy()}
          className="inline-flex items-center gap-1 rounded px-1.5 py-0.5"
        >
          {copied ? <Check className="maf-code-success h-3 w-3" /> : <Copy className="h-3 w-3" />}
          {copied ? 'Copied' : 'Copy'}
        </button>
      </div>
      <pre tabIndex={0} aria-label={`${lang || 'Code'} code block`} className="overflow-x-auto p-3 font-mono text-xs leading-relaxed">
        <code>{code}</code>
      </pre>
    </div>
  )
}

export const MarkdownContent = memo(function MarkdownContent({
  content,
  onWikiLink,
  wikiLinks,
}: {
  content: string
  onWikiLink?: (target: string) => void
  wikiLinks?: WikiLink[]
}) {
  const segments = content.split(/(```[^\r\n`]*\r?\n[\s\S]*?```)/g)

  return (
    <div className="space-y-1.5 leading-relaxed">
      {segments.map((segment, segIdx) => {
        if (segment.startsWith('```') && segment.endsWith('```')) {
          const firstNewline = segment.indexOf('\n')
          const lang = firstNewline > 3 ? segment.slice(3, firstNewline).trim() : ''
          const code = firstNewline > -1 ? segment.slice(firstNewline + 1, -3).replace(/\n$/, '') : segment.slice(3, -3)
          return <CodeBlock key={segIdx} lang={lang} code={code} />
        }

        const lines = segment.split('\n')
        return (
          <div key={segIdx} className="space-y-1">
            {lines.map((line, lineIdx) => {
              if (!line.trim()) {
                return <div key={lineIdx} className="h-1" />
              }
              if (line.startsWith('### ')) {
                return (
                  <h4 key={lineIdx} className="pt-1 text-sm font-semibold text-slate-900">
                    {renderInline(line.slice(4), onWikiLink, wikiLinks)}
                  </h4>
                )
              }
              if (line.startsWith('## ')) {
                return (
                  <h3 key={lineIdx} className="pt-1 text-base font-semibold text-slate-900">
                    {renderInline(line.slice(3), onWikiLink, wikiLinks)}
                  </h3>
                )
              }
              if (line.startsWith('# ')) {
                return (
                  <h2 key={lineIdx} className="pt-1 text-base font-bold text-slate-900">
                    {renderInline(line.slice(2), onWikiLink, wikiLinks)}
                  </h2>
                )
              }
              if (/^\s*[-*]\s+/.test(line)) {
                return (
                  <div key={lineIdx} className="flex gap-2 pl-2">
                    <span className="text-slate-400">&bull;</span>
                    <span>{renderInline(line.replace(/^\s*[-*]\s+/, ''), onWikiLink, wikiLinks)}</span>
                  </div>
                )
              }
              if (/^\s*\d+\.\s+/.test(line)) {
                const numMatch = line.match(/^\s*(\d+\.)\s+(.*)$/)
                if (numMatch) {
                  return (
                    <div key={lineIdx} className="flex gap-2 pl-2">
                      <span className="font-medium text-slate-500">{numMatch[1]}</span>
                      <span>{renderInline(numMatch[2], onWikiLink, wikiLinks)}</span>
                    </div>
                  )
                }
              }
              return <p key={lineIdx}>{renderInline(line, onWikiLink, wikiLinks)}</p>
            })}
          </div>
        )
      })}
    </div>
  )
})
