export type MarkdownInline =
  | { type: 'text'; text: string }
  | { type: 'code'; text: string }
  | { type: 'strong'; children: MarkdownInline[] }
  | { type: 'em'; children: MarkdownInline[] }
  | { type: 'link'; text: string; href: string }

export type TableAlign = 'left' | 'center' | 'right' | null

export type MarkdownBlock =
  | { type: 'heading'; level: 1 | 2 | 3 | 4 | 5 | 6; inlines: MarkdownInline[] }
  | { type: 'paragraph'; inlines: MarkdownInline[] }
  | { type: 'list'; ordered: boolean; items: MarkdownInline[][] }
  | { type: 'blockquote'; blocks: MarkdownBlock[] }
  | { type: 'code'; lang: string; code: string }
  | { type: 'table'; headers: MarkdownInline[][]; alignments: TableAlign[]; rows: MarkdownInline[][][] }
  | { type: 'hr' }

const CONTROL_CHARS_RE = /[\u0000-\u001f\u007f]/
const MAX_QUOTE_DEPTH = 4
const SAFE_PROTOCOLS = new Set(['http:', 'https:', 'mailto:'])

/**
 * 协议白名单校验：仅允许 http / https / mailto，
 * 拦截控制字符、javascript:/data:/vbscript:/file:/blob: 与协议相对 //。
 */
export function sanitizeHref(raw: string): string | null {
  if (typeof raw !== 'string') return null
  if (CONTROL_CHARS_RE.test(raw)) return null
  const trimmed = raw.trim()
  if (trimmed.length === 0 || trimmed.startsWith('//')) return null
  try {
    const parsed = new URL(trimmed)
    if (!SAFE_PROTOCOLS.has(parsed.protocol)) return null
    return trimmed
  } catch {
    return null
  }
}

function isWordChar(ch: string | undefined): boolean {
  return ch !== undefined && /[A-Za-z0-9_]/.test(ch)
}

function pushText(out: MarkdownInline[], text: string): void {
  if (text.length === 0) return
  const prev = out[out.length - 1]
  if (prev && prev.type === 'text') {
    prev.text += text
  } else {
    out.push({ type: 'text', text })
  }
}

export function parseInlines(source: string, depth = 0): MarkdownInline[] {
  const out: MarkdownInline[] = []
  if (source.length === 0) return out
  if (depth > 4) {
    out.push({ type: 'text', text: source })
    return out
  }

  let i = 0
  while (i < source.length) {
    const ch = source[i]!

    // 1. Inline code span (`...` or ``...``)
    if (ch === '`') {
      let ticks = 1
      while (i + ticks < source.length && source[i + ticks] === '`') ticks += 1
      const fence = '`'.repeat(ticks)
      const closeIdx = source.indexOf(fence, i + ticks)
      if (closeIdx !== -1) {
        const inner = source.slice(i + ticks, closeIdx)
        out.push({ type: 'code', text: inner })
        i = closeIdx + ticks
        continue
      }
      pushText(out, fence)
      i += ticks
      continue
    }

    // 2. Link: [label](href)
    if (ch === '[') {
      const closeBracket = source.indexOf(']', i + 1)
      if (closeBracket !== -1 && source[closeBracket + 1] === '(') {
        const closeParen = source.indexOf(')', closeBracket + 2)
        if (closeParen !== -1) {
          const label = source.slice(i + 1, closeBracket)
          const rawTarget = source.slice(closeBracket + 2, closeParen).trim()
          const hrefPart = rawTarget.startsWith('<') && rawTarget.endsWith('>')
            ? rawTarget.slice(1, -1)
            : (rawTarget.split(/\s+/)[0] ?? '')
          const safeHref = sanitizeHref(hrefPart)
          if (safeHref !== null) {
            out.push({ type: 'link', text: label, href: safeHref })
          } else {
            pushText(out, label)
          }
          i = closeParen + 1
          continue
        }
      }
    }

    // 3. Strong emphasis (**...** or __...__)
    if ((ch === '*' && source[i + 1] === '*') || (ch === '_' && source[i + 1] === '_')) {
      const marker = ch + ch
      const prevChar = i > 0 ? source[i - 1] : undefined
      const allowUnderscoreOpen = ch === '*' || !isWordChar(prevChar)
      if (allowUnderscoreOpen) {
        const closeIdx = source.indexOf(marker, i + 2)
        if (closeIdx > i + 2) {
          const afterChar = source[closeIdx + 2]
          const allowUnderscoreClose = ch === '*' || !isWordChar(afterChar)
          if (allowUnderscoreClose) {
            const inner = source.slice(i + 2, closeIdx)
            out.push({ type: 'strong', children: parseInlines(inner, depth + 1) })
            i = closeIdx + 2
            continue
          }
        }
      }
    }

    // 4. Emphasis (*...* or _..._, guarding snake_case identifiers)
    if (ch === '*' || ch === '_') {
      const prevChar = i > 0 ? source[i - 1] : undefined
      const nextChar = source[i + 1]
      const canOpen = nextChar !== undefined && nextChar !== ' ' && (ch === '*' || !isWordChar(prevChar))
      if (canOpen) {
        let searchFrom = i + 1
        let foundClose = -1
        while (searchFrom < source.length) {
          const idx = source.indexOf(ch, searchFrom)
          if (idx === -1) break
          if (source[idx + 1] === ch) {
            searchFrom = idx + 2
            continue
          }
          const beforeClose = source[idx - 1]
          const afterClose = source[idx + 1]
          const validClose = beforeClose !== ' ' && (ch === '*' || !isWordChar(afterClose))
          if (validClose && idx > i + 1) {
            foundClose = idx
            break
          }
          searchFrom = idx + 1
        }
        if (foundClose !== -1) {
          const inner = source.slice(i + 1, foundClose)
          out.push({ type: 'em', children: parseInlines(inner, depth + 1) })
          i = foundClose + 1
          continue
        }
      }
    }

    pushText(out, ch)
    i += 1
  }

  return out
}

