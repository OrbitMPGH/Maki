import '../../styles/settings-reading.css'
import { IconArrowDown, IconArrowLeft, IconArrowRight } from '../../lib/icons'
import type { ReaderPrefs } from '../../pages/reader/prefs'

/**
 * How a reader profile lays out pages, drawn small: one page, two, or a strip, and an arrow the way it is
 * read. The direction is the profile's, so the drawing stays as it is in a right-to-left interface.
 */
export function ProfilePage({ prefs }: { prefs: Pick<ReaderPrefs, 'mode' | 'direction'> }) {
  const strip = prefs.mode === 'vertical'
  const backwards = prefs.direction === 'rtl'
  const pages = strip ? ['', '', ''] : prefs.mode === 'double' ? (backwards ? ['2', '1'] : ['1', '2']) : ['1']
  const Arrow = strip ? IconArrowDown : backwards ? IconArrowLeft : IconArrowRight
  return (
    <span className="profile-page" data-mode={prefs.mode} dir="ltr" aria-hidden>
      <span className="profile-page-sheets">
        {pages.map((number, index) => (
          <i key={index}>{number}</i>
        ))}
      </span>
      <span className="profile-page-way">
        <Arrow size={14} />
      </span>
    </span>
  )
}
