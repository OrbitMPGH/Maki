import { useLayoutEffect, useRef, useState, type CSSProperties, type KeyboardEvent, type PointerEvent } from 'react'
import { ActionIcon, Button, UnstyledButton, VisuallyHidden } from '@mantine/core'
import { t as now } from '@lingui/core/macro'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import { QUALITY_TIER_COLOR, QUALITY_TIER_LABELS, type QualityTierName } from '../../../api/upgrades'
import { formatNumber } from '../../../format'
import { useLabel } from '../../../i18n-context'
import { announce } from '../../../lib/announce'
import { IconArrowDown, IconArrowUp, IconBan, IconFlag, IconGripVertical, IconLink, IconLinkOff, IconPlus } from '../../../lib/icons'
import { useReorderFocus } from '../../../lib/reorder'
import { Reflow } from '../../ui/Reflow'
import { Tooltip } from '../../ui/Tooltip'
import { KindBadge } from './KindBadge'
import {
  allow,
  forbid,
  isGoodEnough,
  isTied,
  kindAbove,
  ladderItems,
  lastGoodEnough,
  LINE,
  neverDownloaded,
  place,
  step,
  tie,
  type Ladder,
  type LadderItem,
} from './ladder'

interface Held {
  item: LadderItem
  scroller: HTMLElement
  /** Every row of the list as it lay when this one was picked up, from the top of the ladder. */
  boxes: { top: number; height: number }[]
  /** Its place in the list, or -1 out of "Never download". */
  from: number
  own: { top: number; height: number }
  zone: { top: number; bottom: number }
  /** Its place in the list without it, or null over "Never download". */
  to: number | null
  startY: number
  startScroll: number
  offset: number
}

/** What is around scrolls when a row is held this near its edge, by this much for each move of the pointer. */
const EDGE = 28
const EDGE_STEP = 8

function scrollerOf(root: HTMLElement): HTMLElement {
  for (let el: HTMLElement | null = root; el; el = el.parentElement) {
    if (el.scrollHeight > el.clientHeight && /auto|scroll/.test(getComputedStyle(el).overflowY)) return el
  }
  return root
}

/**
 * The kinds of release of a profile, best first, with the line under which Maki goes on looking and a place for
 * the kinds it never downloads. A row moves by its grip, by the arrow keys on that, or by its two arrows.
 */
