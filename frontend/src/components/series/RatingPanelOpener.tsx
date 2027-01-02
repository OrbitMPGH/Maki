import {
  cloneElement,
  isValidElement,
  Suspense,
  useState,
  type FocusEvent,
  type KeyboardEvent,
  type PointerEvent,
  type ReactElement,
  type ReactNode,
} from 'react'
import { Popover } from '@mantine/core'
import { useLingui } from '@lingui/react/macro'
import { usePhoneWidth } from '../../lib/phoneWidth'
import { retryableLazy, useLoaded } from '../../lib/retryableLazy'
import { LazyBoundary, notifyLazyLoadFailed } from '../LazyOverlay'
import type { RatingPanelProps } from './RatingPanel'
import { ModalHeading } from '../ui/ModalShell'
import { Drawer } from '../ui/Drawer'

/** Fixed, so the panel never resizes (and moves) as its content changes. */
const PANEL_WIDTH = 384

const LazyRatingPanel = retryableLazy(() =>
  import('./RatingPanel').then((m) => ({ default: m.RatingPanel })),
)

type TriggerHandlers = {
  onPointerEnter?: (event: PointerEvent) => void
  onFocus?: (event: FocusEvent) => void
  onKeyDown?: (event: KeyboardEvent) => void
}

/**
 * The rating panel under its trigger, as a popover on a wide screen and a bottom sheet on a phone.
 * `target` receives the toggle so any button can open it.
 */
export function RatingPanelOpener({
  target,
  panel,
  zIndex,
}: {
  target: (toggle: () => void, opened: boolean) => ReactNode
  panel: RatingPanelProps
  /** Above the default, for a trigger inside the reader, which sits over Mantine's own layers. */
  zIndex?: number
}) {
  const { t } = useLingui()
  const phone = usePhoneWidth()
  const [wanted, setWanted] = useState(false)
  const [loaded, failed] = useLoaded(LazyRatingPanel, wanted)
  const [attempt, setAttempt] = useState(0)
  const opened = wanted && loaded

  const toggle = () => {
    LazyRatingPanel.preload()
    setWanted((w) => !w)
  }

  const rawTrigger = target(toggle, opened)
  const trigger = isValidElement<TriggerHandlers>(rawTrigger)
    ? cloneElement(rawTrigger as ReactElement<TriggerHandlers>, {
        onPointerEnter: (event: PointerEvent) => {
          LazyRatingPanel.preload()
          rawTrigger.props.onPointerEnter?.(event)
        },
        onFocus: (event: FocusEvent) => {
          LazyRatingPanel.preload()
          rawTrigger.props.onFocus?.(event)
        },
        onKeyDown: (event: KeyboardEvent) => {
          if (event.key === 'Escape' && wanted && !loaded) {
            event.preventDefault()
            event.stopPropagation()
            setWanted(false)
          }
          rawTrigger.props.onKeyDown?.(event)
        },
      })
    : rawTrigger

  const body = loaded && (
    <LazyBoundary
      key={attempt}
      onError={() => {
        failed()
        setWanted(false)
        setAttempt((n) => n + 1)
        notifyLazyLoadFailed()
      }}
    >
      <Suspense fallback={null}>
        <LazyRatingPanel {...panel} />
      </Suspense>
    </LazyBoundary>
  )

  return phone ? (
    <>
      {trigger}
      <Drawer
        opened={opened}
        onClose={() => setWanted(false)}
        // It saves what was typed as it closes.
        dirty={false}
        zIndex={zIndex}
        title={<ModalHeading title={t`Your rating`} />}
        classNames={{ content: 'rating-panel-drawer', body: 'rating-panel-sheet' }}
      >
        {body}
      </Drawer>
    </>
  ) : (
    <Popover
      opened={opened}
      onChange={setWanted}
      position="bottom-start"
      width={PANEL_WIDTH}
      withArrow
      trapFocus
      returnFocus
      closeOnEscape={false}
      zIndex={zIndex}
    >
      <Popover.Target>{trigger}</Popover.Target>
      <Popover.Dropdown
        maw="calc(100vw - 1.5rem)"
        onKeyDown={(event) => {
          if (event.key !== 'Escape') return
          event.stopPropagation()
          setWanted(false)
        }}
      >
        {body}
      </Popover.Dropdown>
    </Popover>
  )
}
