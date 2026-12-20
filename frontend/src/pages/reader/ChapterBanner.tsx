import { useEffect, useState } from 'react'
import { Plural } from '@lingui/react/macro'

const SHOW_MS = 2400

export default function ChapterBanner({ seriesTitle, label, pageCount, coverUrl }:  { seriesTitle: string; label: string; pageCount: number; coverUrl?: string | null }) {
  const [done, setDone] = useState(false)
  const [coverFailed, setCoverFailed] = useState(false)
  useEffect(() => { const timer = setTimeout(() => setDone(true), SHOW_MS); return () => clearTimeout(timer) }, [])
  if (done) return null
  return (
    <div className="reader-card reader-chapter-banner" role="status" aria-live="polite">
      {coverUrl && !coverFailed && (<img className="reader-card-cover" src={coverUrl} alt="" onError={() => setCoverFailed(true)} />)}
      <div className="reader-card-text">
        <span className="reader-card-eyebrow">{seriesTitle}</span>
        <span className="reader-card-title" data-wrap> {label} </span>
        <span className="reader-card-meta"><Plural value={pageCount} one="# page" other="# pages" /></span>
      </div>
    </div>
  )
}
