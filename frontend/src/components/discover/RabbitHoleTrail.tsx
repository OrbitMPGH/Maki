import { useRef, useState, type ReactElement } from 'react'
import { ActionIcon, Button, Drawer, Group, Popover, Text, Tooltip, UnstyledButton } from '@mantine/core'
import { useMediaQuery } from '@mantine/hooks'
import { useLingui } from '@lingui/react/macro'
import { plural } from '@lingui/core/macro'
import {
  IconArrowLeft,
  IconBookmark,
  IconBookmarkFilled,
  IconChevronDown,
  IconRestore,
  IconRoute,
} from '../../lib/icons'
import type { RecommendationItem } from '../../api/hooks'
import { useIsShortlisted, useRemoveManyFromShortlist, useSaveManyToShortlist } from '../../api/shortlist'
import { useShortlistToggle } from './shortlistActions'
import { notifications } from '../../lib/toast'
import { seenCount, stopSource, stripStops, type Trail, type TrailStop } from './hopTrail'
import { LENS_GLYPH } from './hopLens'

const PHONE = '(max-width: 47.9375em)'

function coverOf(item: RecommendationItem): string | null {
  return item.thumbUrl ?? item.thumbUrlHiDpi ?? item.coverUrl
}

export interface TrailActions {
  goTo: (index: number) => void
  hopTo: (stop: TrailStop) => void
  startOver: () => void
  /** Leaves the modal for the reader's own series the trail started from. */
  closeToOrigin: () => void
}

/** One cover in the band's strip: the current stop ringed, later stops dimmed, a dot when shortlisted. */
function StripCover({
  stop,
  index,
  current,
  ahead,
  onClick,
}: {
  stop: TrailStop
  index: number
  current: boolean
  ahead: boolean
  onClick: () => void
}) {
  const { t } = useLingui()
  const saved = useIsShortlisted(stop.item.providerId)
  const cover = coverOf(stop.item)
  const title = stop.item.title
  const stopNumber = index + 1
  return (
    <Tooltip label={stop.origin ? t`Back to ${title} in your library` : title} withArrow zIndex={1002}>
      <UnstyledButton
        className="trail-stop"
        data-current={current || undefined}
        data-ahead={ahead || undefined}
        data-origin={stop.origin || undefined}
        data-saved={saved || undefined}
        aria-current={current ? 'step' : undefined}
        aria-label={t`Stop ${stopNumber}: ${title}`}
        onClick={onClick}
      >
        {cover ? <img src={cover} alt="" /> : <span className="trail-stop-blank" />}
      </UnstyledButton>
    </Tooltip>
  )
}

/** A stop in the trail panel: the cover goes there, the bookmark saves it. */
function PanelStop({
  stop,
  number,
  current,
  onOpen,
}: {
  stop: TrailStop
  number?: number
  current?: boolean
  onOpen: () => void
}) {
  const { t } = useLingui()
  const { saved, usable, toggle } = useShortlistToggle(stop.item.providerId, stop.item.title, stopSource(stop))
  const cover = coverOf(stop.item)
  const title = stop.item.title
  const Glyph = stop.lens ? LENS_GLYPH[stop.lens] : null
  return (
    <div className="trail-panel-stop" data-current={current || undefined} data-origin={stop.origin || undefined}>
      <UnstyledButton
        className="trail-panel-cover"
        onClick={onOpen}
        aria-label={stop.origin ? t`Back to ${title} in your library` : t`Go to ${title}`}
      >
        {cover ? <img src={cover} alt="" loading="lazy" /> : <span className="trail-stop-blank" />}
        {number != null && <span className="trail-panel-number tnum">{number}</span>}
      </UnstyledButton>
      {!stop.origin && usable && (
        <ActionIcon
          className="trail-panel-save"
          size="sm"
          variant="filled"
          aria-pressed={saved}
          aria-label={saved ? t`Remove ${title} from your shortlist` : t`Shortlist ${title}`}
          onClick={toggle}
        >
          {saved ? <IconBookmarkFilled size={14} /> : <IconBookmark size={14} />}
        </ActionIcon>
      )}
      <span className="trail-panel-title" title={title}>
        {Glyph && <Glyph size={12} aria-hidden />}
        {title}
      </span>
    </div>
  )
}

