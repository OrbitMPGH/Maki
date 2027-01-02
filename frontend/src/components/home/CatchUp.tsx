import { Suspense, useEffect, useState } from 'react'
import { Button, Popover } from '@mantine/core'
import { plural } from '@lingui/core/macro'
import { useLingui } from '@lingui/react/macro'
import { askCatchUpLeft } from '../../api/home'
import type { HomeCatchUp } from '../../api/hooks'
import { useAuth } from '../../auth/AuthProvider'
import { IconClock } from '../../lib/icons'
import { useConnectivity } from '../../lib/connectivity'
import { pageViewportHeight } from '../../lib/pageScroll'
import { usePhoneWidth } from '../../lib/phoneWidth'
import { retryableLazy } from '../../lib/retryableLazy'
import { askedOf, bindSitting, countLeft, endOldSitting, getSitting, leftIn, reconcileSitting, secondsOf, useSitting } from '../../lib/sitting'
import { lengthText, minutesOf } from '../../lib/sittingText'
import { LazyBoundary } from '../LazyOverlay'
import { SkeletonRows } from '../ui/ListState'
import { Sheet } from '../ui/Sheet'

/** As tall as the panel gets, with its list full. */
const PANEL_HEIGHT = 540

/** Below the button, unless the panel needs more room than that and there is more above. */
function roomierSide(button: HTMLElement): 'top-end' | 'bottom-end' {
  const { top, bottom } = button.getBoundingClientRect()
  const below = pageViewportHeight() - bottom
  return below < PANEL_HEIGHT && top > below ? 'top-end' : 'bottom-end'
}

const CatchUpPanel = retryableLazy(() => import('./CatchUpPanel'))

/**
 * Plays the next chapters of several series in one go: the new ones, or a while of what is under way. With
 * a sitting left unfinished it goes on with that. Nothing when there is nothing to play.
 */
export function CatchUp({ catchUp }: { catchUp: HomeCatchUp | null | undefined }) {
  const { t } = useLingui()
  bindSitting(useAuth().me?.id ?? null)
  const { sitting } = useSitting()
  const phone = usePhoneWidth()
  const offline = useConnectivity() === 'offline'
  // What the panel shows is settled as it opens: starting a list must not swap it on the way out.
  const [opened, setOpened] = useState<'left' | 'list' | null>(null)
  const [shown, setShown] = useState<'left' | 'list'>('list')
  const [side, setSide] = useState<'top-end' | 'bottom-end'>('bottom-end')
  if (opened !== null && opened !== shown) setShown(opened)
  const left = countLeft(sitting)

  // Home stays behind the reader and runs this again on the way back, so what was read since is out of it.
  useEffect(() => {
    endOldSitting()
    const { sitting: now } = getSitting()
    const asked = now ? askedOf(now) : []
    if (offline || asked.length === 0) return
    let stale = false
    askCatchUpLeft(asked)
      .then((answer) => {
        if (!stale) reconcileSitting(asked, answer)
      })
      .catch(() => {})
    return () => {
      stale = true
    }
  }, [offline])

  if (left === 0 && !catchUp && opened === null) return null

  const fresh = catchUp?.newChapters ?? 0
  const label =
    left > 0
      ? plural(left, { one: 'Go on, # left', other: 'Go on, # left' })
      : fresh > 0
        ? plural(fresh, { one: 'Catch up, # new', other: 'Catch up, # new' })
        : t`Read for a while`
  const seconds = left > 0 ? secondsOf(leftIn(sitting).flatMap((s) => s.chapters)) : fresh > 0 ? (catchUp?.newSeconds ?? null) : null
  const length = seconds === null ? '' : lengthText(minutesOf(seconds))
  const close = () => setOpened(null)
  const title = shown === 'left' ? t`Go on where you stopped` : t`How long have you got?`

  const button = (
    <Button
      variant="default"
      size="xs"
      className="catch-up-button"
      leftSection={<IconClock size={16} />}
      aria-haspopup="dialog"
      aria-expanded={opened !== null}
      onPointerEnter={CatchUpPanel.preload}
      onFocus={CatchUpPanel.preload}
      onClick={(e) => {
        if (opened === null) setSide(roomierSide(e.currentTarget))
        setOpened(opened === null ? (left > 0 ? 'left' : 'list') : null)
      }}
    >
      {label}
      {seconds !== null && <span className="catch-up-time">{t`about ${length}`}</span>}
    </Button>
  )
  const panel = (
    <LazyBoundary
      onError={() => {
        CatchUpPanel.reset()
        close()
      }}
    >
      <Suspense fallback={<SkeletonRows rows={4} height={48} />}>
        <CatchUpPanel view={shown} title={phone ? null : title} onView={setOpened} onClose={close} />
      </Suspense>
    </LazyBoundary>
  )

  if (phone) {
    return (
      <>
        {button}
        <Sheet opened={opened !== null} onClose={close} title={title}>
          {panel}
        </Sheet>
      </>
    )
  }
  return (
    <Popover
      width={400}
      position={side}
      middlewares={{ flip: { fallbackStrategy: 'bestFit' }, shift: true, size: { padding: 12 } }}
      withArrow
      trapFocus
      opened={opened !== null}
      onChange={(open) => !open && close()}
    >
      <Popover.Target>{button}</Popover.Target>
      <Popover.Dropdown className="catch-up-dropdown" p="sm" aria-labelledby={undefined} aria-label={title}>
        {panel}
      </Popover.Dropdown>
    </Popover>
  )
}
