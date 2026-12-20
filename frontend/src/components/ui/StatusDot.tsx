import type { ComponentPropsWithRef, CSSProperties } from 'react'

export function StatusDot({ tone, live, style, ...rest }: ComponentPropsWithRef<'span'> & { tone: string; live?: boolean }) {
  return <span {...rest} className="status-dot" data-tone={tone} data-live={live || undefined} style={{ ...style, '--dot': `var(--${tone})` } as CSSProperties} />
}
