import { useEffect, useId, useRef, type ReactElement, type ReactNode } from 'react'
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
import { useRemoveManyFromShortlist, useSaveManyToShortlist, useShortlistIds } from '../../api/shortlist'
import { useShortlistToggle } from './shortlistActions'
import { notifications } from '../../lib/toast'
import { seenCount, stopSource, stripStops, type Trail, type TrailStop } from './hopTrail'
import { LENS_GLYPH } from './hopLens'
import { thumbHashStyle } from '../../lib/thumbhash'
import { fadeInImage } from '../../lib/useImageReveal'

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
        style={cover ? thumbHashStyle(stop.item.thumbHash) : undefined}
        aria-label={stop.origin ? t`Back to ${title} in your library` : t`Go to ${title}`}
      >
        {cover ? (
          <img {...fadeInImage} src={cover} alt="" loading="lazy" />
        ) : (
          <span className="trail-stop-blank" />
        )}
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
          {saved ? <IconBookmarkFilled size={16} /> : <IconBookmark size={16} />}
        </ActionIcon>
      )}
      <span className="trail-panel-title" title={title}>
        {Glyph && <Glyph size={12} aria-hidden />}
        {title}
      </span>
    </div>
  )
}

/** Shortlist trail and Start over. */
function TrailButtons({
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
  const { data: shortlisted } = useShortlistIds()
  // The reader's own series, anything since added to the library, and what is already on the
  // shortlist are left out.
  const savable = trail.stops
    .filter((s) => !s.origin && seriesIdFor(s.item) == null)
    .map((s) => ({ id: Number(s.item.providerId), source: stopSource(s) }))
    .filter(({ id }) => Number.isSafeInteger(id) && id > 0 && !shortlisted?.has(id))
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
    <Group gap={6} wrap="nowrap">
      <Button
        size="xs"
        variant="default"
        leftSection={<IconBookmark size={16} />}
        disabled={count === 0}
        loading={saveMany.isPending}
        onClick={shortlistAll}
      >
        {t`Shortlist trail (${count})`}
      </Button>
      <Button
        size="xs"
        variant="subtle"
        leftSection={<IconRestore size={16} />}
        onClick={() => {
          actions.startOver()
          onDone()
        }}
      >
        {t`Start over`}
      </Button>
    </Group>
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
  return (
    <div className="trail-panel">
      <div className="trail-panel-head">
        <Text fw={700} c="var(--ink-hi)" className="trail-panel-heading">
          {t`This trail`}
        </Text>
        <TrailButtons trail={trail} actions={actions} seriesIdFor={seriesIdFor} onDone={onDone} />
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
 * The trail panel as a popover under the collapsed bar's stop count, or a bottom sheet on a phone
 * (which the band's pill opens too). On a wider screen the band's own control grows into the panel
 * instead (`TrailGrow`).
 */
function TrailPanel({
  opened,
  onChange,
  trail,
  actions,
  seriesIdFor,
  children,
}: {
  opened: boolean
  onChange: (opened: boolean) => void
  trail: Trail
  actions: TrailActions
  seriesIdFor: (item: RecommendationItem) => number | null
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
      offset={8}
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

/** A stop in the band's trail: a strip cover that grows into a panel cover with its title. */
function GrowStop({
  stop,
  index,
  current,
  ahead,
  tucked,
  open,
  onOpen,
}: {
  stop: TrailStop
  index: number
  current: boolean
  ahead: boolean
  /** Left out of the closed strip (behind "+N"), so it only grows in when the trail opens. */
  tucked: boolean
  open: boolean
  onOpen: () => void
}) {
  const { t } = useLingui()
  const { saved, usable, toggle } = useShortlistToggle(stop.item.providerId, stop.item.title, stopSource(stop))
  const cover = coverOf(stop.item)
  const title = stop.item.title
  const stopNumber = index + 1
  const Glyph = stop.lens ? LENS_GLYPH[stop.lens] : null
  return (
    <div
      className="trail-grow-stop"
      data-current={current || undefined}
      data-ahead={ahead || undefined}
      data-origin={stop.origin || undefined}
      data-saved={saved || undefined}
      data-tucked={tucked || undefined}
    >
      <Tooltip
        label={stop.origin ? t`Back to ${title} in your library` : title}
        withArrow
        zIndex={1002}
        disabled={open}
      >
        <UnstyledButton
          className="trail-grow-cover"
          onClick={onOpen}
          style={cover ? thumbHashStyle(stop.item.thumbHash) : undefined}
          tabIndex={tucked && !open ? -1 : undefined}
          aria-current={current ? 'step' : undefined}
          aria-label={t`Stop ${stopNumber}: ${title}`}
        >
          {cover ? (
            <img {...fadeInImage} src={cover} alt="" />
          ) : (
            <span className="trail-stop-blank" />
          )}
          <span className="trail-grow-number tnum" aria-hidden>
            {stopNumber}
          </span>
        </UnstyledButton>
      </Tooltip>
      {open && !stop.origin && usable && (
        <ActionIcon
          className="trail-grow-save"
          size="sm"
          variant="filled"
          aria-pressed={saved}
          aria-label={saved ? t`Remove ${title} from your shortlist` : t`Shortlist ${title}`}
          onClick={toggle}
        >
          {saved ? <IconBookmarkFilled size={16} /> : <IconBookmark size={16} />}
        </ActionIcon>
      )}
      <span className="trail-grow-title" title={title} aria-hidden={!open}>
        {Glyph && <Glyph size={12} aria-hidden />}
        {title}
      </span>
    </div>
  )
}

/**
 * The band's trail: a cover per stop and the stop count as one control. Opening it grows the control
 * into the trail panel where it stands: the covers grow to panel size, their titles, numbers and
 * bookmarks come in, stops the strip left out behind "+N" grow in with them, and the trail's
 * actions open below. A click outside or Escape folds it back.
 */
function TrailGrow({
  trail,
  actions,
  seriesIdFor,
  open,
  onOpenChange,
}: {
  trail: Trail
  actions: TrailActions
  seriesIdFor: (item: RecommendationItem) => number | null
  open: boolean
  onOpenChange: (open: boolean) => void
}) {
  const { t } = useLingui()
  const root = useRef<HTMLDivElement>(null)
  const countRef = useRef<HTMLButtonElement>(null)
  const panelId = useId()
  const count = seenCount(trail)
  const shown = new Set(stripStops(trail).flatMap((slot) => ('hidden' in slot ? [] : [slot.stop])))

  useEffect(() => {
    if (!open) return
    const down = (e: PointerEvent) => {
      if (!root.current?.contains(e.target as Node)) onOpenChange(false)
    }
    const key = (e: KeyboardEvent) => {
      if (e.key !== 'Escape') return
      // Escape folds the trail, not the modal under it.
      e.stopPropagation()
      onOpenChange(false)
      countRef.current?.focus()
    }
    document.addEventListener('pointerdown', down, true)
    document.addEventListener('keydown', key, true)
    return () => {
      document.removeEventListener('pointerdown', down, true)
      document.removeEventListener('keydown', key, true)
    }
  }, [open, onOpenChange])

  const close = () => onOpenChange(false)
  const items: ReactNode[] = []
  trail.stops.forEach((stop, i) => {
    const tucked = !shown.has(i)
    if (tucked && (i === 0 || shown.has(i - 1))) {
      let hidden = 0
      while (i + hidden < trail.stops.length && !shown.has(i + hidden)) hidden++
      items.push(
        <span key={`more-${i}`} className="trail-grow-more tnum" aria-hidden>
          {`+${hidden}`}
        </span>,
      )
    }
    items.push(
      <GrowStop
        key={stop.item.providerId}
        stop={stop}
        index={i}
        current={i === trail.at}
        ahead={i > trail.at}
        tucked={tucked}
        open={open}
        onOpen={() => {
          close()
          if (stop.origin) actions.closeToOrigin()
          else actions.goTo(i)
        }}
      />,
    )
  })

  return (
    <div ref={root} className="trail-grow" data-open={open || undefined}>
      <div className="trail-grow-main">
        <div className="trail-grow-covers">{items}</div>
        <UnstyledButton
          ref={countRef}
          className="trail-grow-count"
          onClick={() => onOpenChange(!open)}
          aria-expanded={open}
          aria-controls={panelId}
          aria-label={plural(count, { one: '# series seen, show the trail', other: '# series seen, show the trail' })}
        >
          <IconRoute size={16} />
          <span className="tnum">{plural(count, { one: '# seen', other: '# seen' })}</span>
          <IconChevronDown size={16} className="trail-grow-chevron" />
        </UnstyledButton>
      </div>
      <div id={panelId} className="trail-grow-extra" inert={!open} role="group" aria-label={t`This trail`}>
        <div className="trail-grow-extra-inner">
          <TrailButtons trail={trail} actions={actions} seriesIdFor={seriesIdFor} onDone={close} />
          {trail.seen.length > 0 && (
            <>
              <Text size="sm" fw={600} c="var(--ink-3)" className="trail-panel-sub">
                {t`Also seen`}
              </Text>
              <div className="trail-grow-seen">
                {trail.seen.map((stop) => (
                  <PanelStop
                    key={stop.item.providerId}
                    stop={stop}
                    onOpen={() => {
                      close()
                      actions.hopTo(stop)
                    }}
                  />
                ))}
              </div>
            </>
          )}
        </div>
      </div>
    </div>
  )
}

/**
 * The trail in the band's top padding, which the floating close button already reserves: back, then
 * the covers and stop count that grow into the trail panel. On a phone it is one pill, Back and the
 * count, and the panel is a bottom sheet.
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
  const phone = useMediaQuery(PHONE, false, { getInitialValueInEffect: false })
  const previous = trail.stops[trail.at - 1]
  const previousTitle = previous?.item.title ?? ''
  const backLabel = previous ? t`Back to ${previousTitle}` : t`Back`
  const count = seenCount(trail)
  return (
    <nav className="trail-bar" aria-label={t`Trail`}>
      <div className="trail-pill">
        <Tooltip label={backLabel} withArrow zIndex={1002} disabled={!previous}>
          <UnstyledButton className="trail-back" onClick={onBack} disabled={!previous} aria-label={backLabel}>
            <IconArrowLeft size={16} />
            <span className="trail-back-label">{t`Back`}</span>
          </UnstyledButton>
        </Tooltip>
        {phone ? (
          <TrailPanel opened={panelOpen} onChange={onPanel} trail={trail} actions={actions} seriesIdFor={seriesIdFor}>
            <UnstyledButton
              className="trail-count"
              onClick={() => onPanel(!panelOpen)}
              aria-haspopup="dialog"
              aria-expanded={panelOpen}
              aria-label={plural(count, { one: '# series seen, show the trail', other: '# series seen, show the trail' })}
            >
              <IconRoute size={16} />
              <span className="tnum">{count}</span>
              <IconChevronDown size={16} />
            </UnstyledButton>
          </TrailPanel>
        ) : (
          <TrailGrow
            trail={trail}
            actions={actions}
            seriesIdFor={seriesIdFor}
            open={panelOpen}
            onOpenChange={onPanel}
          />
        )}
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
        leftSection={<IconRoute size={16} />}
        onClick={() => setOpen(!open)}
      >
        <span className="tnum">{t`Stop ${stop} of ${total}`}</span>
      </Button>
    </TrailPanel>
  )
}
