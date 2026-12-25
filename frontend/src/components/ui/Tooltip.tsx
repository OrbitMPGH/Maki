import { cloneElement, useId, useLayoutEffect, useRef } from 'react'
import type { ReactElement, ReactNode, Ref } from 'react'
import { getRefProp } from '@mantine/core'
import { useMergedRef } from '@mantine/hooks'
import { TIP_KEY_ATTR, tipStore, type TipSide } from './tipStore'

export interface TooltipProps {
  /** Tip body, or a factory called only when the tip shows. Empty means no tip. */
  label: ReactNode | (() => ReactNode)
  children: ReactElement
  disabled?: boolean
  /** Preferred side; the tip flips when there is no room. Default `top`. */
  position?: TipSide
  /** Wrap width. Default 260px. */
  maw?: number | string
  /** Ms under the pointer before the first tip shows. Moving on from another open tip skips it. */
  openDelay?: number
  /** Default: hover and keyboard focus; a tap only on a badge or a disabled control. */
  events?: { hover?: boolean; focus?: boolean; touch?: boolean }
  /** Controlled: show the tip now, whatever the pointer does, until it turns false. */
  opened?: boolean
  /** Set by HoverTooltip, whose target describes itself with hidden text from the first render. */
  describedAtRest?: boolean
}

type ChildProps = { ref?: Ref<HTMLElement>; className?: string } & Record<string, unknown>

const isEmpty = (label: TooltipProps['label']) => label === null || label === undefined || label === false || label === ''

/**
 * The app's one tooltip. It mounts nothing per target: it marks its child's node with a key and
 * registers the label, and the single bubble in TipLayer shows it on hover, focus or tap, moving
 * and resizing from whatever tip was open before. So there is never more than one on screen.
 *
 * Handlers and a class a parent target passes through it (Popover.Target, Menu.Target) reach the
 * child, as they did through Mantine's Tooltip.
 */
// Typed without an index signature, so a leftover Mantine prop (`w`, `withArrow`) fails to compile
// rather than doing nothing; what a parent target injects arrives at runtime all the same.
export function Tooltip(props: TooltipProps & { ref?: Ref<HTMLElement> }) {
  const { label, children, disabled, position, maw, openDelay, events, opened, describedAtRest, ref: outerRef, ...rest } = props as TooltipProps &
    Record<string, unknown>

  const key = useId()
  const node = useRef<HTMLElement | null>(null)
  const ref = useMergedRef(node, getRefProp(children) as Ref<HTMLElement> | undefined, outerRef as Ref<HTMLElement> | undefined)
  const off = !!disabled || isEmpty(label)

  // Every render: the entry always holds the latest label, so an open tip updates in place.
  useLayoutEffect(() => {
    const el = node.current
    if (off || !el) {
      el?.removeAttribute(TIP_KEY_ATTR)
      tipStore.delete(key)
      return
    }
    el.setAttribute(TIP_KEY_ATTR, key)
    tipStore.set(key, {
      label,
      hover: events?.hover ?? true,
      focus: events?.focus ?? true,
      touch: events?.touch ?? 'auto',
      openDelay: openDelay ?? 0,
      side: position ?? 'top',
      maxWidth: maw,
      describedAtRest: !!describedAtRest,
    })
  })
  useLayoutEffect(() => () => tipStore.delete(key), [key])

  const forced = !!opened && !off
  useLayoutEffect(() => {
    if (!forced || !node.current) return
    tipStore.force(key, node.current)
    return () => tipStore.release(key)
  }, [forced, key])

  const child = children as ReactElement<ChildProps>
  return cloneElement(child, { ...passThrough(rest, child.props), ref })
}

/**
 * What a parent target hands the Tooltip goes on to the child the way Mantine's Tooltip passed it:
 * event handlers (chained with the child's own) and the class. Anything else, such as the id and
 * aria props Popover.Target adds, stays off the child as before; passing the id on would name a
 * popover after its trigger.
 */
function passThrough(outer: Record<string, unknown>, own: ChildProps): Record<string, unknown> {
  const merged: Record<string, unknown> = {}
  for (const [name, value] of Object.entries(outer)) {
    const mine = own[name]
    if (typeof value === 'function' && /^on[A-Z]/.test(name)) {
      merged[name] =
        typeof mine === 'function'
          ? (...args: unknown[]) => {
              ;(mine as (...a: unknown[]) => void)(...args)
              ;(value as (...a: unknown[]) => void)(...args)
            }
          : value
    } else if (name === 'className' && value) {
      merged[name] = [value, own.className].filter(Boolean).join(' ')
    }
  }
  return merged
}