/** Everything seen this session: the trail, the branches left behind, and the two actions on it. */
function TrailPanelBody({
  trail,
  actions,
  seriesIdFor,
  onDone,
}: {
  trail: Trail
  actions: TrailActions
  seriesIdFor: (item: RecommendationItem) => number | null
  onDone: () => void
}) {
  const { t } = useLingui()
  const saveMany = useSaveManyToShortlist()
  const removeMany = useRemoveManyFromShortlist()
  // The reader's own series and anything since added to the library are not shortlist material.
  const savable = trail.stops
    .filter((s) => !s.origin && seriesIdFor(s.item) == null)
    .map((s) => ({ id: Number(s.item.providerId), source: stopSource(s) }))
    .filter(({ id }) => Number.isSafeInteger(id) && id > 0)
  const count = savable.length

  const shortlistAll = () => {
    saveMany
      .mutateAsync(savable)
      .then(({ added, failed }) => {
        const addedCount = added.length
        const undo =
          addedCount > 0 ? (
            <Button
              size="xs"
              variant="subtle"
              onClick={() => {
                notifications.hide(toast)
                removeMany.mutate(added)
              }}
            >
              {t`Undo`}
            </Button>
          ) : null
        const toast = notifications.show({
          autoClose: 8000,
          withAction: addedCount > 0,
          color: failed > 0 ? 'var(--danger)' : undefined,
          message: (
            <Group gap="xs" wrap="wrap">
              <Text size="sm">
                {failed > 0
                  ? plural(failed, {
                      one: 'Could not add # title to your shortlist.',
                      other: 'Could not add # titles to your shortlist.',
                    })
                  : addedCount === 0
                    ? t`Everything on this trail is already on your shortlist.`
                    : plural(addedCount, {
                        one: 'Added # title to your shortlist.',
                        other: 'Added # titles to your shortlist.',
                      })}
              </Text>
              {failed > 0 && addedCount > 0 && (
                <Text size="sm">
                  {plural(addedCount, {
                    one: 'Added # title.',
                    other: 'Added # titles.',
                  })}
                </Text>
              )}
              {undo}
            </Group>
          ),
        })
      })
      .catch(() => {})
  }

  return (
    <div className="trail-panel">
      <div className="trail-panel-head">
        <Text fw={700} c="var(--ink-hi)" className="trail-panel-heading">
          {t`This trail`}
        </Text>
        <Group gap={6} wrap="nowrap">
          <Button
            size="xs"
            variant="default"
            leftSection={<IconBookmark size={14} />}
            disabled={count === 0}
            loading={saveMany.isPending}
            onClick={shortlistAll}
          >
            {t`Shortlist trail (${count})`}
          </Button>
          <Button
            size="xs"
            variant="subtle"
            leftSection={<IconRestore size={14} />}
            onClick={() => {
              actions.startOver()
              onDone()
            }}
          >
            {t`Start over`}
          </Button>
        </Group>
      </div>
      <div className="trail-panel-grid">
        {trail.stops.map((stop, i) => (
          <PanelStop
            key={stop.item.providerId}
            stop={stop}
            number={i + 1}
            current={i === trail.at}
            onOpen={() => {
              if (stop.origin) actions.closeToOrigin()
              else actions.goTo(i)
              onDone()
            }}
          />
        ))}
      </div>
      {trail.seen.length > 0 && (
        <>
          <Text size="sm" fw={600} c="var(--ink-3)" className="trail-panel-sub">
            {t`Also seen`}
          </Text>
          <div className="trail-panel-grid">
            {trail.seen.map((stop) => (
              <PanelStop
                key={stop.item.providerId}
                stop={stop}
                onOpen={() => {
                  actions.hopTo(stop)
                  onDone()
                }}
              />
            ))}
          </div>
        </>
      )}
    </div>
  )
}

/**
 * The trail panel: a popover under whichever control opened it, a bottom sheet on a phone. One per
 * trigger, sharing the open state, so the band and the collapsed bar each anchor their own.
 */
function TrailPanel({
  opened,
  onChange,
  trail,
  actions,
  seriesIdFor,
  shift = 0,
  children,
}: {
  opened: boolean
  onChange: (opened: boolean) => void
  trail: Trail
  actions: TrailActions
  seriesIdFor: (item: RecommendationItem) => number | null
  /** How far right of the control's right edge the panel's right edge goes. */
  shift?: number
  /** The control that opens it: focus returns there when the panel closes. */
  children: ReactElement
}) {
  const { t } = useLingui()
  const phone = useMediaQuery(PHONE, false, { getInitialValueInEffect: false })
  const body = <TrailPanelBody trail={trail} actions={actions} seriesIdFor={seriesIdFor} onDone={() => onChange(false)} />
  if (phone) {
    return (
      <>
        {children}
        <Drawer
          opened={opened}
          onClose={() => onChange(false)}
          position="bottom"
          size="auto"
          zIndex={1002}
          withCloseButton={false}
          title={null}
          classNames={{ content: 'trail-sheet' }}
          aria-label={t`This trail`}
        >
          {body}
        </Drawer>
      </>
    )
  }
  return (
    <Popover
      opened={opened}
      onChange={onChange}
      position="bottom-end"
      offset={{ mainAxis: 8, crossAxis: shift }}
      width={440}
      zIndex={1002}
      shadow="lg"
      radius="lg"
      withinPortal
      trapFocus
      returnFocus
    >
      <Popover.Target>{children}</Popover.Target>
      <Popover.Dropdown className="trail-pop" aria-label={t`This trail`}>
        {body}
      </Popover.Dropdown>
    </Popover>
  )
}

/**
 * The trail in the band's top padding, which the floating close button already reserves: back, a
 * cover per stop, and the count that opens the panel. On a phone the strip gives way to one pill,
 * Back and the count.
 */
