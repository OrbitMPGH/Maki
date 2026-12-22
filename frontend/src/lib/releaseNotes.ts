/** A video GitHub stored for a release body: pasted as a bare URL on its own line, rendered as a player. */
const VIDEO_LINE = /^https:\/\/github\.com\/user-attachments\/assets\/[\w-]+$/

export type ListItem = { depth: number; text: string }
export type ListNode = { text: string; children: ListNode[] }

export type Block =
  | { kind: 'heading'; level: number; text: string }
  | { kind: 'list'; items: ListItem[] }
  | { kind: 'video'; src: string }
  | { kind: 'image'; src: string; alt: string }
  | { kind: 'paragraph'; text: string }

/**
 * GitHub release bodies are markdown and the project ships no renderer, so this reads the shapes
 * Maki's release notes use (headings, nested bullets, a video line, images, bold, code, links) and
 * shows anything else as written, except HTML comments. Always React nodes, never HTML; only https URLs become links or media.
 */
export function parseReleaseNotes(notes: string): Block[] {
  const blocks: Block[] = []
  let list: Extract<Block, { kind: 'list' }> | null = null
  let paragraph: string[] = []
  const flush = () => {
    if (paragraph.length) blocks.push({ kind: 'paragraph', text: paragraph.join(' ') })
    paragraph = []
    list = null
  }

  const text = withoutComments(notes.replace(/\r\n?/g, '\n'))
  for (const raw of text.split('\n')) {
    const line = raw.trimEnd()
    const trimmed = line.trim()
    if (!trimmed) {
      flush()
      continue
    }
    const heading = /^(#{1,6})\s+(.*)$/.exec(trimmed)
    if (heading) {
      flush()
      blocks.push({ kind: 'heading', level: heading[1].length, text: heading[2] })
      continue
    }
    const bullet = /^(\s*)[-*]\s+(.*)$/.exec(line)
    if (bullet) {
      if (paragraph.length) flush()
      if (!list) {
        list = { kind: 'list', items: [] }
        blocks.push(list)
      }
      list.items.push({ depth: Math.floor(bullet[1].replace(/\t/g, '  ').length / 2), text: bullet[2] })
      continue
    }
    if (list && /^\s+\S/.test(line)) {
      // A wrapped bullet continues the previous item.
      const last = list.items[list.items.length - 1]
      last.text += ` ${trimmed}`
      continue
    }
    if (VIDEO_LINE.test(trimmed)) {
      flush()
      blocks.push({ kind: 'video', src: trimmed })
      continue
    }
    const image = /^!\[([^\]]*)\]\((https:\/\/[^)\s]+)\)$/.exec(trimmed)
    if (image) {
      flush()
      blocks.push({ kind: 'image', alt: image[1], src: image[2] })
      continue
    }
    list = null
    paragraph.push(trimmed)
  }
  flush()
  return blocks
}

/** HTML comments are hidden on GitHub, so they are dropped rather than shown as text; an unclosed one runs to the end. */
function withoutComments(notes: string): string {
  let out = ''
  let from = 0
  for (;;) {
    const open = notes.indexOf('<!--', from)
    if (open < 0) return out + notes.slice(from)
    out += notes.slice(from, open)
    const close = notes.indexOf('-->', open + 4)
    if (close < 0) return out
    from = close + 3
  }
}

/** Turns a list's flat items into a tree: each run of deeper items nests under the item before it. */
export function nestListItems(items: ListItem[]): ListNode[] {
  const root: ListNode[] = []
  const stack: { depth: number; children: ListNode[] }[] = [{ depth: -1, children: root }]
  for (const item of items) {
    while (stack.length > 1 && stack[stack.length - 1].depth >= item.depth) stack.pop()
    const node: ListNode = { text: item.text, children: [] }
    stack[stack.length - 1].children.push(node)
    stack.push({ depth: item.depth, children: node.children })
  }
  return root
}
