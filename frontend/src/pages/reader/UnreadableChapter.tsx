import { useEffect, useState } from 'react'
import { useParams } from 'react-router-dom'
import { useLingui } from '@lingui/react/macro'
import { ApiError } from '../../api/client'
import type { UnreadableChapterInfo } from '../../api/reader'
import { EmptyState } from '../../components/ui/EmptyState'
import { serverChapterLabel } from '../../format'
import { dropUnreadable, getSitting, inSitting, nextInSitting, type SittingStop } from '../../lib/sitting'
import { useOpenable } from '../../pwa/useOpenable'

/** What the server said about a chapter it could not open, or null when it named none (an unknown id). */
export function infoOf(error: unknown): UnreadableChapterInfo | null {
  const body = error instanceof ApiError ? (error.payload as Partial<UnreadableChapterInfo> | null) : null
  return body?.seriesId != null && body.label ? (body as UnreadableChapterInfo) : null
}

/** Where a sitting goes on after this chapter. The chapter leaves it, or "Go on" would open it again and again. */
function useSittingPast(chapterId: number): SittingStop | null {
  const usable = useOpenable()
  const find = () => {
    const state = getSitting()
    const own = state.sitting?.series.find((s) => s.chapters.some((c) => c.id === chapterId))
    if (!own || !inSitting(state.sitting, chapterId)) return null
    return nextInSitting({ ...state, passed: [...state.passed, own.id] }, chapterId, usable)
  }
  // Found once for each chapter, before it leaves.
  const [past, setPast] = useState(() => ({ chapterId, stop: find() }))
  if (!Object.is(past.chapterId, chapterId)) setPast({ chapterId, stop: find() })
  useEffect(() => dropUnreadable(chapterId), [chapterId])
  return past.stop
}

/** The reader without a chapter to show: names it, says why, and offers the series and the next one on disk. */
export function UnreadableChapter({ error }: { error: unknown }) {
  const { t } = useLingui()
  const info = infoOf(error)
  const sitting = useSittingPast(Number(useParams().chapterId))
  const goOn = sitting && { label: t`Go on with the next series`, to: `/read/${sitting.chapter.id}` }
  if (!info) {
    return (
      <EmptyState
        art="missing"
        headingOrder={1}
        title={t`This chapter has no readable file`}
        actionLabel={goOn?.label ?? t`Back to library`}
        actionTo={goOn?.to ?? '/library'}
      />
    )
  }
  const chapterLabel = serverChapterLabel(info.label)
  const nextChapterLabel = info.nextChapterLabel ? serverChapterLabel(info.nextChapterLabel) : ''
  const back = { label: t`Back to series`, to: `/series/${info.seriesId}` }
  const next = info.nextChapterId != null ? { label: t`Read ${nextChapterLabel}`, to: `/read/${info.nextChapterId}` } : undefined
  const [first, second] = goOn ? [goOn, back] : [back, next]
  return (
    <EmptyState
      art="missing"
      cover={info.seriesCoverUrl}
      headingOrder={1}
      title={info.hasFile ? t`${chapterLabel} can't be opened` : t`${chapterLabel} has no file here`}
      description={
        info.hasFile ? t`Its file is missing from the disk or damaged.` : t`It is listed, but not on disk.`
      }
      actionLabel={first.label}
      actionTo={first.to}
      secondaryActionLabel={second?.label}
      secondaryActionTo={second?.to}
    />
  )
}
