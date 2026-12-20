import { useEffect, useId, useRef, useState, type ComponentType, type KeyboardEvent, type ReactNode, type Ref } from 'react'
import { UnstyledButton, VisuallyHidden } from '@mantine/core'
import { useLingui } from '@lingui/react/macro'
import { IconArrowLeft, IconCheck, IconChevronRight } from '../../lib/icons'

type IconComponent = ComponentType<{ size?: number; className?: string; 'aria-hidden'?: boolean }>

export function DrillRow({ icon: Icon, label, value, active, chevron = true, disabled, onClick, ref, ...attrs }:  {
  icon: IconComponent; label: ReactNode; value?: ReactNode; active?: boolean; chevron?: boolean; disabled?: boolean; onClick: () => void;
  ref?: Ref<HTMLButtonElement>; id?: string; 'data-new-control'?: string;
}) {
  return (
    <UnstyledButton ref={ref} className="drill-row" onClick={onClick} disabled={disabled} {...attrs}>
      <Icon size={16} className="drill-row-icon" aria-hidden />
      <span className="drill-row-label">{label}</span>
      {value != null && (<span className="drill-row-value" data-active={active || undefined}> {value} </span>)}
      {chevron && <IconChevronRight size={16} className="drill-row-chevron" aria-hidden />}
    </UnstyledButton>
  )
}

export function DrillBack({ title, onBack, ref, className = 'drill-panel-back' }:  { title: ReactNode; onBack: () => void; ref?: Ref<HTMLButtonElement>; className?: string }) {
  const { t } = useLingui()
  return (
    <UnstyledButton ref={ref} className={`drill-back ${className}`} onClick={onBack}>
      <span className="drill-back-icon" aria-hidden> <IconArrowLeft size={16} /> </span>
      <VisuallyHidden>{t`Back`}</VisuallyHidden>
      <span>{title}</span>
    </UnstyledButton>
  )
}
export interface DrillChoice { value: string; label: ReactNode; hint?: ReactNode; disabled?: boolean }

export function DrillChoices({ label, heading, value, options, onPick }:  { label: string; heading?: ReactNode; value: string; options: DrillChoice[]; onPick: (value: string) => void }) {
  const headingId = useId()
  const enabled = options.filter((o) => !o.disabled)
  const tabStop = enabled.some((o) => o.value === value) ? value : enabled[0]?.value
  const onKeyDown = (event: KeyboardEvent<HTMLDivElement>) => {
    const step = { ArrowDown: 1, ArrowRight: 1, ArrowUp: -1, ArrowLeft: -1 }[event.key]
    const edge = event.key === 'Home' ? 0 : event.key === 'End' ? enabled.length - 1 : undefined
    if (step === undefined && edge === undefined) return
    event.preventDefault()
    const at = enabled.findIndex((o) => o.value === (event.target as HTMLElement).dataset.value)
    const next = enabled[edge ?? (at + step! + enabled.length) % enabled.length]
    if (!next) return
    event.currentTarget.querySelector<HTMLElement>(`[data-value="${CSS.escape(next.value)}"]`)?.focus()
    onPick(next.value)
  }
  return (
    <div role="radiogroup" aria-label={heading ? undefined : label} aria-labelledby={heading ? headingId : undefined} className="drill-choices" onKeyDown={onKeyDown}>
      {heading && (<div id={headingId} className="drill-choices-heading"> {heading} </div>)}
      {options.map((o) => {
        const checked = o.value === value
        return (
          <UnstyledButton
            key={o.value} role="radio" aria-checked={checked} data-checked={checked || undefined} data-value={o.value}
            tabIndex={o.value === tabStop ? 0 : -1} disabled={o.disabled} className="drill-choice" onClick={() => onPick(o.value)}
          >
            <span className="drill-choice-check" aria-hidden> {checked && <IconCheck size={16} />} </span>
            <span className="drill-choice-text"><span className="drill-choice-label">{o.label}</span>{o.hint && <span className="drill-choice-hint">{o.hint}</span>}</span>
          </UnstyledButton>
        )
      })}
    </div>
  )
}

export function DrillField({ icon: Icon, title, help, children }:  { icon?: IconComponent; title: ReactNode; help?: ReactNode; children: ReactNode }) {
  return (
    <div className="drill-field">
      <div className="drill-field-title" aria-hidden> {Icon && <Icon size={16} />} <span>{title}</span> </div>
      {children}
      {help && <div className="drill-field-help">{help}</div>}
    </div>
  )
}

export function useDrillPages<P extends string>(root: P, parents: Record<P, P>) {
  const [page, setPage] = useState<P>(root)
  const from = useRef<P | null>(null)
  const backRef = useRef<HTMLButtonElement>(null)
  const rows = useRef<Partial<Record<P, HTMLButtonElement | null>>>({})
  const depthOf = (p: P): number => (p === root ? 0 : 1 + depthOf(parents[p]))
  useEffect(() => {
    const came = from.current
    if (came === null) return
    if (depthOf(page) > depthOf(came)) backRef.current?.focus({ preventScroll: true })
    else rows.current[came]?.focus({ preventScroll: true })
    // depthOf is derived from props that never change for a panel.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [page])
  return {
    page, depth: depthOf(page), open: (to: P) => { from.current = page; setPage(to) }, back: () => { from.current = page; setPage(parents[page]) },
    reset: () => { from.current = null; setPage(root) }, backRef, rowRef: (p: P) => (node: HTMLButtonElement | null) => { rows.current[p] = node },
  }
}
