import { cloneElement, useId } from 'react'
import type { ReactElement, ReactNode } from 'react'
import { Tooltip, type TooltipProps } from '../ui/Tooltip'

type HoverTooltipProps = Omit<TooltipProps, 'describedAtRest' | 'children'> & {
  /** Plain-text description for screen readers when `label` is a lazy factory. */
  accessibleLabel?: string
  children: ReactElement<{ 'aria-describedby'?: string }>
}

/**
 * A Tooltip whose target is described by hidden text from the first render, so a screen reader
 * hears it without the tip having to open. Used in the chapter table, where the tip explains a
 * badge a screen reader user would otherwise reach with no context.
 */
export function HoverTooltip({ children, accessibleLabel, ...props }: HoverTooltipProps) {
  const tipId = useId()
  const describedBy = children.props['aria-describedby']
  const hiddenText: ReactNode = accessibleLabel ?? (typeof props.label === 'function' ? undefined : props.label)
  const described = !props.disabled && hiddenText !== undefined && hiddenText !== null && hiddenText !== ''
  const target = described ? cloneElement(children, { 'aria-describedby': [describedBy, tipId].filter(Boolean).join(' ') }) : children
  return (
    <>
      <Tooltip {...props} describedAtRest={described}>
        {target}
      </Tooltip>
      {described && (
        <span id={tipId} hidden>
          {hiddenText}
        </span>
      )}
    </>
  )
}
