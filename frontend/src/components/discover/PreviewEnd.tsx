import '../../styles/preview-end.css'
import { useEffect, useRef, useState, type KeyboardEvent, type MouseEvent, type RefObject } from 'react'
import { Button } from '@mantine/core'
import { Trans } from '@lingui/react/macro'
import { useNavigate } from 'react-router-dom'
import type { ShortlistSource } from '../../api/shortlist'
import { reduceMotion } from '../../lib/a11yPrefs'
import { IconArrowLeft, IconArrowRight, IconBookmark, IconBookmarkFilled, IconCheck, IconPlus, IconThumbDown } from '../../lib/icons'
import { rememberCoverFlight } from '../../lib/pageTransition'
import { useNotForMe } from './feedbackActions'
import { useShortlistToggle } from './shortlistActions'
import type { AddToLibrary } from './useAddToLibrary'

/** Presses this soon after the page came up, or after another such press, still turn pages. */
const SETTLE_MS = 400
/** How long "Added" and "Shortlisted" stand before the next thing happens, as on the window's own add. */
const SAID_MS = 650

/** The questions on the page after a preview's last page: keep it, save it for later, or never again. */
export function PreviewEnd({
  providerId,
  title,
  coverUrl,
  coverRef,
  add: flow,
  shortlistSource,
  onLeave,
  onBackToSeries,
  onStay,
}: {
  providerId: string
  title: string
  coverUrl: string | null
  /** The cover on this page, which flies to the series page. */
  coverRef: RefObject<HTMLImageElement | null>
  add: AddToLibrary
  /** What a save here counts as. Null leaves the button out, for a title opened from the shortlist. */
  shortlistSource: ShortlistSource | null
  /** Closes the preview and the window under it. */
  onLeave: () => void
  onBackToSeries: () => void
  onStay: () => void
}) {
  const navigate = useNavigate()
  const notForMe = useNotForMe()
  const { saved, usable, toggle } = useShortlistToggle(providerId, title, shortlistSource ?? undefined, coverUrl)
  const { addedSeriesId, seriesId } = flow

  const [confirming, setConfirming] = useState(false)
  const [seenAddedId, setSeenAddedId] = useState(addedSeriesId)
  if (seenAddedId !== addedSeriesId) {
    setSeenAddedId(addedSeriesId)
    setConfirming(addedSeriesId != null && !reduceMotion())
  }
  useEffect(() => {
    if (!confirming) return
    const timer = window.setTimeout(() => setConfirming(false), SAID_MS)
    return () => window.clearTimeout(timer)
  }, [confirming])

  // The save is said in the button first, then this page and the window close.
  const [leaving, setLeaving] = useState(false)
  const leave = useRef(onLeave)
  useEffect(() => {
    leave.current = onLeave
  })
  useEffect(() => {
    if (!leaving) return
    const timer = window.setTimeout(() => leave.current(), SAID_MS)
    return () => window.clearTimeout(timer)
  }, [leaving])

  const main = useRef<HTMLButtonElement>(null)
  const here = useRef(false)
  const lastTurn = useRef(0)
  useEffect(() => {
    here.current = true
    lastTurn.current = performance.now()
    main.current?.focus({ preventScroll: true })
    return () => {
      here.current = false
    }
  }, [])
  // A button that is working can't hold the focus, so it gets it back once it is done.
  const { adding } = flow
  useEffect(() => {
    if (!adding && here.current && document.activeElement === document.body) main.current?.focus({ preventScroll: true })
  }, [adding])
  const tooSoon = () => {
    const now = performance.now()
    const soon = now - lastTurn.current < SETTLE_MS
    if (soon) lastTurn.current = now
    return soon
  }

  // A key that is still down from turning pages repeats into the button that has the focus now.
  const swallowed = useRef(false)
  const onKeyDown = (e: KeyboardEvent) => {
    if ((e.key !== ' ' && e.key !== 'Enter') || !(e.target instanceof Element) || !e.target.closest('button')) return
    swallowed.current = e.repeat || tooSoon()
    if (swallowed.current) e.preventDefault()
    // Space is a page key too, and the reader would keep it from pressing the button.
    else e.stopPropagation()
  }
  const onKeyUp = (e: KeyboardEvent) => {
    if (e.key === ' ' && swallowed.current) e.preventDefault()
  }
  const onClickCapture = (e: MouseEvent) => {
    if (!tooSoon()) return
    e.preventDefault()
    e.stopPropagation()
  }

  const goToSeries = () => {
    if (seriesId == null) return
    rememberCoverFlight(seriesId, coverRef.current)
    onLeave()
    navigate(`/series/${seriesId}`)
  }
  const add = async () => {
    if (flow.adding || confirming) return
    const outcome = await flow.add()
    // No folder, an archived copy or an error: the window has the words and the choices for each.
    if (outcome !== 'added' && here.current) onBackToSeries()
  }
  const inLibrary = seriesId != null

  return (
    <div className="reader-end-next preview-end" onKeyDown={onKeyDown} onKeyUp={onKeyUp} onClickCapture={onClickCapture}>
      <h2 className="reader-end-next-label preview-end-question">
        {inLibrary ? <Trans>In your library</Trans> : <Trans>Want the rest?</Trans>}
      </h2>
      <div className="preview-end-actions">
        {inLibrary && !confirming ? (
          <Button ref={main} className="preview-end-main" size="md" rightSection={<IconArrowRight size={16} />} onClick={goToSeries}>
            <Trans>Go to series</Trans>
          </Button>
        ) : flow.canAdd ? (
          <Button
            ref={main}
            className="preview-end-main"
            size="md"
            color={confirming ? 'var(--ok)' : undefined}
            c={confirming ? 'var(--ok-on)' : undefined}
            leftSection={confirming ? <IconCheck size={16} /> : <IconPlus size={16} />}
            loading={flow.adding}
            onClick={() => void add()}
          >
            {confirming ? <Trans>Added</Trans> : <Trans>Add to library</Trans>}
          </Button>
        ) : (
          <Button ref={main} className="preview-end-main" size="md" leftSection={<IconPlus size={16} />} onClick={onBackToSeries}>
            <Trans>Request</Trans>
          </Button>
        )}
        {/* Their place stays once the title is in the library, so the buttons under them do too. */}
        {shortlistSource && usable && (
          <Button
            className="preview-end-other"
            size="md"
            variant="default"
            aria-pressed={saved}
            inert={inLibrary}
            leftSection={
              <span key={String(leaving)} className="shortlist-icon" data-pop={(leaving && !reduceMotion()) || undefined}>
                {saved ? <IconBookmarkFilled size={16} /> : <IconBookmark size={16} />}
              </span>
            }
            onClick={() => {
              if (leaving) return
              void toggle().then((done) => done && setLeaving(true))
            }}
          >
            {saved ? <Trans>Shortlisted</Trans> : <Trans>Shortlist</Trans>}
          </Button>
        )}
        {usable && (
          <Button
            className="preview-end-other"
            size="md"
            variant="default"
            inert={inLibrary}
            leftSection={<IconThumbDown size={16} />}
            onClick={() => {
              notForMe({ id: Number(providerId), title, cover: coverUrl })
              onLeave()
            }}
          >
            <Trans>Not for me</Trans>
          </Button>
        )}
      </div>
      <div className="preview-end-quiet">
        <Button
          size="sm"
          variant="subtle"
          color="var(--neutral)"
          className="reader-end-quiet"
          leftSection={<IconArrowLeft size={16} />}
          onClick={onBackToSeries}
        >
          <Trans>Back to the series</Trans>
        </Button>
        <Button size="sm" variant="subtle" color="var(--neutral)" className="reader-end-quiet" onClick={onStay}>
          <Trans>Stay here</Trans>
        </Button>
      </div>
    </div>
  )
}