function matchFenceOpen(line: string): { markerChar: '`' | '~'; fenceLen: number; lang: string } | null {
  const match = /^ {0,3}(`{3,}|~{3,})([^\r\n]*)$/.exec(line)
  if (!match) return null
  const fence = match[1]!
  const info = (match[2] ?? '').trim()
  if (fence[0] === '`' && info.includes('`')) return null
  const lang = info.split(/\s+/)[0] ?? ''
  return {
    markerChar: fence[0] === '~' ? '~' : '`',
    fenceLen: fence.length,
    lang,
  }
}

function isFenceClose(line: string, markerChar: '`' | '~', minLen: number): boolean {
  const trimmed = line.trim()
  if (trimmed.length < minLen) return false
  for (let i = 0; i < trimmed.length; i += 1) {
    if (trimmed[i] !== markerChar) return false
  }
  return true
}

function parseHeading(line: string): { level: 1 | 2 | 3 | 4 | 5 | 6; text: string } | null {
  const match = /^ {0,3}(#{1,6})\s+(.+?)\s*#*\s*$/.exec(line)
  if (!match) return null
  return {
    level: match[1]!.length as 1 | 2 | 3 | 4 | 5 | 6,
    text: match[2]!,
  }
}

function isHorizontalRule(line: string): boolean {
  return /^ {0,3}([-*_])(?:\s*\1){2,}\s*$/.test(line)
}

function matchUnorderedItem(line: string): string | null {
  const match = /^ {0,3}[-*+]\s+(.*)$/.exec(line)
  return match ? match[1]! : null
}

function matchOrderedItem(line: string): string | null {
  const match = /^ {0,3}\d+\.\s+(.*)$/.exec(line)
  return match ? match[1]! : null
}

function splitTableCells(line: string): string[] {
  let trimmed = line.trim()
  if (trimmed.startsWith('|')) trimmed = trimmed.slice(1)
  if (trimmed.endsWith('|')) trimmed = trimmed.slice(0, -1)
  return trimmed.split('|').map((cell) => cell.trim())
}

function parseTableSeparator(line: string): TableAlign[] | null {
  if (!line.includes('|')) return null
  const rawCells = splitTableCells(line)
  if (rawCells.length === 0) return null
  const alignments: TableAlign[] = []
  for (const cell of rawCells) {
    if (!/^:?-{3,}:?$/.test(cell)) return null
    const left = cell.startsWith(':')
    const right = cell.endsWith(':')
    if (left && right) alignments.push('center')
    else if (left) alignments.push('left')
    else if (right) alignments.push('right')
    else alignments.push(null)
  }
  return alignments
}

function startsBlock(line: string, nextLine: string | undefined): boolean {
  if (line.trim() === '') return true
  if (matchFenceOpen(line)) return true
  if (parseHeading(line)) return true
  if (isHorizontalRule(line)) return true
  if (/^ {0,3}>\s?/.test(line)) return true
  if (matchUnorderedItem(line) !== null) return true
  if (matchOrderedItem(line) !== null) return true
  if (line.includes('|') && nextLine !== undefined && parseTableSeparator(nextLine) !== null) return true
  return false
}

export function parseMarkdown(source: string, depth = 0): MarkdownBlock[] {
  if (!source || source.trim().length === 0) return []
  const lines = source.replace(/\r\n?/g, '\n').split('\n')
  const blocks: MarkdownBlock[] = []
  let index = 0

  while (index < lines.length) {
    const line = lines[index]!
    if (line.trim() === '') {
      index += 1
      continue
    }

    // 1. Fenced code block
    const fence = matchFenceOpen(line)
    if (fence) {
      index += 1
      const codeLines: string[] = []
      while (index < lines.length && !isFenceClose(lines[index]!, fence.markerChar, fence.fenceLen)) {
        codeLines.push(lines[index]!)
        index += 1
      }
      if (index < lines.length) index += 1
      blocks.push({
        type: 'code',
        lang: fence.lang,
        code: codeLines.join('\n'),
      })
      continue
    }

    // 2. Heading
    const heading = parseHeading(line)
    if (heading) {
      blocks.push({
        type: 'heading',
        level: heading.level,
        inlines: parseInlines(heading.text),
      })
      index += 1
      continue
    }

    // 3. Horizontal rule
    if (isHorizontalRule(line)) {
      blocks.push({ type: 'hr' })
      index += 1
      continue
    }

    // 4. Table
    const nextLine = lines[index + 1]
    if (line.includes('|') && nextLine !== undefined) {
      const alignments = parseTableSeparator(nextLine)
      if (alignments !== null) {
        const headerTexts = splitTableCells(line)
        const headers = alignments.map((_, colIdx) => parseInlines(headerTexts[colIdx] ?? ''))
        index += 2
        const rows: MarkdownInline[][][] = []
        while (index < lines.length) {
          const rowLine = lines[index]!
          if (rowLine.trim() === '' || !rowLine.includes('|')) break
          const cells = splitTableCells(rowLine)
          rows.push(alignments.map((_, colIdx) => parseInlines(cells[colIdx] ?? '')))
          index += 1
        }
        blocks.push({ type: 'table', headers, alignments, rows })
        continue
      }
    }

    // 5. Blockquote (bounded depth to prevent pathological nesting)
    if (/^ {0,3}>\s?/.test(line)) {
      const quoteLines: string[] = []
      while (index < lines.length && /^ {0,3}>\s?/.test(lines[index]!)) {
        quoteLines.push(lines[index]!.replace(/^ {0,3}>\s?/, ''))
        index += 1
      }
      const innerSource = quoteLines.join('\n')
      if (depth < MAX_QUOTE_DEPTH) {
        blocks.push({
          type: 'blockquote',
          blocks: parseMarkdown(innerSource, depth + 1),
        })
      } else {
        blocks.push({
          type: 'paragraph',
          inlines: parseInlines(innerSource),
        })
      }
      continue
    }

    // 6. Unordered / Ordered list
    const firstUl = matchUnorderedItem(line)
    const firstOl = firstUl === null ? matchOrderedItem(line) : null
    if (firstUl !== null || firstOl !== null) {
      const ordered = firstOl !== null
      const items: MarkdownInline[][] = []
      while (index < lines.length) {
        const cur = lines[index]!
        const itemText = ordered ? matchOrderedItem(cur) : matchUnorderedItem(cur)
        if (itemText === null) break
        const parts = [itemText]
        index += 1
        while (index < lines.length) {
          const cont = lines[index]!
          if (cont.trim() === '') break
          if (matchUnorderedItem(cont) !== null || matchOrderedItem(cont) !== null) break
          if (startsBlock(cont, lines[index + 1])) break
          parts.push(cont.trim())
          index += 1
        }
        items.push(parseInlines(parts.join(' ')))
      }
      blocks.push({ type: 'list', ordered, items })
      continue
    }

    // 7. Paragraph
    const paraLines: string[] = [line]
    index += 1
    while (index < lines.length) {
      const cur = lines[index]!
      if (startsBlock(cur, lines[index + 1])) break
      paraLines.push(cur)
      index += 1
    }
    blocks.push({
      type: 'paragraph',
      inlines: parseInlines(paraLines.join('\n')),
    })
  }

  return blocks
}
