import { cloneElement, useId } from 'react'
import type { ReactElement, ReactNode } from 'react'
import { Tooltip, type TooltipProps } from '../ui/Tooltip'

type HoverTooltipProps = Omit<TooltipProps, 'describedAtRest' | 'children'> & {
  accessibleLabel?: string
  children: ReactElement<{ 'aria-describedby'?: string }>
}

/** Tooltip whose target carries hidden description text at rest for screen readers. */
export function HoverTooltip({ children, accessibleLabel, ...props }: HoverTooltipProps) {
  const tipId = useId()
  const hiddenText: ReactNode = accessibleLabel ?? (typeof props.label === 'function' ? undefined : props.label)
  const described = !props.disabled && hiddenText !== undefined && hiddenText !== null && hiddenText !== ''
  const target = described
    ? cloneElement(children, { 'aria-describedby': [children.props['aria-describedby'], tipId].filter(Boolean).join(' ') })
    : children
  return (
    <>
      <Tooltip {...props} describedAtRest={described}>{target}</Tooltip>
      {described && <span id={tipId} hidden>{hiddenText}</span>}
    </>
  )
}
