import { useEffect, useRef, useState } from 'react'
import { Button, TextInput } from '@mantine/core'
import { IconBookmark, IconBookmarkFilled } from '../../lib/icons'
import { Trans, useLingui } from '@lingui/react/macro'
import { useShortlist, useUpdateShortlistNote, type ShortlistSource } from '../../api/shortlist'
import { reduceMotion } from '../../lib/a11yPrefs'
import { DUR, pacedMs } from '../../lib/motion'
import { useShortlistToggle } from './shortlistActions'

/**
 * Keeps a title for later without adding it. Pressed, it reads "Shortlisted" with the filled
 * bookmark; pressing it again removes the title, with an Undo toast.
 */
export function ShortlistButton({
  providerId,
  title,
  cover,
  source,
  compact = false,
  inline = false,
}: {
  providerId: string
  title: string
  /** Shown on the Undo toast when the title is taken off again. */
  cover?: string | null
  source?: ShortlistSource
  /** The quiet footer variant: no border until pressed, sized to its label. */
  compact?: boolean
  /** The full-size button sized to its label, for a row of buttons rather than a stacked panel. */
  inline?: boolean
}) {
  const { saved, usable, toggle } = useShortlistToggle(providerId, title, source, cover)
  const [pop, setPop] = useState<{ id: string; tick: number }>({ id: providerId, tick: 0 })
  if (!usable) return null
  const popTick = pop.id === providerId ? pop.tick : 0
  return (
    <Button
      className="shortlist-button"
      data-compact={compact || undefined}
      variant={saved ? 'light' : compact ? 'subtle' : 'default'}
      size={compact ? 'sm' : undefined}
      fullWidth={!compact && !inline}
      aria-pressed={saved}
      leftSection={
        <span key={popTick} className="shortlist-icon" data-pop={popTick > 0 || undefined}>
          {saved ? <IconBookmarkFilled size={16} /> : <IconBookmark size={16} />}
        </span>
      }
      onClick={() => {
        if (!reduceMotion()) setPop((cur) => ({ id: providerId, tick: cur.id === providerId ? cur.tick + 1 : 1 }))
        toggle()
      }}
    >
      {saved ? <Trans>Shortlisted</Trans> : <Trans>Shortlist</Trans>}
    </Button>
  )
}

/**
 * The "Note for later" field under the button. Smoothly expands when the title enters the shortlist
 * and collapses out before unmounting when it leaves.
 */
export function ShortlistNote({
  providerId,
  visible = true,
}: {
  providerId: string
  /** Lets callers close the field immediately on toggle while the list query catches up. */
  visible?: boolean
}) {
  const { data: list } = useShortlist()
  const entry = list?.entries.find((e) => String(e.mangaBakaId) === providerId || e.item?.providerId === providerId)
  const wantOpen = visible && entry != null
  const lastEntry = useRef<{ id: number; saved: string } | null>(
    entry ? { id: entry.mangaBakaId, saved: entry.note ?? '' } : null,
  )
  if (entry) {
    lastEntry.current = { id: entry.mangaBakaId, saved: entry.note ?? '' }
  }
  const [mounted, setMounted] = useState(wantOpen)
  const [open, setOpen] = useState(wantOpen)

  useEffect(() => {
    if (wantOpen) {
      setMounted(true)
      if (reduceMotion()) {
        setOpen(true)
        return
      }
      const raf = requestAnimationFrame(() => setOpen(true))
      return () => cancelAnimationFrame(raf)
    }
    setOpen(false)
    if (reduceMotion()) {
      setMounted(false)
      return
    }
    const timer = window.setTimeout(() => setMounted(false), pacedMs(DUR.slide) + 40)
    return () => window.clearTimeout(timer)
  }, [wantOpen])

  const shown = entry ? { id: entry.mangaBakaId, saved: entry.note ?? '' } : lastEntry.current
  if (!mounted || !shown) return null

  return (
    <div
      className="shortlist-note-collapse"
      data-open={open || undefined}
      inert={!open || undefined}
      onTransitionEnd={(e) => {
        if (e.target === e.currentTarget && e.propertyName === 'grid-template-rows' && !wantOpen) {
          setMounted(false)
        }
      }}
    >
      <div className="shortlist-note-collapse-inner">
        {/* Keyed by the stored note so a change from another tab replaces what was typed here. */}
        <NoteField key={shown.saved} id={shown.id} saved={shown.saved} />
      </div>
    </div>
  )
}

function NoteField({ id, saved }: { id: number; saved: string }) {
  const { t } = useLingui()
  const [value, setValue] = useState(saved)
  const update = useUpdateShortlistNote()
  return (
    <TextInput
      size="xs"
      aria-label={t`Note for later`}
      placeholder={t`Note for later`}
      maxLength={500}
      value={value}
      onChange={(e) => setValue(e.currentTarget.value)}
      onBlur={() => {
        if (value.trim() !== saved.trim()) update.mutate({ id, note: value })
      }}
    />
  )
}
