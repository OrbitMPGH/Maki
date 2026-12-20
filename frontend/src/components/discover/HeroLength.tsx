import type { ReactNode } from 'react'
import { plural } from '@lingui/core/macro'
import { useLingui } from '@lingui/react/macro'
import { IconStack } from '../../lib/icons'
import { MetaList } from '../ui/MetaList'

function emphasize(text: string, counts: { value: string; volume?: boolean }[]): ReactNode[] {
  const out: ReactNode[] = []
  let rest = text
  for (const { value, volume } of counts) {
    const at = rest.indexOf(value)
    if (at < 0) continue
    if (at > 0) out.push(rest.slice(0, at))
    out.push(<b key={out.length} data-volume={volume || undefined}> {value} </b>)
    rest = rest.slice(at + value.length)
  }
  if (rest) out.push(rest)
  return out
}

export function HeroLength({ chapters, volumes, completed, extra }:  { chapters: number | null; volumes: number | null; completed: boolean; extra?: ReactNode }) {
  const { t, i18n } = useLingui()
  const chapterCount = chapters != null ? { value: i18n.number(chapters) } : null
  const volumeCount = volumes != null ? { value: i18n.number(volumes), volume: volumes !== chapters } : null
  let figure: ReactNode = null
  if (completed && chapters === 1 && (volumes == null || volumes === 1)) { figure = t`One-shot` } else if (chapters != null && volumes != null) {
    figure = emphasize(t`${plural(chapters, { one: '# chapter', other: '# chapters' })} in ${plural(volumes, { one: '# volume', other: '# volumes' })}`, [chapterCount!, volumeCount!],)
  } else if (chapters != null) { figure = emphasize(plural(chapters, { one: '# chapter', other: '# chapters' }), [chapterCount!]) } else if (volumes != null) { figure = emphasize(plural(volumes, { one: '# volume', other: '# volumes' }), [volumeCount!]) }
  if (figure == null) return null
  return <div className="hero-length"> <MetaList items={[<span key="figure" className="hero-length-figure"> <IconStack size={16} /> <span>{figure}</span> </span>, extra]} /> </div>
}
