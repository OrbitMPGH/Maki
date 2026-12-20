import type { AriaAttributes, CSSProperties, MouseEventHandler, ReactNode } from 'react'
import { Link } from 'react-router-dom'
import { formatNumber } from '../../format'

export interface TagChipProps {
  children: ReactNode; dot?: string; active?: boolean; onClick?: MouseEventHandler<HTMLButtonElement>; href?: string; size?: 'sm' | 'md';
  count?: number; className?: string; title?: string; style?: CSSProperties;
}

export function TagChip({ children, dot, active, onClick, href, size = 'md', count, className, ...rest }: TagChipProps & Pick<AriaAttributes, 'aria-label' | 'aria-pressed' | 'aria-current'>) {
  const cls = className ? `tag-chip ${className}` : 'tag-chip'
  const inner = (
    <>
      {dot && <span className="tag-dot" style={{ '--bucket': dot } as CSSProperties} />}
      <span className="tag-chip-body"> {children} {count != null && <span className="tag-chip-count tnum">{formatNumber(count)}</span>} </span>
    </>
  )
  const shared = { className: cls, 'data-active': active || undefined, 'data-size': size === 'sm' ? 'sm' : undefined, ...rest }
  if (href) { return <Link to={href} data-interactive {...shared}> {inner} </Link> }
  if (onClick) { return <button type="button" onClick={onClick} aria-pressed={active === undefined ? undefined : active} data-interactive {...shared}>{inner}</button> }
  return <span {...shared}>{inner}</span>
}

export function TagChips({ children, className, style }:  { children: ReactNode; className?: string; style?: CSSProperties }) { return (<div className={className ? `tag-chips ${className}` : 'tag-chips'} style={style}> {children} </div>) }
