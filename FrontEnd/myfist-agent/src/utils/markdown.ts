/**
 * 笔记正文的轻量 Markdown 渲染（零依赖）。
 *
 * 安全约定：**先转义原文、再生成标签**。凡是用户输入的内容都会先过 `escapeHtml`，
 * 之后本文件只会插入下面白名单中的标签（p / h1-h6 / ul / ol / li / blockquote / pre / code /
 * strong / em / del / a / table / thead / tbody / tr / th / td / hr / br）。
 * 因此调用方可以放心用 v-html 渲染 `renderMarkdown` 的输出，
 * 用户写的 `<script>`、`<img onerror=...>` 只会以文本形式显示。
 *
 * 支持范围刻意保持“够写复杂笔记但不追求完整 CommonMark”：
 * 标题、粗体/斜体/删除线、行内代码、围栏代码块、引用、有序/无序列表（含一级嵌套）、
 * 表格、分隔线、链接（仅 http/https/mailto），其余按纯文本处理。
 */

const ESCAPE_MAP: Record<string, string> = {
  '&': '&amp;',
  '<': '&lt;',
  '>': '&gt;',
  '"': '&quot;',
  "'": '&#39;',
}

/** 把文本里的 HTML 元字符全部转成实体；后续所有标签都由本模块生成。 */
function escapeHtml(value: string): string {
  return value.replace(/[&<>"']/g, char => ESCAPE_MAP[char] ?? char)
}

/** 行内代码的占位符：私用区字符，正常文本不会出现，避免和正文冲突。 */
const CODE_TOKEN = '\uE000'

/** 渲染行内语法。输入是**已经转义**的文本，只做标记替换，不引入任何外部内容。 */
function renderInline(source: string): string {
  if (!source) return ''

  // 1) 行内代码先抽离，里面的 * _ ~ [ ] 都按字面量处理。
  const codes: string[] = []
  let text = source.replace(/`([^`\n]+)`/g, (_match, code: string) => {
    codes.push(`<code>${escapeHtml(code.trim())}</code>`)
    return `${CODE_TOKEN}${codes.length - 1}${CODE_TOKEN}`
  })

  // 2) 整体转义：到这一步用户内容不可能再变成标签。
  text = escapeHtml(text)

  // 3) 链接：URL 已在转义阶段变成实体，不会被用来闭合属性。
  //    只认 http/https/mailto，javascript: 之类会原样留在正文里。
  text = text.replace(
    /\[([^\]\n]+)\]\(((?:https?:\/\/|mailto:)[^\s()]+)\)/g,
    (_match, label: string, url: string) =>
      `<a href="${url}" target="_blank" rel="noopener noreferrer">${label}</a>`,
  )

  // 4) 强调：粗体先于斜体，避免 ** 被当成两个 *。
  text = text
    .replace(/~~([^~\n]+)~~/g, '<del>$1</del>')
    .replace(/\*\*([^*\n]+)\*\*/g, '<strong>$1</strong>')
    .replace(/__([^_\n]+)__/g, '<strong>$1</strong>')
    .replace(/\*([^*\n]+)\*/g, '<em>$1</em>')
    .replace(/(^|[^\w])_([^_\n]+)_(?=[^\w]|$)/g, '$1<em>$2</em>')

  // 5) 段落内的换行保留为 <br>（此时行内代码已占位，不会被误伤）。
  text = text.replace(/\n/g, '<br>')

  // 6) 还原行内代码。
  return text.replace(new RegExp(`${CODE_TOKEN}(\\d+)${CODE_TOKEN}`, 'g'), (_match, index: string) => codes[Number(index)] ?? '')
}

function isBlank(line: string): boolean {
  return line.trim().length === 0
}

/** 表格分隔行：`|---|:---:|` 这类；至少两个单元格，且每个都是 --- / :-- / --: / :-: */
function isTableDivider(line: string): boolean {
  const trimmed = line.trim()
  if (!trimmed.includes('-')) return false
  if (!/^[|\-:\s]+$/.test(trimmed)) return false
  const cells = trimmed.split('|').filter(cell => cell.trim().length > 0)
  if (cells.length < 2) return false
  return cells.every(cell => /^\s*:?-{2,}:?\s*$/.test(cell))
}

/** 把表格行切成单元格（去掉首尾竖线，容忍 `\|` 转义）。 */
function splitTableRow(line: string): string[] {
  const trimmed = line.trim().replace(/^\|/, '').replace(/\|$/, '')
  return trimmed.split(/(?<!\\)\|/).map(cell => cell.replace(/\\\|/g, '|').trim())
}

interface ListItem {
  text: string
  level: number
  ordered: boolean
}

const LIST_PATTERN = /^(\s*)(?:(\d+)\s*[.)]|([-*+]))\s+(.*)$/

/** 递归渲染列表，支持按缩进嵌套（最多 4 层）。 */
function renderList(items: ListItem[], start: number, level: number): { html: string; next: number } {
  const tag = items[start]?.ordered ? 'ol' : 'ul'
  const parts: string[] = [`<${tag}>`]
  let index = start

  while (index < items.length) {
    const item = items[index]
    if (!item || item.level < level) break
    if (item.level > level) break

    index++
    let childHtml = ''
    const nextItem = items[index]
    if (nextItem && nextItem.level > level) {
      const child = renderList(items, index, nextItem.level)
      childHtml = child.html
      index = child.next
    }
    parts.push(`<li>${renderInline(item.text)}${childHtml}</li>`)
  }

  parts.push(`</${tag}>`)
  return { html: parts.join(''), next: index }
}

/** 判断这一行是否会打断普通段落（标题/列表/引用/围栏/表格/分隔线）。 */
function startsBlock(line: string, next?: string): boolean {
  if (/^\s{0,3}#{1,6}\s+/.test(line)) return true
  if (/^\s*```/.test(line)) return true
  if (/^\s{0,3}>/.test(line)) return true
  if (LIST_PATTERN.test(line)) return true
  if (/^\s{0,3}([-*_])\s*([-*_])\s*([-*_])\s*$/.test(line)) return true
  if (line.includes('|') && next !== undefined && isTableDivider(next)) return true
  return false
}

