import { useState } from 'react'
import { Button, Collapse, Text } from '@mantine/core'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import type { BehaviourSeries } from '../../api/hooks'
import { formatRecentDate } from '../../format'
import { IconBook } from '../../lib/icons'
import { StatsCover } from './StatsCover'
import { isPlainPress, useOpenNextChapter } from './useOpenNextChapter'

/** Covers shown before "Show all": two rows on a wide screen. */
const FIRST = 18

function QuietCard({ item, onDrop }: { item: BehaviourSeries; onDrop?: (item: BehaviourSeries) => void }) {
  const { t } = useLingui()
  const { openNext, waiting } = useOpenNextChapter()
  const { seriesId, title, coverUrl, lastReadAt } = item
  const date = lastReadAt ? formatRecentDate(lastReadAt) : ''

  return (
    <li className="stats-quiet-item">
      <StatsCover
        seriesId={seriesId}
        title={title}
        coverUrl={coverUrl}
        waiting={waiting !== null}
        to={`/series/${seriesId}`}
        onClick={(e) => {
          // Your own list only.
          if (!onDrop || !isPlainPress(e)) return
          e.preventDefault()
          void openNext(seriesId)
        }}
        small={
          date && (
            <Trans comment="On the cover of a series nobody has read for a while: the day it was last read">
              Since {date}
            </Trans>
          )
        }
      />
      {onDrop && (
        <Button
          variant="default"
          size="compact-sm"
          fullWidth
          mt={4}
          leftSection={<IconBook size={16} />}
          loading={waiting !== null}
          aria-label={t`Resume ${title}`}
          onClick={() => void openNext(seriesId)}
        >
          <Trans>Resume</Trans>
        </Button>
      )}
      {onDrop && (
        <Button
          variant="subtle"
          color="var(--ink-3)"
          size="compact-xs"
          fullWidth
          data-drop
          onClick={(e) => {
            // The card is about to go: keep keyboard focus in the list.
            const card = e.currentTarget.closest('li')
            const next = card?.nextElementSibling ?? card?.previousElementSibling
            next?.querySelector<HTMLElement>('[data-drop]')?.focus({ preventScroll: true })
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
