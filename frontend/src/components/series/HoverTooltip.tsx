import { cloneElement, useEffect, useId, useRef, useState } from 'react'
import type { FocusEvent as ReactFocusEvent, PointerEvent as ReactPointerEvent, ReactElement, Ref } from 'react'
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
 * control. Escape closes it.
 *
 * The Tooltip anchors to the target through `target` and renders beside it, so mounting it never
 * replaces the target's DOM node: a keyboard user keeps focus, and the hover never loses its
 * pointerleave to a removed node. A tip opened by the mouse still closes when a pointer move or a
 * scroll finds the pointer outside the target, which covers a leave the browser never reports.
 */
export function HoverTooltip({ children, disabled, ...props }: TooltipProps & { children: ReactElement<ChildProps> }) {
  const [mounted, setMounted] = useState(false)
  const [openedBy, setOpenedBy] = useState<OpenedBy | null>(null)
  const targetRef = useRef<HTMLElement>(null)
  const pointer = useRef({ x: 0, y: 0 })
  const ref = useMergedRef(targetRef, getRefProp(children) as Ref<HTMLElement> | undefined)
  const tipId = useId()
  const describedBy = children.props['aria-describedby']

  const open = (by: OpenedBy) => {
    setMounted(true)
    setOpenedBy(by)
  }

  useEffect(() => {
    if (!openedBy) return
    const close = () => setOpenedBy(null)
    closeOpenTooltip?.()
    closeOpenTooltip = close
    const outside = (node: Node | null) => !node || !targetRef.current?.contains(node)
    const onKey = (event: KeyboardEvent) => {
      if (event.key !== 'Escape') return
      event.stopPropagation()
      close()
    }
    const onMove = (event: PointerEvent) => {
      pointer.current = { x: event.clientX, y: event.clientY }
      if (outside(event.target as Node)) close()
    }
    const onScroll = () => {
      if (openedBy === 'touch' || outside(document.elementFromPoint(pointer.current.x, pointer.current.y))) close()
    }
    const onDown = (event: PointerEvent) => {
      if (outside(event.target as Node)) close()
    }
    document.addEventListener('keydown', onKey, { capture: true })
    if (openedBy === 'mouse') {
      document.addEventListener('pointermove', onMove, { capture: true, passive: true })
      document.documentElement.addEventListener('pointerleave', close)
    }
    if (openedBy !== 'focus') document.addEventListener('scroll', onScroll, { capture: true, passive: true })
    if (openedBy === 'touch') document.addEventListener('pointerdown', onDown, { capture: true, passive: true })
    return () => {
      if (closeOpenTooltip === close) closeOpenTooltip = null
      document.removeEventListener('keydown', onKey, { capture: true })
      document.removeEventListener('pointermove', onMove, { capture: true })
      document.removeEventListener('scroll', onScroll, { capture: true })
      document.removeEventListener('pointerdown', onDown, { capture: true })
      document.documentElement.removeEventListener('pointerleave', close)
    }
  }, [openedBy])

  const target = cloneElement(children, {
    ref,
    'aria-describedby': openedBy ? [describedBy, tipId].filter(Boolean).join(' ') : describedBy,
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
    onPointerLeave: (event: ReactPointerEvent<HTMLElement>) => {
      children.props.onPointerLeave?.(event)
      if (openedBy === 'mouse') setOpenedBy(null)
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
      {mounted && !disabled && <Tooltip {...props} id={tipId} target={targetRef} opened={openedBy !== null} />}
    </>
  )
}
