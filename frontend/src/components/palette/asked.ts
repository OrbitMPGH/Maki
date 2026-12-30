/** The words that ask for something, in the app's language and in English. */
export interface Vocabulary {
  /** Before a series: "read kubo 54". */
  read: readonly string[]
  /** After it, or "mark" before it: "kubo read to 54". */
  mark: readonly string[]
  rate: readonly string[]
  check: readonly string[]
  chapter: readonly string[]
  volume: readonly string[]
}

/** What the typed words ask for, besides being the name of something. */
export interface Asked {
  verb: 'read' | 'mark' | 'rate' | 'check' | null
  /** The part that names the series. Empty when none was typed. */
  name: string
  number: number | null
  volume: number | null
}

const longestFirst = (words: readonly string[]) => [...words].sort((a, b) => b.length - a.length)

/** `text` without the phrase it starts with, or null. The phrase has to end where a word does. */
function afterPhrase(text: string, phrases: readonly string[]): string | null {
  for (const phrase of longestFirst(phrases)) {
    if (text === phrase) return ''
    if (text.startsWith(`${phrase} `)) return text.slice(phrase.length).trim()
  }
  return null
}

function beforePhrase(text: string, phrases: readonly string[]): string | null {
  for (const phrase of longestFirst(phrases)) {
    if (text === phrase) return ''
    if (text.endsWith(` ${phrase}`)) return text.slice(0, -phrase.length).trim()
  }
  return null
}

const NUMBER = /(\d{1,5}(?:[.,]\d{1,3})?)$/

/** "kubo ch. 54" without its number, or null when no chapter is named. "Mob Psycho 100" ends in one as well, which is for the caller to weigh. */
function chapterOf(text: string, words: Vocabulary): Pick<Asked, 'name' | 'number' | 'volume'> | null {
  const found = NUMBER.exec(text)
  if (!found) return null
  const number = Number(found[1].replace(',', '.'))
  const before = text.slice(0, found.index)
  const bare = before.replace(/[\s.#]+$/, '')
  const named = beforePhrase(bare, words.chapter)
  // "mp100" is a name.
  if (before === bare && before !== '' && named === null) return null
  // "kubo vol 3" is a volume, and there is no chapter to go to.
  if (named === null && beforePhrase(bare, words.volume) !== null) return null
  const rest = named ?? bare
  const volume = /^(.*?)(\d{1,4})$/.exec(rest)
  const holder = volume && beforePhrase(volume[1].replace(/[\s.]+$/, ''), words.volume)
  return volume && holder != null
    ? { name: holder, number, volume: Number(volume[2]) }
    : { name: rest, number, volume: null }
}

/** Reads "kubo 54", "kubo read to 54", "rate kubo" and the like. Null for words that only name something. */
export function parseAsked(typed: string, words: Vocabulary): Asked | null {
  const text = typed.trim().toLocaleLowerCase().replace(/\s+/g, ' ')
  if (!text) return null
  for (const verb of ['rate', 'check'] as const) {
    const name = afterPhrase(text, words[verb]) ?? beforePhrase(text, words[verb])
    if (name) return { verb, name, number: null, volume: null }
  }

  const chapter = chapterOf(text, words)
  if (!chapter) {
    const name = afterPhrase(text, words.read)
    return name ? { verb: 'read', name, number: null, volume: null } : null
  }
  if (words.read.includes(chapter.name)) return { ...chapter, verb: 'read', name: '' }
  const marked = beforePhrase(chapter.name, words.mark)
  if (marked !== null) return { ...chapter, verb: 'mark', name: afterPhrase(marked, words.mark) ?? marked }
  const read = afterPhrase(chapter.name, words.read)
  if (read !== null) return { ...chapter, verb: 'read', name: read }
  const mark = afterPhrase(chapter.name, words.mark)
  if (mark !== null) return { ...chapter, verb: 'mark', name: mark }
  return { ...chapter, verb: null }
}