export function TrailBar({
  trail,
  actions,
  onBack,
  panelOpen,
  onPanel,
  seriesIdFor,
}: {
  trail: Trail
  actions: TrailActions
  onBack: () => void
  panelOpen: boolean
  onPanel: (opened: boolean) => void
  seriesIdFor: (item: RecommendationItem) => number | null
}) {
  const { t } = useLingui()
  const previous = trail.stops[trail.at - 1]
  const previousTitle = previous?.item.title ?? ''
  const backLabel = previous ? t`Back to ${previousTitle}` : t`Back`
  const count = seenCount(trail)
  const strip = stripStops(trail)
  const countRef = useRef<HTMLButtonElement>(null)
  // The panel drops from the band's top right, over the add card, so the title stays in view. It
  // hangs from the count, shifted right by the distance from the count to the band's inner edge.
  const [shift, setShift] = useState(0)
  const openPanel = (opened: boolean) => {
    const count = countRef.current
    const bar = count?.closest('.trail-bar')
    const band = count?.closest('.series-hero')
    if (opened && count && bar && band) {
      const bandBox = band.getBoundingClientRect()
      const inset = bar.getBoundingClientRect().left - bandBox.left
      setShift(Math.max(0, bandBox.right - inset - count.getBoundingClientRect().right))
    }
    onPanel(opened)
  }
  return (
    <nav className="trail-bar" aria-label={t`Trail`}>
      <div className="trail-pill">
        <Tooltip label={backLabel} withArrow zIndex={1002} disabled={!previous}>
          <UnstyledButton className="trail-back" onClick={onBack} disabled={!previous} aria-label={backLabel}>
            <IconArrowLeft size={16} />
            <span className="trail-back-label">{t`Back`}</span>
          </UnstyledButton>
        </Tooltip>
        <div className="trail-strip">
          {strip.map((slot, i) =>
            'hidden' in slot ? (
              <UnstyledButton
                key={`more-${i}`}
                className="trail-more tnum"
                onClick={() => openPanel(true)}
                aria-haspopup="dialog"
                aria-expanded={panelOpen}
                aria-label={plural(slot.hidden, {
                  one: '# more stop, show the trail',
                  other: '# more stops, show the trail',
                })}
              >
                {`+${slot.hidden}`}
              </UnstyledButton>
            ) : (
              <StripCover
                key={trail.stops[slot.stop].item.providerId}
                stop={trail.stops[slot.stop]}
                index={slot.stop}
                current={slot.stop === trail.at}
                ahead={slot.stop > trail.at}
                onClick={() => (trail.stops[slot.stop].origin ? actions.closeToOrigin() : actions.goTo(slot.stop))}
              />
            ),
          )}
        </div>
        <TrailPanel
          opened={panelOpen}
          onChange={openPanel}
          trail={trail}
          actions={actions}
          seriesIdFor={seriesIdFor}
          shift={shift}
        >
          <UnstyledButton
            ref={countRef}
            className="trail-count"
            onClick={() => openPanel(!panelOpen)}
            aria-label={plural(count, { one: '# series seen, show the trail', other: '# series seen, show the trail' })}
          >
            <IconRoute size={15} />
            <span className="trail-count-full tnum">{plural(count, { one: '# seen', other: '# seen' })}</span>
            <span className="trail-count-short tnum">{count}</span>
            <IconChevronDown size={14} className="trail-count-chevron" />
          </UnstyledButton>
        </TrailPanel>
      </div>
    </nav>
  )
}

/** The collapsed bar's back button. */
export function TrailBarBack({ trail, onBack }: { trail: Trail; onBack: () => void }) {
  const { t } = useLingui()
  const previous = trail.stops[trail.at - 1]
  const previousTitle = previous?.item.title ?? ''
  const backLabel = previous ? t`Back to ${previousTitle}` : t`Back`
  return (
    <Tooltip label={backLabel} withArrow zIndex={1002} disabled={!previous}>
      <ActionIcon
        className="discover-bar-back"
        size="lg"
        variant="subtle"
        disabled={!previous}
        aria-label={backLabel}
        onClick={onBack}
      >
        <IconArrowLeft size={18} />
      </ActionIcon>
    </Tooltip>
  )
}

/** The collapsed bar's "Stop 4 of 6", which opens the same panel as the band's count. */
export function TrailBarStops({
  trail,
  actions,
  seriesIdFor,
  open,
  setOpen,
}: {
  trail: Trail
  actions: TrailActions
  seriesIdFor: (item: RecommendationItem) => number | null
  open: boolean
  setOpen: (open: boolean) => void
}) {
  const { t } = useLingui()
  const stop = trail.at + 1
  const total = trail.stops.length
  return (
    <TrailPanel opened={open} onChange={setOpen} trail={trail} actions={actions} seriesIdFor={seriesIdFor}>
      <Button
        className="discover-bar-stops"
        size="xs"
        variant="default"
        leftSection={<IconRoute size={14} />}
        onClick={() => setOpen(!open)}
      >
        <span className="tnum">{t`Stop ${stop} of ${total}`}</span>
      </Button>
    </TrailPanel>
  )
}
