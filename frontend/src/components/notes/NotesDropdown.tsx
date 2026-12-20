import '../../styles/notes.css'
import { useEffect, useMemo, useRef, type ComponentProps, type ReactNode } from 'react'
import { CloseButton, Popover } from '@mantine/core'
import { useLingui } from '@lingui/react/macro'
import { reduceMotion } from '../../lib/a11yPrefs'
import { DUR, pacedMs } from '../../lib/motion'
import { useLinger } from '../../pages/reader/useLinger'
import { NotesPanelBody } from './NotesPanel'
import { NoteDialogLayerContext } from './noteDialogLayer'

type BodyProps = Omit<ComponentProps<typeof NotesPanelBody>, 'takeFocus'>

function Head({ title, extra, onClose }: { title: string; extra?: ReactNode; onClose: () => void }) {
  const { t } = useLingui()
  return (
    <div className="notes-dropdown-head">
      <span className="notes-dropdown-title">{title}</span>
      {extra}
      <CloseButton size="sm" className="notes-close" aria-label={t`Close notes`} onClick={onClose} />
    </div>
  )
}

export function NotesDropdown({ opened, onClose, title, headerExtra, zIndex, ...body }: BodyProps &  { opened: boolean; onClose: () => void; title: string; headerExtra?: ReactNode; zIndex?: number }) {
  const section = useRef<HTMLElement>(null)
  const mounted = useLinger(opened, reduceMotion() ? 0 : pacedMs(DUR.fast))
  const layer = useMemo(() => ({ zIndex: zIndex === undefined ? undefined : zIndex + 1 }), [zIndex])
  useEffect(() => {
    if (!opened) return
    const opener = document.activeElement as HTMLElement | null
    const container = section.current
    return () => {
      const active = document.activeElement
      if (active instanceof HTMLElement && container?.contains(active)) {
        if (opener?.isConnected) opener.focus()
        else active.blur()
      }
    }
  }, [opened])
  if (!mounted) return null
  return (
    <section
      ref={section} className="notes-dropdown notes-dropdown-fixed notes-surface" data-leaving={!opened || undefined} role={opened ? 'dialog' : undefined}
      aria-label={opened ? title : undefined} aria-hidden={!opened || undefined} inert={!opened || undefined} style={{ zIndex }}
    >
      <Head title={title} extra={headerExtra} onClose={onClose} />
      <NoteDialogLayerContext.Provider value={layer}><NotesPanelBody {...body} takeFocus={opened} /></NoteDialogLayerContext.Provider>
    </section>
  )
}

export function ChapterNotesDropdown({ chapterId, seriesId, chapterLabel, spoilerGuard, onClose }:  { chapterId: number; seriesId: number; chapterLabel: string; spoilerGuard: boolean; onClose: () => void }) {
  const { t } = useLingui()
  return (
    <Popover.Dropdown className="notes-dropdown notes-surface" p={0}>
      <Head title={t`Notes, ${chapterLabel}`} onClose={onClose} />
      <NotesPanelBody chapterId={chapterId} seriesId={seriesId} spoilerGuard={spoilerGuard} />
    </Popover.Dropdown>
  )
}
