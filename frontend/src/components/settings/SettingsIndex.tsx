import { useEffect, useState } from 'react'
import { Menu, UnstyledButton } from '@mantine/core'
import { IconCheck, IconChevronDown, IconListDetails } from '../../lib/icons'
import { useLingui } from '@lingui/react/macro'
import { useLabel } from '../../i18n-context'
import type { SettingsEntry } from '../../pages/settings/registry'
import { scrollBehavior } from '../../lib/scrollBehavior'

function useActiveEntry(entries: SettingsEntry[], top: number, bottom: () => string, beforeFirst: string | undefined) {
  const [active, setActive] = useState(beforeFirst)
  const [viewportHeight, setViewportHeight] = useState(() => window.innerHeight)
  useEffect(() => {
    const onResize = () => setViewportHeight(window.innerHeight)
    window.addEventListener('resize', onResize)
    return () => window.removeEventListener('resize', onResize)
  }, [])
  useEffect(() => {
    const elements = entries .map((e) => document.getElementById(`setting-${e.id}`)) .filter((el): el is HTMLElement => el !== null)
    const visible = new Set<string>()
    const observer = new IntersectionObserver(
      (records) => {
        for (const r of records) {
          const id = r.target.id.slice('setting-'.length)
          if (r.isIntersecting) visible.add(id)
          else visible.delete(id)
        }
        const first = entries.find((e) => visible.has(e.id))
        if (first) return setActive(first.id)
        const above = elements.filter((el) => el.getBoundingClientRect().top < top).at(-1)
        setActive(above ? above.id.slice('setting-'.length) : beforeFirst)
      },
      { rootMargin: `-${top}px 0px ${bottom()} 0px` },
    )
    elements.forEach((el) => observer.observe(el))
    return () => observer.disconnect()
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [entries, viewportHeight])
  return [active, setActive] as const
}

function jumpTo(entry: SettingsEntry) { document.getElementById(`setting-${entry.id}`)?.scrollIntoView({ block: 'start', behavior: scrollBehavior() }) }

export function SettingsIndex({ entries }: { entries: SettingsEntry[] }) {
  const { t } = useLingui()
  const renderLabel = useLabel()
  const [active, setActive] = useActiveEntry(entries, 80, () => '-55%', entries[0]?.id)
  if (entries.length < 2) return null
  return (
    <nav className="settings-index" aria-label={t`Sections on this tab`}>
      {entries.map((e) => (
        <UnstyledButton
          key={e.id} className="settings-index-link" data-active={active === e.id || undefined} aria-current={active === e.id ? 'location' : undefined}
          onClick={() => { jumpTo(e); setActive(e.id) }}
        >
          {renderLabel(e.title)}
        </UnstyledButton>
      ))}
    </nav>
  )
}

export function SettingsJump({ entries }: { entries: SettingsEntry[] }) {
  const { t } = useLingui()
  const renderLabel = useLabel()
  const [active, setActive] = useActiveEntry(entries, 130, () => `-${Math.max(0, window.innerHeight - 150)}px`, undefined)
  if (entries.length < 2) return null
  const current = entries.find((e) => e.id === active)
  return (
    <nav className="settings-jump" aria-label={t`Sections on this tab`}>
      <Menu position="bottom-start" width="target" withinPortal>
        <Menu.Target>
          <UnstyledButton className="settings-jump-button">
            <IconListDetails size={16} className="settings-jump-icon" aria-hidden />
            <span className="settings-jump-current" data-none={current ? undefined : true}>{current ? renderLabel(current.title) : t`Jump to a section`}</span>
            <IconChevronDown size={16} className="settings-jump-chevron" aria-hidden />
          </UnstyledButton>
        </Menu.Target>
        <Menu.Dropdown>
          {entries.map((e) => (
            <Menu.Item
              key={e.id} aria-current={e.id === current?.id ? 'location' : undefined}
              rightSection={e.id === current?.id ? <IconCheck size={16} aria-hidden /> : undefined} onClick={() => { jumpTo(e); setActive(e.id) }}
            >
              {renderLabel(e.title)}
            </Menu.Item>
          ))}
        </Menu.Dropdown>
      </Menu>
    </nav>
  )
}
