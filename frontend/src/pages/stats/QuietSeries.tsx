import { useState, type MouseEvent } from 'react'
import { useQueryClient } from '@tanstack/react-query'
import { Button, Collapse, Text } from '@mantine/core'
import { Plural, Trans } from '@lingui/react/macro'
import { Link, useNavigate } from 'react-router-dom'
import { api } from '../../api/client'
import type { BehaviourSeries } from '../../api/hooks'
import { readerContinueKey } from '../../api/reader'
import { formatRecentDate } from '../../format'
import { coverSrcSet } from '../../lib/coverSrcSet'
import { coverWaitStyle } from '../../lib/thumbhash'
import { fadeInImage } from '../../lib/useImageReveal'

/** Covers shown before "Show all": two rows on a wide screen. */
const FIRST = 18

function QuietCard({ item, onDrop }: { item: BehaviourSeries; onDrop?: (item: BehaviourSeries) => void }) {
  const queryClient = useQueryClient()
  const navigate = useNavigate()
  const { seriesId, title, coverUrl, lastReadAt } = item
  const date = lastReadAt ? formatRecentDate(lastReadAt) : ''

  // The chapter is looked up on the press: this list is cached for longer than a resume point holds.
  // Your own list only; the resume point is always the signed-in reader's.
  const openChapter = async (e: MouseEvent) => {
    if (!onDrop || e.button !== 0 || e.metaKey || e.ctrlKey || e.shiftKey || e.altKey) return
    e.preventDefault()
    const at = await queryClient
      .fetchQuery({
        queryKey: readerContinueKey(seriesId),
        queryFn: () => api<{ chapterId: number; page: number } | null>(`/reader/series/${seriesId}/continue`),
      })
      .catch(() => null)
    navigate(at ? `/read/${at.chapterId}` : `/series/${seriesId}`)
  }

  return (
    <li className="stats-quiet-item">
      <Link to={`/series/${seriesId}`} className="cover-card" onClick={(e) => void openChapter(e)}>
        <div className="cover-poster" data-series-cover={seriesId} style={coverWaitStyle(coverUrl)}>
          {coverUrl ? (
            <img
              {...fadeInImage}
              src={coverUrl}
              srcSet={coverSrcSet(coverUrl)}
              sizes="160px"
              alt=""
              loading="lazy"
              decoding="async"
            />
          ) : (
            <div className="cover-placeholder" aria-hidden>
              {title}
            </div>
          )}
          <div className="cover-scrim" />
          <div className="cover-meta">
            <span className="cover-title" title={title}>
              {title}
            </span>
            {date && (
              <div className="cover-row">
                <span>
                  <Trans comment="On the cover of a series nobody has read for a while: the day it was last read">
                    Since {date}
                  </Trans>
                </span>
              </div>
            )}
          </div>
        </div>
      </Link>
      {onDrop && (
        <Button
          variant="subtle"
          color="var(--ink-2)"
          size="compact-xs"
          fullWidth
          onClick={(e) => {
            // The card is about to go: keep keyboard focus in the list.
            const card = e.currentTarget.closest('li')
            const next = card?.nextElementSibling ?? card?.previousElementSibling
            next?.querySelector('button')?.focus({ preventScroll: true })
            onDrop(item)
          }}
        >
          <Trans>Mark as dropped</Trans>
        </Button>
      )}
    </li>
  )
}

/**
 * The series that have gone quiet, as covers with the day each was last read. Pressing one opens its
 * next chapter. Without `onDrop` (an admin looking at somebody else) a cover opens the series page.
 */
export function QuietSeries({
  items,
  onDrop,
}: {
  items: BehaviourSeries[]
  onDrop?: (item: BehaviourSeries) => void
}) {
  const [open, setOpen] = useState(false)
  if (items.length === 0) return null
  const rest = items.slice(FIRST)
  const total = items.length
  const card = (item: BehaviourSeries) => <QuietCard key={item.seriesId} item={item} onDrop={onDrop} />
  return (
    <div>
      <Text component="h4" size="sm" fw={600} c="var(--ink-2)" mt="lg" mb="xs">
        <Trans>Gone quiet</Trans>
      </Text>
      <ul className="stats-quiet">{items.slice(0, FIRST).map(card)}</ul>
      {rest.length > 0 && (
        <>
          <Collapse expanded={open}>
            <ul className="stats-quiet stats-quiet-rest">{rest.map(card)}</ul>
          </Collapse>
          {!open && (
            <Button variant="subtle" size="compact-sm" mt="sm" onClick={() => setOpen(true)}>
              <Plural value={total} one="Show all #" other="Show all #" />
            </Button>
          )}
        </>
      )}
    </div>
  )
}
