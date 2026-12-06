import fs from 'node:fs'
import path from 'node:path'
import { fileURLToPath } from 'node:url'
import { describe, expect, it, vi } from 'vitest'
import { mount } from '@vue/test-utils'
import SafeMarkdown from '../../src/shared/markdown/SafeMarkdown.vue'
import { parseMarkdown, sanitizeHref } from '../../src/shared/markdown/parse-markdown'

const HERE = path.dirname(fileURLToPath(import.meta.url))
const MARKDOWN_DIR = path.resolve(HERE, '../../src/shared/markdown')

describe('SafeMarkdown parser and zero v-html renderer', () => {
  it('contains zero v-html directives across src/shared/markdown', () => {
    const files = fs.readdirSync(MARKDOWN_DIR)
    expect(files.some((f) => f.endsWith('.vue'))).toBe(true)
    for (const file of files) {
      const content = fs.readFileSync(path.join(MARKDOWN_DIR, file), 'utf8')
      expect(content, file).not.toMatch(/v-html/i)
    }
  })

  it('sanitizes dangerous href protocols and only allows http/https/mailto', () => {
    expect(sanitizeHref('https://example.com/docs')).toBe('https://example.com/docs')
    expect(sanitizeHref('http://localhost:8080/health')).toBe('http://localhost:8080/health')
    expect(sanitizeHref('mailto:owner@example.com')).toBe('mailto:owner@example.com')

    expect(sanitizeHref('javascript:alert(1)')).toBeNull()
    expect(sanitizeHref('JAVASCRIPT:alert(1)')).toBeNull()
    expect(sanitizeHref('java\nscript:alert(1)')).toBeNull()
    expect(sanitizeHref('data:text/html,<script>alert(1)</script>')).toBeNull()
    expect(sanitizeHref('vbscript:msgbox(1)')).toBeNull()
    expect(sanitizeHref('file:///etc/passwd')).toBeNull()
    expect(sanitizeHref('//evil.example.com/path')).toBeNull()
  })

  it('parses headings, lists, quotes, tables, fenced code, and preserves snake_case identifiers', () => {
    const src = [
      '# 标题一',
      '',
      '访问 `workspace_owner` 与 **hmac_sha256** 以及正常 *斜体*。',
      '',
      '- 项目 A',
      '- 项目 B',
      '',
      '> 第一层引用',
      '> - 引用内列表',
      '',
      '| 字段 | 值 |',
      '| :--- | ---: |',
      '| epoch | 3 |',
      '',
      '```ts',
      'const ready = true',
      '```',
      '',
      '---',
    ].join('\n')

    const blocks = parseMarkdown(src)
    expect(blocks.map((b) => b.type)).toEqual([
      'heading',
      'paragraph',
      'list',
      'blockquote',
      'table',
      'code',
      'hr',
    ])

    const para = blocks[1]!
    expect(para.type).toBe('paragraph')
    if (para.type === 'paragraph') {
      // hmac_sha256 must not split on underscore as emphasis
      const strong = para.inlines.find((n) => n.type === 'strong')
      expect(strong).toEqual({
        type: 'strong',
        children: [{ type: 'text', text: 'hmac_sha256' }],
      })
    }
  })

  it('renders safely without XSS injection and copies fenced code blocks', async () => {
    const writeText = vi.fn(async () => {})
    Object.defineProperty(globalThis.navigator, 'clipboard', {
      configurable: true,
      value: { writeText },
    })

    const wrapper = mount(SafeMarkdown, {
      props: {
        text: [
          '## 诊断说明',
          '',
          '<script>window.__xss = true</script>',
          '',
          '[危险链接](javascript:alert(1)) 与 [安全链接](https://example.com)',
          '',
          '```bash',
          'npm run typecheck',
          '```',
        ].join('\n'),
      },
    })

    expect(wrapper.find('script').exists()).toBe(false)
    expect(wrapper.text()).toContain('<script>window.__xss = true</script>')

    const links = wrapper.findAll('a')
    expect(links).toHaveLength(1)
    expect(links[0]!.attributes('href')).toBe('https://example.com')
    expect(links[0]!.attributes('rel')).toBe('noopener noreferrer')
    expect(wrapper.text()).toContain('危险链接')

    expect(wrapper.get('.safe-md-lang').text()).toBe('bash')
    await wrapper.get('.safe-md-copy').trigger('click')
    expect(writeText).toHaveBeenCalledWith('npm run typecheck')
    expect(wrapper.get('.safe-md-copy').text()).toBe('已复制')
  })
})
