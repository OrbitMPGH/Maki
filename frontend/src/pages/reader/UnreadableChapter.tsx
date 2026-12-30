import { useLingui } from '@lingui/react/macro'
import { ApiError } from '../../api/client'
import type { UnreadableChapterInfo } from '../../api/reader'
import { EmptyState } from '../../components/ui/EmptyState'
import { serverChapterLabel } from '../../format'

/** What the server said about a chapter it could not open, or null when it named none (an unknown id). */
export function infoOf(error: unknown): UnreadableChapterInfo | null {
  const body = error instanceof ApiError ? (error.payload as Partial<UnreadableChapterInfo> | null) : null
  return body?.seriesId != null && body.label ? (body as UnreadableChapterInfo) : null
}

/** The reader without a chapter to show: names it, says why, and offers the series and the next one on disk. */
export function UnreadableChapter({ error }: { error: unknown }) {
  const { t } = useLingui()
  const info = infoOf(error)
  if (!info) {
    return (
      <EmptyState
        art="missing"
        headingOrder={1}
        title={t`This chapter has no readable file`}
        actionLabel={t`Back to library`}
        actionTo="/library"
      />
    )
  }
  const chapterLabel = serverChapterLabel(info.label)
  const nextChapterLabel = info.nextChapterLabel ? serverChapterLabel(info.nextChapterLabel) : ''
  return (
    <EmptyState
      art="missing"
      cover={info.seriesCoverUrl}
      headingOrder={1}
      title={info.hasFile ? t`${chapterLabel} can't be opened` : t`${chapterLabel} has no file here`}
      description={
        info.hasFile ? t`Its file is missing from the disk or damaged.` : t`It is listed, but not on disk.`
      }
      actionLabel={t`Back to series`}
      actionTo={`/series/${info.seriesId}`}
      secondaryActionLabel={info.nextChapterId != null ? t`Read ${nextChapterLabel}` : undefined}
      secondaryActionTo={`/read/${info.nextChapterId}`}
    />
  )
}
