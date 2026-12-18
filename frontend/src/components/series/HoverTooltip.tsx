import { cloneElement, useEffect, useId, useRef, useState } from 'react'
import type { FocusEvent as ReactFocusEvent, PointerEvent as ReactPointerEvent, ReactElement, ReactNode, Ref } from 'react'
import { Tooltip, getRefProp, type TooltipProps } from '@mantine/core'
import { useMergedRef } from '@mantine/hooks'

type ChildProps = {
  ref?: Ref<HTMLElement>
  onPointerOver?: (event: ReactPointerEvent<HTMLElement>) => void
  onPointerLeave?: (event: ReactPointerEvent<HTMLElement>) => void
  onFocus?: (event: ReactFocusEvent<HTMLElement>) => void
  onBlur?: (event: ReactFocusEvent<HTMLElement>) => void
  'aria-describedby'?: string
}

type OpenedBy = 'mouse' | 'touch' | 'focus'

/** How long a tip opened by the mouse waits once the pointer leaves, so it can cross onto the bubble. */
const LEAVE_GRACE_MS = 150

/** Matches the TipLayer bubble, so both kinds of tip wrap at the same width. */
const TIP_MAX_WIDTH = 260

/** Closes whichever HoverTooltip is open, so a new one never joins it on screen. */
let closeOpenTooltip: (() => void) | null = null

/** A tap on a working control should run it, not raise a tip; badges and disabled controls have nothing else to do. */
const CONTROL = 'button, a[href], input, select, textarea, [role="button"], [role="switch"]'
function tapShowsTip(node: HTMLElement) {
  const control = node.matches(CONTROL) ? node : node.querySelector(CONTROL)
  return !control || control.matches(':disabled, [aria-disabled="true"], [data-disabled]')
}

/**
 * A Mantine Tooltip that mounts the first time someone reaches its target. Every mounted Tooltip
 * sets up its own floating state, and the chapter table renders several per row on pages hundreds
 * of rows long, where they were a fifth of the render. It opens on mouse hover, on keyboard focus
 * (`:focus-visible`, so a click does not), and on a tap when the target is a badge or a disabled
 * control. Escape closes it, and the pointer can rest on the bubble (WCAG 1.4.13) while a click on it still
 * reaches what is underneath. Like the TipLayer it has an arrow and wraps at 260px unless the call
 * site says otherwise.
 *
 * The text is also in a hidden element the target is described by from the first render, so a
 * screen reader hears it without the tip having to open. The Tooltip anchors to the target
 * through `target` and renders beside it, so mounting it never replaces the target's DOM node: a
 * keyboard user keeps focus, and the hover never loses its pointerleave to a removed node.
 */
type HoverTooltipProps = Omit<TooltipProps, 'label' | 'children'> & {
  /** Tooltip body, or a factory evaluated only once the tooltip is opened so rich subtrees stay unmounted at rest. */
  label: ReactNode | (() => ReactNode)
  /** Plain-text description for screen readers when `label` is a lazy factory. */
  accessibleLabel?: string
  children: ReactElement<ChildProps>
}

