import '../../styles/needs-you.css'
import { useState, type ReactNode } from 'react'
import { useLingui } from '@lingui/react/macro'
import { Link } from 'react-router-dom'
import { useNeedsYouSummary, type NeedsYouEntry } from '../../api/needsYou'
import { IconAlertTriangle } from '../../lib/icons'
import { useLastExit } from '../../lib/reflow'
import { areaPage, describeNeedsYou } from './describe'
import { useNeedsYouWords } from './useNeedsYouWords'

/** The top bar's word for the worst thing. Nothing when nothing is stuck. */
export function NeedsYouPill(): ReactNode {
  const worst = useNeedsYouSummary().data?.worst ?? null
  // Keeps its words for as long as it takes to fade.
  const [last, setLast] = useState<NeedsYouEntry | null>(worst)
  if (worst && worst !== last) setLast(worst)
  const present = useLastExit(worst ? 1 : 0, true)
  const entry = worst ?? last
  if (!present || !entry) return null
  return <Pill entry={entry} leaving={!worst} />
}

function Pill({ entry, leaving }: { entry: NeedsYouEntry; leaving: boolean }) {
  const { t } = useLingui()
  const words = useNeedsYouWords()
  const { short, title, tone } = describeNeedsYou(entry, words)
  return (
    <Link
      to={areaPage(entry.area, words.admin) ?? '/notifications'}
      className={leaving ? 'needs-pill mv-fade-out' : 'needs-pill mv-fade'}
      data-tone={tone}
      data-tip={title}
      aria-label={t`${short}: ${title}`}
    >
      <IconAlertTriangle size={18} aria-hidden />
      <span className="needs-pill-text" aria-hidden>
        {short}
      </span>
    </Link>
  )
}
