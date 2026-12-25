/** `text` cut around the part a rename changes; `change` is empty when nothing does. */
export interface RenamePart {
  head: string
  change: string
  tail: string
}

const BREAK = /[ /]/
/** A space, a folder, or the dot of the extension; the dot of "Ch.10.5" is inside the word. */
const endsWord = (b: string[], i: number) => BREAK.test(b[i]) || (b[i] === '.' && !/\d/.test(b[i + 1] ?? ''))

/** Splits `to` around the part that differs from `from`, by common prefix and suffix. */
function changedPart(from: string, to: string): RenamePart {
  const a = Array.from(from)
  const b = Array.from(to)
  let start = 0
  while (start < a.length && start < b.length && a[start] === b[start]) start++
  let end = 0
  while (end < a.length - start && end < b.length - start && a[a.length - 1 - end] === b[b.length - 1 - end]) end++
  if (start + end < Math.max(a.length, b.length)) {
    // Half a word marked reads as a slip, so a change that starts or ends inside one takes all of it.
    // One that only took characters out is empty until then, and would mark nothing at all.
    const stop = b.length - end
    if (start === stop || !BREAK.test(b[start])) while (start > 0 && !BREAK.test(b[start - 1])) start--
    if (start === stop || !BREAK.test(b[stop - 1])) while (end > 0 && !endsWord(b, b.length - end)) end--
  }
  return {
    head: b.slice(0, start).join(''),
    change: b.slice(start, b.length - end).join(''),
    tail: b.slice(b.length - end).join(''),
  }
}

/**
 * What a rename changes in a `/` path, folder by folder, so a new folder name and a new file name
 * are marked apart instead of everything between them. A path that gains or loses a folder has no
 * folders to pair up and is compared whole.
 */
export function renameDiff(from: string, to: string): RenamePart[] {
  const a = from.split('/')
  const b = to.split('/')
  if (a.length !== b.length) return [changedPart(from, to)]
  return b.map((segment, i) => {
    const part = changedPart(a[i], segment)
    return i < b.length - 1 ? { ...part, tail: `${part.tail}/` } : part
  })
}