export function HoverTooltip({ children, disabled, label, accessibleLabel, ...props }: HoverTooltipProps) {
  const [mounted, setMounted] = useState(false)
  const [openedBy, setOpenedBy] = useState<OpenedBy | null>(null)
  const targetRef = useRef<HTMLElement>(null)
  const pointer = useRef({ x: 0, y: 0 })
  const ref = useMergedRef(targetRef, getRefProp(children) as Ref<HTMLElement> | undefined)
  const tipId = useId()
  const describedBy = children.props['aria-describedby']
  const hiddenText = accessibleLabel ?? (typeof label === 'function' ? undefined : label)
  const hasHiddenDescription = !disabled && hiddenText !== undefined && hiddenText !== null && hiddenText !== ''

  const open = (by: OpenedBy) => {
    if (disabled) return
    setMounted(true)
    setOpenedBy(by)
  }

  useEffect(() => {
    if (!openedBy) return
    let leaveTimer: number | undefined
    const close = () => setOpenedBy(null)
    closeOpenTooltip?.()
    closeOpenTooltip = close
    // The bubble lets clicks through to what is under it, so resting on it is a hit test on its box.
    const onTip = (node: Node | null, x: number, y: number) => {
      if (node && targetRef.current?.contains(node)) return true
      const b = document.querySelector(`[data-hover-tip="${CSS.escape(tipId)}"]`)?.getBoundingClientRect()
      return !!b && x >= b.left && x <= b.right && y >= b.top && y <= b.bottom
    }
    const onKey = (event: KeyboardEvent) => {
      if (event.key !== 'Escape') return
      event.stopPropagation()
      close()
    }
    const onMove = (event: PointerEvent) => {
      pointer.current = { x: event.clientX, y: event.clientY }
      window.clearTimeout(leaveTimer)
      if (!onTip(event.target as Node, event.clientX, event.clientY)) leaveTimer = window.setTimeout(close, LEAVE_GRACE_MS)
    }
    const onScroll = () => {
      const { x, y } = pointer.current
      if (openedBy === 'touch' || !onTip(document.elementFromPoint(x, y), x, y)) close()
    }
    const onDown = (event: PointerEvent) => {
      if (!onTip(event.target as Node, event.clientX, event.clientY)) close()
    }
    document.addEventListener('keydown', onKey, { capture: true })
    if (openedBy === 'mouse') {
      document.addEventListener('pointermove', onMove, { capture: true, passive: true })
      document.documentElement.addEventListener('pointerleave', close)
    }
    if (openedBy !== 'focus') document.addEventListener('scroll', onScroll, { capture: true, passive: true })
    if (openedBy === 'touch') document.addEventListener('pointerdown', onDown, { capture: true, passive: true })
    return () => {
      window.clearTimeout(leaveTimer)
      if (closeOpenTooltip === close) closeOpenTooltip = null
      document.removeEventListener('keydown', onKey, { capture: true })
      document.removeEventListener('pointermove', onMove, { capture: true })
      document.removeEventListener('scroll', onScroll, { capture: true })
      document.removeEventListener('pointerdown', onDown, { capture: true })
      document.documentElement.removeEventListener('pointerleave', close)
    }
  }, [openedBy, tipId])

  const target = cloneElement(children, {
    ref,
    'aria-describedby': hasHiddenDescription ? [describedBy, tipId].filter(Boolean).join(' ') : describedBy,
    onPointerOver: (event: ReactPointerEvent<HTMLElement>) => {
      children.props.onPointerOver?.(event)
      if (openedBy) return
      if (event.pointerType === 'mouse') {
        pointer.current = { x: event.clientX, y: event.clientY }
        open('mouse')
      } else if (tapShowsTip(event.currentTarget)) {
        open('touch')
      }
    },
    onFocus: (event: ReactFocusEvent<HTMLElement>) => {
      children.props.onFocus?.(event)
      if (!openedBy && event.currentTarget.matches(':focus-visible')) open('focus')
    },
    onBlur: (event: ReactFocusEvent<HTMLElement>) => {
      children.props.onBlur?.(event)
      if (openedBy === 'focus') setOpenedBy(null)
    },
  })
  return (
    <>
      {target}
      {hasHiddenDescription && (
        <span id={tipId} hidden>
          {hiddenText}
        </span>
      )}
      {mounted && !disabled && (
        <Tooltip
          withArrow
          multiline
          {...(props.w == null && props.maw == null ? { maw: TIP_MAX_WIDTH } : null)}
          {...props}
          label={typeof label === 'function' ? label() : label}
          data-hover-tip={tipId}
          target={targetRef}
          opened={openedBy !== null}
        />
      )}
    </>
  )
}
