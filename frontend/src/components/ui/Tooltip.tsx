import { cloneElement, useId, useLayoutEffect, useRef } from 'react'
import type { ReactElement, ReactNode, Ref } from 'react'
import { getRefProp } from '@mantine/core'
import { useMergedRef } from '@mantine/hooks'
import { TIP_KEY_ATTR, tipStore, type TipSide } from './tipStore'

export interface TooltipProps {
  label: ReactNode | (() => ReactNode); children: ReactElement; disabled?: boolean; position?: TipSide; maw?: number | string;
  openDelay?: number; events?: { hover?: boolean; focus?: boolean; touch?: boolean }; opened?: boolean; describedAtRest?: boolean;
}
type ChildProps = { ref?: Ref<HTMLElement>; className?: string } & Record<string, unknown>
const isEmpty = (label: TooltipProps['label']) => label === null || label === undefined || label === false || label === ''

export function Tooltip(props: TooltipProps & { ref?: Ref<HTMLElement> }) {
  const { label, children, disabled, position, maw, openDelay, events, opened, describedAtRest, ref: outerRef, ...rest } = props as TooltipProps & Record<string, unknown>
  const key = useId()
  const node = useRef<HTMLElement | null>(null)
  const ref = useMergedRef(node, getRefProp(children) as Ref<HTMLElement> | undefined, outerRef as Ref<HTMLElement> | undefined)
  const off = !!disabled || isEmpty(label)
  useLayoutEffect(() => {
    const el = node.current
    if (off || !el) { el?.removeAttribute(TIP_KEY_ATTR); tipStore.delete(key); return }
    el.setAttribute(TIP_KEY_ATTR, key)
    tipStore.set(key, {
      label, hover: events?.hover ?? true, focus: events?.focus ?? true, touch: events?.touch ?? 'auto', openDelay: openDelay ?? 0,
      side: position ?? 'top', maxWidth: maw, describedAtRest: !!describedAtRest,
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

function passThrough(outer: Record<string, unknown>, own: ChildProps): Record<string, unknown> {
  const merged: Record<string, unknown> = {}
  for (const [name, value] of Object.entries(outer)) {
    const mine = own[name]
    if (typeof value === 'function' && /^on[A-Z]/.test(name)) {
      merged[name] =
        typeof mine === 'function'
          ? (...args: unknown[]) => {
              ;(mine as (...a: unknown[]) => void)(...args);(value as (...a: unknown[]) => void)(...args)
            }
          : value
    } else if (name === 'className' && value) { merged[name] = [value, own.className].filter(Boolean).join(' ') }
  }
  return merged
}
