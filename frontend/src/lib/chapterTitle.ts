import type { ChapterDto } from '../api/types'

const BARE_BRACKET_TAGS = /^(?:[[(][^()[\]]+[\])]\s*)+$/
const TAGS = /[[(]([^()[\]]+)[\])]/g
const EDITORIAL_BRACKET_TITLE =
  /^(?:interlude|prologue|epilogue|extras?|omake|bonus(?:\s+chapter)?|special(?:\s+chapter)?|side[- ]?story|gaiden|afterword|preview|pilot|intermission|one[- ]?shot|short|notes?|announcement|notice|hiatus|break|(?:the\s+)?end|final(?:e)?|(?:part|pt\.?|act|chapter|ch\.?|volume|vol\.?)\s*\d+(?:\.\d+)?)$/i

/**
 * The chapter's title as a row shows it. Mirrors `ChapterTitles.Meaningful` on the server:
 * - Manually edited chapters (`editedAt` set) pass through verbatim.
 * - Bare bracketed release-group tags ("(1r0n)", "(Digital) (1r0n)") are hidden on unedited
 *   numbered chapters (excluding editorial labels like "(Interlude)" or "[Extra]"), and whenever
 *   every tag is corroborated by the release or file name.
 */
export function displayChapterTitle(
  chapter: Pick<ChapterDto, 'title' | 'fileReleaseName' | 'filePath'> &
    Partial<Pick<ChapterDto, 'number' | 'isOneShot' | 'editedAt'>>,
): string | null {
  const title = chapter.title?.trim()
  if (!title) return null
  if (chapter.editedAt) return title
  if (!BARE_BRACKET_TAGS.test(title)) return title

  const titleTags = [...title.matchAll(TAGS)].map((m) => m[1].trim().toLocaleLowerCase()).filter(Boolean)
  if (titleTags.length === 0) return title

  const fileName = chapter.filePath?.split(/[\\/]/).pop()
  const known = new Set<string>()
  for (const name of [chapter.fileReleaseName, fileName]) {
    if (!name) continue
    for (const m of name.matchAll(TAGS)) {
      const tag = m[1].trim().toLocaleLowerCase()
      if (tag) known.add(tag)
    }
  }
  if (known.size > 0 && titleTags.every((tag) => known.has(tag))) {
    return null
  }

  if (
    !chapter.isOneShot &&
    chapter.number !== undefined &&
    chapter.number !== null &&
    !(titleTags.length === 1 && EDITORIAL_BRACKET_TITLE.test(titleTags[0]))
  ) {
    return null
  }

  return title
}

const ONLY_A_NUMBER = /^(?:chapter|chap|ch|episode|ep|cap[ií]tulo|cap|chapitre|kapitel|глава|第)?[\s.#:]*0*(\d+(?:\.\d+)?)\s*(?:話|话|화|章)?[\s.:]*$/i

/** Whether a title says nothing but the chapter's own number ("Chapter 54"), for a place that shows the number beside it. */
export function repeatsNumber(title: string, number: number | null): boolean {
  const said = ONLY_A_NUMBER.exec(title.trim())?.[1]
  return said !== undefined && number !== null && Number(said) === number
}
