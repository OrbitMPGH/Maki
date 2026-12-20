import { useId, type ReactNode } from 'react'
import { Collapse, UnstyledButton, VisuallyHidden } from '@mantine/core'
import { IconChevronDown } from '../../lib/icons'

export function Disclosure({ title, count, countLabel, summary, opened, onToggle, children }:  { title: ReactNode; count?: number; countLabel?: string; summary?: ReactNode; opened: boolean; onToggle: () => void; children: ReactNode }) {
  const bodyId = useId()
  return (
    <div className="disclosure" data-open={opened || undefined}>
      <UnstyledButton className="disclosure-head" aria-expanded={opened} aria-controls={bodyId} onClick={onToggle}>
        <span className="disclosure-text">
          <span className="disclosure-line">
            <span className="disclosure-title">{title}</span>
            {count != null && count > 0 && (<><span className="disclosure-count tnum" aria-hidden> {count} </span>{countLabel && <VisuallyHidden>{countLabel}</VisuallyHidden>}</>)}
          </span>
          {summary && !opened && <span className="disclosure-summary">{summary}</span>}
        </span>
        <IconChevronDown size={16} className="disclosure-chevron" aria-hidden />
      </UnstyledButton>
      <Collapse expanded={opened} id={bodyId}> <div className="disclosure-body">{children}</div> </Collapse>
    </div>
  )
}
