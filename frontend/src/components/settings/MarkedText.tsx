import { markSplit } from '../../lib/settingsFind'

/** A name with the letters typed in Find marked, as the command palette marks them. */
export function MarkedText({ text, query }: { text: string; query?: string }) {
  if (!query) return text
  return markSplit(text, query).map((part, i) => (i % 2 === 1 ? <mark key={i}>{part}</mark> : part))
}