export function ProfileLadder({
  ladder,
  onChange,
  files,
  stale,
  untilScore,
  upgradesEnabled,
  replacesUnknown,
}: {
  ladder: Ladder
  onChange: (next: Ladder) => void
  /** How many files there are of each kind. Undefined until they are counted. */
  files: ReadonlyMap<QualityTierName, number> | undefined
  stale: boolean
  untilScore: number
  upgradesEnabled: boolean
  replacesUnknown: boolean
}) {
  const { t } = useLingui()
  const renderLabel = useLabel()
  const button = useReorderFocus()
  const root = useRef<HTMLDivElement>(null)
  const [held, setHeld] = useState<Held | null>(null)

  const items = ladderItems(ladder)
  const never = neverDownloaded(ladder)
  const onlyOne = items.length === 2
  const total = [...(files?.values() ?? [])].reduce((sum, n) => sum + n, 0)
  const until = formatNumber(untilScore)
  const nameOf = (tier: QualityTierName) => renderLabel(QUALITY_TIER_LABELS[tier])
  const itemName = (item: LadderItem) => (item === LINE ? t`the good enough line` : nameOf(item))

  const say = (next: Ladder, item: LadderItem) => {
    if (item === LINE) {
      const last = nameOf(lastGoodEnough(next))
      return now`Maki stops after ${last}`
    }
    const kind = nameOf(item)
    const kinds = ladderItems(next).filter((x) => x !== LINE)
    if (!kinds.includes(item)) return now`${kind} is never downloaded`
    const position = kinds.indexOf(item) + 1
    const count = kinds.length
    return isGoodEnough(next, item)
      ? now`${kind} moved to position ${position} of ${count}, good enough`
      : now`${kind} moved to position ${position} of ${count}, below the line`
  }
  const change = (next: Ladder, item: LadderItem) => {
    onChange(next)
    announce(say(next, item))
  }

  // Moved with the keys on its grip: React may take the row out and put it back, and the focus with it.
  const refocus = useRef<LadderItem | null>(null)
  useLayoutEffect(() => {
    if (refocus.current === null) return
    const grip = root.current?.querySelector<HTMLElement>(`[data-ladder-item="${refocus.current}"] .ladder-grip`)
    refocus.current = null
    grip?.focus()
  })
  const onGripKey = (event: KeyboardEvent, item: LadderItem) => {
    if (event.key === 'Escape' && held) {
      event.preventDefault()
      setHeld(null)
      return
    }
    const direction = event.key === 'ArrowUp' ? -1 : event.key === 'ArrowDown' ? 1 : null
    if (direction === null || held) return
    event.preventDefault()
    const next = item !== LINE && never.includes(item) ? (direction < 0 ? allow(ladder, item) : null) : step(ladder, item, direction)
    if (!next) return
    refocus.current = item
    change(next, item)
  }

  const pickUp = (event: PointerEvent<HTMLButtonElement>, item: LadderItem) => {
    const el = root.current
    const row = event.currentTarget.closest<HTMLElement>('[data-ladder-item]')
    if (event.button !== 0 || !el || !row) return
    const top = el.getBoundingClientRect().top
    const boxOf = (node: Element) => {
      const box = node.getBoundingClientRect()
      return { top: box.top - top, height: box.height }
    }
    const zone = boxOf(el.querySelector('.ladder-never')!)
    const scroller = scrollerOf(el)
    const from = items.indexOf(item)
    event.currentTarget.setPointerCapture(event.pointerId)
    // Not every browser gives a pressed button the focus, and Escape is heard there.
    event.currentTarget.focus({ preventScroll: true })
    setHeld({
      item,
      scroller,
      boxes: [...el.querySelectorAll('.ladder-list > [data-ladder-item]')].map(boxOf),
      from,
      own: boxOf(row),
      zone: { top: zone.top, bottom: zone.top + zone.height },
      to: from < 0 ? null : from,
      startY: event.clientY,
      startScroll: scroller.scrollTop,
      offset: 0,
    })
  }
  const follow = (event: PointerEvent) => {
    if (!held) return
    const { scroller, own, boxes, zone, item, from } = held
    const frame = scroller.getBoundingClientRect()
    if (event.clientY < frame.top + EDGE) scroller.scrollTop -= EDGE_STEP
    else if (event.clientY > frame.bottom - EDGE) scroller.scrollTop += EDGE_STEP
    const offset = Math.min(
      zone.bottom - own.top - own.height,
      Math.max(-own.top, event.clientY - held.startY + scroller.scrollTop - held.startScroll),
    )
    const middle = own.top + offset + own.height / 2
    const others = boxes.filter((_, i) => i !== from)
    const passed = others.filter((box) => box.top + box.height / 2 < middle).length
    const mayLeave = item !== LINE && (from < 0 || !onlyOne)
    const to = mayLeave && middle > zone.top ? null : item === LINE ? Math.max(1, passed) : passed
    setHeld({ ...held, offset, to })
  }
  const drop = () => {
    if (!held) return
    setHeld(null)
    const { item, from, to } = held
    if (to === from || (to === null && from < 0)) return
    const next = to === null ? forbid(ladder, item as QualityTierName) : place(ladder, item, to)
    if (next) change(next, item)
  }

  /** How far a row is from where it lies while one is held: the others make room for it. */
  const shiftOf = (index: number): number => {
    if (!held || held.from < 0) return 0
    const { boxes, from } = held
    if (index === from) return held.offset
    const to = held.to ?? boxes.length - 1
    const beside = boxes[from + 1] ?? boxes[from - 1]
    const room = beside ? Math.abs(beside.top - boxes[from].top) : 0
    if (index > from && index <= to) return -room
    if (index < from && index >= to) return room
    return 0
  }
  const styleOf = (item: LadderItem, index: number): CSSProperties | undefined => {
    const shift = held?.item === item ? held.offset : index < 0 ? 0 : shiftOf(index)
    return shift === 0 ? undefined : { transform: `translateY(${shift}px)` }
  }
  /** One taken out of "Never download" shows its place in the list with a mark, since there is no room for it yet. */
  const markOf = (index: number) => {
    if (!held || held.from >= 0 || held.to === null) return undefined
    if (held.to === index) return 'before'
    return held.to === items.length && index === items.length - 1 ? 'after' : undefined
  }

  const grip = (item: LadderItem) => {
    const name = itemName(item)
    return (
      <button
        type="button"
        className="ladder-grip"
        aria-label={t`Move ${name}`}
        aria-keyshortcuts="ArrowUp ArrowDown"
        // While a row is held Escape puts it back, and the window stays open.
        data-mantine-stop-propagation={held?.item === item || undefined}
        onKeyDown={(event) => onGripKey(event, item)}
        onPointerDown={(event) => pickUp(event, item)}
        onPointerMove={follow}
        onPointerUp={drop}
        onPointerCancel={() => setHeld(null)}
      >
        <IconGripVertical size={16} />
      </button>
    )
  }
  const arrows = (item: LadderItem) => {
    const name = itemName(item)
    const up = step(ladder, item, -1)
    const down = step(ladder, item, 1)
    return (
      <span className="ladder-arrows">
        <ActionIcon
          variant="subtle"
          color="var(--neutral)"
          aria-label={t`Move ${name} up`}
          {...button(`${item}:up`, up === null, () => change(up!, item))}
        >
          <IconArrowUp size={16} />
        </ActionIcon>
        <ActionIcon
          variant="subtle"
          color="var(--neutral)"
          aria-label={t`Move ${name} down`}
          {...button(`${item}:down`, down === null, () => change(down!, item))}
        >
          <IconArrowDown size={16} />
        </ActionIcon>
      </span>
    )
  }
  const count = (tier: QualityTierName) => {
    const value = files?.get(tier) ?? 0
    return (
      <span className="ladder-count tnum" data-stale={stale || undefined}>
        {files && (
          <>
            <span aria-hidden>{formatNumber(value)}</span>
            <VisuallyHidden>
              <Plural value={value} one="# file" other="# files" />
            </VisuallyHidden>
          </>
        )}
      </span>
    )
  }

  const kindRow = (tier: QualityTierName, index: number) => {
    const kind = nameOf(tier)
    const above = kindAbove(ladder, tier)
    const tied = isTied(ladder, tier)
    const aboveName = above ? nameOf(above) : ''
    const share = total > 0 ? ((files?.get(tier) ?? 0) / total) * 100 : 0
    const off = forbid(ladder, tier)
    const last = off === null
    return (
      <li
        key={tier}
        className="ladder-row"
        data-ladder-item={tier}
        data-reflow={`kind:${tier}`}
        data-tied={tied || undefined}
        data-held={held?.item === tier || undefined}
        data-mark={markOf(index)}
        style={styleOf(tier, index)}
      >
        {grip(tier)}
        {arrows(tier)}
        <span className="ladder-kind">
          <KindBadge tier={tier} />
        </span>
        <span className="ladder-tie">
          {above && (
            <UnstyledButton
              className="ladder-tie-button"
              aria-pressed={tied}
              aria-label={t`${kind}: same as ${aboveName} above`}
              {...button(`${tier}:tie`, false, () => {
                onChange(tie(ladder, tier, !tied))
                announce(tied ? now`${kind} counts on its own` : now`${kind} counts the same as ${aboveName}`)
              })}
            >
              {tied ? <IconLink size={16} /> : <IconLinkOff size={16} />}
              <span className="ladder-tie-text">
                <Trans>Same as above</Trans>
              </span>
            </UnstyledButton>
          )}
        </span>
        <span className="ladder-share" data-stale={stale || undefined} aria-hidden>
          <span style={{ width: `${share}%`, background: QUALITY_TIER_COLOR[tier] }} />
        </span>
        {count(tier)}
        <Tooltip label={last ? t`One kind has to stay` : t`Never download`}>
          <ActionIcon
            className="ladder-ban"
            variant="subtle"
            color="var(--neutral)"
            aria-label={t`Never download ${kind}`}
            {...button(`${tier}:allowed`, last, () => change(off!, tier))}
          >
            <IconBan size={16} />
          </ActionIcon>
        </Tooltip>
      </li>
    )
  }

  const lineRow = (index: number) => (
    <li
      key={LINE}
      className="ladder-row ladder-line"
      data-ladder-item={LINE}
      data-reflow={`kind:${LINE}`}
      data-held={held?.item === LINE || undefined}
      data-mark={markOf(index)}
      style={styleOf(LINE, index)}
    >
      {grip(LINE)}
      {arrows(LINE)}
      <IconFlag size={16} className="ladder-flag" aria-hidden />
      <span className="ladder-line-text">
        {untilScore > 0 ? (
          <Trans>Good enough from a score of {until}. Maki stops here.</Trans>
        ) : (
          <Trans>Good enough. Maki stops here.</Trans>
        )}
      </span>
      <span className="ladder-line-short" aria-hidden>
        {untilScore > 0 ? <Trans>Good enough from {until}</Trans> : <Trans>Good enough</Trans>}
      </span>
    </li>
  )

  /** What becomes of the files there are of a kind that is never downloaded. */
  const neverHint = (tier: QualityTierName) => {
    if (!upgradesEnabled || (tier === 'unknown' && !replacesUnknown)) return <Trans>The ones you have stay.</Trans>
    if (!isGoodEnough(ladder, tier)) return <Trans>The ones you have can be replaced.</Trans>
    if (untilScore > 0) return <Trans>The ones you have are good enough from {until}.</Trans>
    return <Trans>The ones you have are good enough.</Trans>
  }

  const neverRow = (tier: QualityTierName) => {
    const kind = nameOf(tier)
    const value = files?.get(tier) ?? 0
    return (
      <li
        key={tier}
        className="ladder-row"
        data-ladder-item={tier}
        data-reflow={`kind:${tier}`}
        data-held={held?.item === tier || undefined}
        style={styleOf(tier, -1)}
      >
        {grip(tier)}
        <span className="ladder-kind">
          <KindBadge tier={tier} />
        </span>
        <span className="ladder-never-hint">
          {value > 0 && neverHint(tier)}
        </span>
        {count(tier)}
        <Button
          size="compact-sm"
          variant="subtle"
          leftSection={<IconPlus size={16} />}
          aria-label={t`Allow ${kind}`}
          {...button(`${tier}:allowed`, false, () => change(allow(ladder, tier), tier))}
        >
          <Trans>Allow</Trans>
        </Button>
      </li>
    )
  }

  const over = held !== null && held.item !== LINE && held.to === null
  return (
    <div className="ladder">
      <div className="ladder-head">
        <span className="ladder-title">
          <Trans>Best copy first</Trans>
        </span>
        <span className="ladder-files">
          <Trans>Files you have now</Trans>
        </span>
      </div>
      <div ref={root} className="ladder-body" data-sorting={held ? '' : undefined}>
        <Reflow within={root} kind="row" order={`${items.join()}|${never.join()}`}>
          <ol className="ladder-list" aria-label={t`Best copy first`}>
            {items.map((item, index) => (item === LINE ? lineRow(index) : kindRow(item, index)))}
          </ol>
          <div className="ladder-never" data-over={over || undefined}>
            {never.length > 0 ? (
              <>
                <span className="ladder-never-title">
                  <IconBan size={16} aria-hidden />
                  <Trans>Never download</Trans>
                </span>
                <ul className="ladder-never-list" aria-label={t`Never download`}>
                  {never.map(neverRow)}
                </ul>
              </>
            ) : (
              <span className="ladder-never-title">
                <IconBan size={16} aria-hidden />
                <Trans>Drop a kind here to never download it</Trans>
              </span>
            )}
          </div>
        </Reflow>
      </div>
    </div>
  )
}
