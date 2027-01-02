import '../../styles/reader'
import { useEffect, useState } from 'react'
import { Plural, Trans } from '@lingui/react/macro'
import { IconLoader2 } from '../../lib/icons'

/** Fade in, hold, fade out. Kept in step with `--dur-banner` in theme.css. */
const SHOW_MS = 2400
/** A chapter that opens sooner than this never says it is loading. */
const OPENING_AFTER_MS = 200

/**
 * The "you are now in a different chapter" cue. A chapter's credit pages and the next chapter's
 * opening pages are often the same art, so a page turn across the boundary can look like nothing
 * happened at all; the only other evidence is the page counter resetting, which is easy to miss.
 *
 * While the chapter is still loading (`opening`) the same card says so, and turns into the cue once its
 * first page is up. The page being left dims under it, and clears again with the turn.
 *
 * Remounted by `key={chapterId}` at the call site so re-entering a chapter restarts the animation
 * rather than leaving a finished one on screen.
 */
export default function ChapterBanner({
  seriesTitle,
  label,
  pageCount = 0,
  coverUrl,
  opening = false,
  overPage = false,
  quiet = false,
}: {
  seriesTitle: string
  label: string
  /** Not known, or shown, while it is opening. */
  pageCount?: number
  coverUrl?: string | null
  opening?: boolean
  /** The page being left is still on screen under it, and dims. */
  overPage?: boolean
  /** Says that a chapter is loading and nothing once it is there. */
  quiet?: boolean
}) {
  const [late, setLate] = useState(false)
  const [done, setDone] = useState(false)
  const [coverFailed, setCoverFailed] = useState(false)

  useEffect(() => {
    const timer = opening ? setTimeout(() => setLate(true), OPENING_AFTER_MS) : setTimeout(() => setDone(true), SHOW_MS)
    return () => clearTimeout(timer)
  }, [opening])

  if (done) return null

  const cover = coverUrl && !coverFailed
  // There before it is needed and a moment longer, so that it comes and goes by itself.
  const veil = (opening ? overPage : late) && (
    <div className="reader-opening-veil" data-on={(opening && late) || undefined} aria-hidden />
  )
  if (opening ? !late : quiet) return veil || null
  return (
    <>
      {veil}
      <div className="reader-card reader-chapter-banner" data-opening={opening || undefined} role="status" aria-live="polite">
        {(cover || opening) && (
          <span className="reader-banner-lead" data-bare={!cover || undefined}>
            {cover && <img className="reader-card-cover" src={coverUrl} alt="" onError={() => setCoverFailed(true)} />}
            {opening && <IconLoader2 className="reader-banner-spinner" aria-hidden />}
          </span>
        )}
        <div className="reader-card-text">
          <span className="reader-card-eyebrow">{seriesTitle}</span>
          <span className="reader-card-title" data-wrap>
            {label}
          </span>
          <span className="reader-card-meta">
            {opening ? <Trans>Loading…</Trans> : <Plural value={pageCount} one="# page" other="# pages" />}
          </span>
        </div>
      </div>
    </>
  )
}
