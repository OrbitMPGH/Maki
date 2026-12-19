import type { ReactNode } from 'react'
import type { Icon } from '../../lib/icons'
import { SectionHeader } from '../../components/ui/SectionHeader'
import { sectionElementId, type StatsSectionKey } from './sectionList'

export function StatsSection({
  sectionKey,
  icon,
  title,
  scope,
  insight,
  stale = false,
  children,
}: {
  sectionKey: StatsSectionKey
  icon: Icon
  title: string
  scope?: string
  insight?: ReactNode
  stale?: boolean
  children: ReactNode
}) {
  return (
    <section
      id={sectionElementId(sectionKey)}
      className="stats-section"
      aria-label={title}
      data-stale={stale || undefined}
      aria-busy={stale || undefined}
    >
      <SectionHeader icon={icon} title={title} action={scope ? <span className="stats-scope">{scope}</span> : undefined} />
      {insight && <StatsInsight>{insight}</StatsInsight>}
      {children}
    </section>
  )
}

export function StatsInsight({ children }: { children: ReactNode }) {
  return <div className="stats-insight">{children}</div>
}
