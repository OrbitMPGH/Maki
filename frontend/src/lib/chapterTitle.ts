import type { ChapterDto } from '../api/types'

const BARE_BRACKET_TAGS = /^(?:[[(][^()[\]]+[\])]\s*)+$/
const TAGS = /[[(]([^()[\]]+)[\])]/g

/**
 * The chapter's title as a row shows it. Mirrors `ChapterTitles.Meaningful` on the server:
 * - Manually edited chapters (`editedAt` set) pass through verbatim.
 * - Bare bracketed release-group tags ("(1r0n)", "(Digital) (1r0n)") are hidden on unedited
 *   numbered chapters, and whenever every tag is corroborated by the release or file name.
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

  if (!chapter.isOneShot && chapter.number !== undefined && chapter.number !== null) {
    return null
  }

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
  return title
}