/**
 * Markdown → HTML。
 *
 * @param source 笔记正文（纯 Markdown 文本，允许为空）
 * @returns 只含白名单标签的 HTML 片段，可直接 v-html
 */
export function renderMarkdown(source: string): string {
  const normalized = (source ?? '').replace(/\r\n?/g, '\n')
  const lines = normalized.split('\n')
  const output: string[] = []
  let index = 0

  while (index < lines.length) {
    const line = lines[index] ?? ''

    if (isBlank(line)) {
      index++
      continue
    }

    // 围栏代码块
    if (/^\s*```/.test(line)) {
      const lang = line.trim().slice(3).trim()
      const buffer: string[] = []
      index++
      while (index < lines.length && !/^\s*```/.test(lines[index] ?? '')) {
        buffer.push(lines[index] ?? '')
        index++
      }
      if (index < lines.length) index++ // 吃掉结束围栏
      const langClass = /^[A-Za-z0-9_+.+#-]+$/.test(lang) ? ` class="language-${lang}"` : ''
      output.push(`<pre><code${langClass}>${escapeHtml(buffer.join('\n'))}</code></pre>`)
      continue
    }

    // 标题
    const heading = line.match(/^\s{0,3}(#{1,6})\s+(.*)$/)
    if (heading) {
      const level = (heading[1] ?? '#').length
      output.push(`<h${level}>${renderInline((heading[2] ?? '').trim())}</h${level}>`)
      index++
      continue
    }

    // 分隔线
    if (/^\s{0,3}([-*_])\s*([-*_])\s*([-*_])\s*$/.test(line)) {
      output.push('<hr>')
      index++
      continue
    }

    // 引用：连续的 > 行合并成一个 blockquote
    if (/^\s{0,3}>/.test(line)) {
      const buffer: string[] = []
      while (index < lines.length && /^\s{0,3}>/.test(lines[index] ?? '')) {
        buffer.push((lines[index] ?? '').replace(/^\s{0,3}>\s?/, ''))
        index++
      }
      output.push(`<blockquote>${renderInline(buffer.join('\n'))}</blockquote>`)
      continue
    }

    // 表格：当前行 + 下一行分隔行
    if (line.includes('|') && isTableDivider(lines[index + 1] ?? '')) {
      const header = splitTableRow(line)
      index += 2
      const rows: string[][] = []
      while (index < lines.length) {
        const current = lines[index] ?? ''
        if (isBlank(current) || !current.includes('|')) break
        rows.push(splitTableRow(current))
        index++
      }
      const headHtml = header.map(cell => `<th>${renderInline(cell)}</th>`).join('')
      const bodyHtml = rows
        .map(row => `<tr>${row.map(cell => `<td>${renderInline(cell)}</td>`).join('')}</tr>`)
        .join('')
      output.push(`<table><thead><tr>${headHtml}</tr></thead><tbody>${bodyHtml}</tbody></table>`)
      continue
    }

    // 列表
    if (LIST_PATTERN.test(line)) {
      // renderList 返回的 next 是**items 内的下标**，不是 lines 的下标。
      // 必须加上起始行号换算回 lines，否则会把 index 倒回文档开头 →
      // 外层 while 反复重吃同一段内容，预览直接死循环卡死整个渲染进程。
      const startIndex = index
      const items: ListItem[] = []
      while (index < lines.length) {
        const current = lines[index] ?? ''
        const match = current.match(LIST_PATTERN)
        if (!match) break
        const indent = (match[1] ?? '').replace(/\t/g, '  ').length
        items.push({
          text: match[4] ?? '',
          level: Math.min(3, Math.floor(indent / 2)),
          ordered: match[2] !== undefined,
        })
        index++
      }
      const list = renderList(items, 0, items[0]?.level ?? 0)
      output.push(list.html)
      // renderList 至少吃掉一项（级别等于 items[0] 的级别），所以 index 一定前进。
      index = startIndex + list.next
      continue
    }

    // 普通段落：吃到空行或下一个块级元素为止
    const buffer: string[] = []
    while (index < lines.length) {
      const current = lines[index] ?? ''
      if (isBlank(current)) break
      if (buffer.length > 0 && startsBlock(current, lines[index + 1])) break
      buffer.push(current)
      index++
    }
    output.push(`<p>${renderInline(buffer.join('\n'))}</p>`)
  }

  return output.join('\n')
}

/**
 * Markdown → 纯文本（用于列表卡片摘要、关键词匹配、字数统计）。
 *
 * <p>只剥离标记、保留文字，不追求与 `renderMarkdown` 完全同构；
 * 前端搜索用它避免用户敲的“粗体”被 `**` 干扰。</p>
 */
export function markdownToPlainText(source: string): string {
  const normalized = (source ?? '').replace(/\r\n?/g, '\n')
  let text = normalized

  text = text.replace(/```[^\n]*\n([\s\S]*?)```/g, '$1')
  // 行首缩进只用 [ \t]：\s 会跨行吃掉段落之间的空行。
  text = text.replace(/^[ \t]{0,3}#{1,6}[ \t]+/gm, '')
  text = text.replace(/^[ \t]{0,3}>[ \t]?/gm, '')
  text = text.replace(/^[ \t]*(?:\d+[ \t]*[.)]|[-*+])[ \t]+/gm, '')
  text = text.replace(/^[ \t]{0,3}([-*_])[ \t]*([-*_])[ \t]*([-*_])[ \t]*$/gm, '')
  text = text.replace(/!?\[([^\]]*)\]\(([^)]*)\)/g, '$1')
  text = text.replace(/~~([^~\n]+)~~/g, '$1')
  text = text.replace(/\*\*([^*\n]+)\*\*/g, '$1')
  text = text.replace(/__([^_\n]+)__/g, '$1')
  text = text.replace(/\*([^*\n]+)\*/g, '$1')
  text = text.replace(/(^|[^\w])_([^_\n]+)_(?=[^\w]|$)/g, '$1$2')
  text = text.replace(/`([^`]*)`/g, '$1')
  text = text.replace(/\|/g, ' ')
  text = text.replace(/^[ \t\-:|]+$/gm, '')
  text = text.replace(/\n{3,}/g, '\n\n')

  return text.trim()
}
