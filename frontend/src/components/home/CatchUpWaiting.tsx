import { Button, Skeleton } from '@mantine/core'
import { Trans, useLingui } from '@lingui/react/macro'
import type { HomeCatchUp } from '../../api/hooks'
import { IconBook } from '../../lib/icons'
import { lengthText, minutesOf } from '../../lib/sittingText'
import { SeriesLine } from '../ui/SeriesLine'

/** More rows than the list shows at once, on a phone too, where it takes the height of the screen. */
const MOST_ROWS = 12

/**
 * The panel of "Catch up" as it will be, while its code or its list is on the way, so it opens at the
 * height it keeps. The choices are the widths of their own words, or they would break into other rows.
 */
export function CatchUpWaiting({ view, rows, catchUp, foot }: {
  view: 'left' | 'list'
  rows: number
  catchUp: HomeCatchUp | null | undefined
  foot: string
}) {
  const { t } = useLingui()
  const newLength = catchUp?.newSeconds == null ? null : lengthText(minutesOf(catchUp.newSeconds))
  const choices = [15, 30].map((a) => t`${a} min`).concat(t`1 hour`)
  if (catchUp && catchUp.newChapters > 0) choices.push(newLength === null ? t`Everything new` : t`Everything new, ${newLength}`)
  return (
    <>
      {view === 'list' && (
        <div className="catch-up-amounts" aria-hidden>
          {choices.map((name) => (
            <Skeleton key={name} w="auto" radius="var(--radius-control)">
              <span className="home-pill">{name}</span>
            </Skeleton>
          ))}
        </div>
      )}
      <div className="catch-up-list" aria-hidden>
        {Array.from({ length: Math.min(MOST_ROWS, Math.max(1, rows)) }, (_, i) => (
          <SeriesLine
            key={i}
            className="catch-up-row"
            link={false}
            visual={<Skeleton w={32} h={48} radius="var(--radius-control)" style={{ flex: 'none' }} />}
            title={<Skeleton component="span" display="block" h={12} w={`${62 - (i % 3) * 12}%`} mt={6} />}
            meta={[<Skeleton key="meta" component="span" display="block" h={10} w={88} mt={6} />]}
          />
        ))}
      </div>
      <div className={foot} aria-busy>
        <Button fullWidth disabled leftSection={<IconBook size={16} />}>
          {view === 'left' ? <Trans>Go on</Trans> : <Trans>Start</Trans>}
        </Button>
        {view === 'left' && (
          <Button variant="subtle" color="var(--neutral)" size="xs" disabled>
            <Trans>Make a new list</Trans>
          </Button>
        )}
      </div>
    </>
  )
}
