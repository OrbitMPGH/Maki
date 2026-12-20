import { createContext, useContext } from 'react'
import { Title } from '@mantine/core'
import type { Icon } from '../../lib/icons'
import { formatNumber } from '../../format'

export const SectionTagContext = createContext<string | null>(null)

export function SectionHeader({ icon: SectionIcon, title, count, action, chevron }:  { icon: Icon; title: string; count?: number; action?: React.ReactNode; chevron?: boolean }) {
  const tag = useContext(SectionTagContext)
  return (
    <div className="section-header">
      <span className="section-header-lead">
        <span className="section-header-icon" aria-hidden> <SectionIcon size={21} /> </span>
        <Title order={2} className="section-header-title"> {title} </Title>
        {count != null && <span className="section-header-count tnum">{formatNumber(count)}</span>}
        {tag && <span className="section-header-tag">{tag}</span>}
      </span>
      <span className="section-header-rule" aria-hidden />
      <div className="section-header-end">
        <div className="section-header-arrows" />
        {action && (<div className="section-header-action" data-chevron={chevron || undefined}> {action} </div>)}
      </div>
    </div>
  )
}
