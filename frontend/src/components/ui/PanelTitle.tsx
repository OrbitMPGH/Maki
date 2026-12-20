import type { ReactNode } from 'react'
import type { Icon } from '../../lib/icons'

export function PanelTitle({ icon: TitleIcon, order = 3, className, children }:  { icon?: Icon; order?: 2 | 3 | 4; className?: string; children: ReactNode }) {
  const Heading = `h${order}` as const
  return <Heading className={className ? `panel-title ${className}` : 'panel-title'}>{TitleIcon && <TitleIcon size={16} className="panel-title-icon" aria-hidden />} {children}</Heading>
}
