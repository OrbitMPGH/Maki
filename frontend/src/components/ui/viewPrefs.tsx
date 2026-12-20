import { type ComponentPropsWithRef, type CSSProperties, type ReactNode, useMemo, useState } from 'react'
import { ActionIcon, Menu, SegmentedControl } from '@mantine/core'
import { IconCheck, IconDots, IconDotsNine, IconLayoutGrid, IconLayoutList, IconTable } from '../../lib/icons'
import { onRovingKeyDown } from '../../lib/rovingFocus'
import { msg } from '@lingui/core/macro'
import { useLingui as useLinguiMacro } from '@lingui/react/macro'
import { useLingui } from '@lingui/react'
import type { MessageDescriptor } from '@lingui/core'
import { Tooltip } from './Tooltip'

export type ViewMode = 'grid' | 'list'
export type TableViewMode = ViewMode | 'table'
export type Density = 'compact' | 'default' | 'comfortable'
const DENSITIES_WITH_LABELS: { value: Density; label: MessageDescriptor }[] = [
  { value: 'compact', label: msg`Compact` }, { value: 'default', label: msg`Default` }, { value: 'comfortable', label: msg`Comfortable` },
]

export function useDensityOptions(): { value: Density; label: string }[] {
  const { _, i18n } = useLingui()
  return useMemo(() => DENSITIES_WITH_LABELS.map((o) => ({ ...o, label: _(o.label) })), [_, i18n.locale])
}
export const POSTER_COLS_BY_DENSITY: Record<Density, Record<string, number>> = {
  compact: { base: 3, xs: 4, sm: 5, md: 6, lg: 8, xl: 10 }, default: { base: 2, xs: 3, sm: 4, md: 5, lg: 6, xl: 8 }, comfortable: { base: 2, xs: 2, sm: 3, md: 4, lg: 5, xl: 6 },
}
const VIEW_MODES: readonly ViewMode[] = ['grid', 'list']
const DENSITIES: readonly Density[] = ['compact', 'default', 'comfortable']

export function readStored<T extends string>(key: string, valid: readonly T[], fallback: T): T {
  try { const v = localStorage.getItem(key); return valid.includes(v as T) ? (v as T) : fallback } catch { return fallback }
}

export function writeStored(key: string, value: string) { try { localStorage.setItem(key, value) } catch { } }

export function useViewPrefs(scope: string) {
  const viewKey = `${scope}-view`
  const [viewMode, setView] = useState<ViewMode>(() => readStored(viewKey, VIEW_MODES, 'grid'))
  const densityPrefs = useDensityPref(scope)
  const setViewMode = (mode: ViewMode) => { setView(mode); writeStored(viewKey, mode) }
  return { viewMode, setViewMode, ...densityPrefs }
}

export function useDensityPref(scope: string) {
  const densityKey = `${scope}-density`
  const [density, setDensityState] = useState<Density>(() => readStored(densityKey, DENSITIES, 'default'))
  const setDensity = (value: Density) => { setDensityState(value); writeStored(densityKey, value) }
  return { density, setDensity, cols: POSTER_COLS_BY_DENSITY[density] }
}
export type DensityPref = ReturnType<typeof useDensityPref>

export function DensityControl({ value, onChange, size = 'sm' }:  { value: Density; onChange: (density: Density) => void; size?: string }) {
  const { t } = useLinguiMacro()
  const options = useDensityOptions()
  return <SegmentedControl aria-label={t`Density`} size={size} value={value} onChange={(v) => onChange(v as Density)} data={options} />
}
export type ViewPrefs = ReturnType<typeof useViewPrefs>

export function ViewModeToggle({ value, onChange, size = 'sm', withTable = false }:  { value: TableViewMode; onChange(mode: TableViewMode): void; size?: string; withTable?: boolean }) {
  const { t } = useLinguiMacro()
  const options: Array<{ mode: TableViewMode; label: string; icon: ReactNode }> = [
    { mode: 'grid', label: t`Grid view`, icon: <IconLayoutGrid size={16} /> }, { mode: 'list', label: t`List view`, icon: <IconLayoutList size={16} /> },
    ...(withTable ? [{ mode: 'table' as const, label: t`Table view`, icon: <IconTable size={16} /> }] : []),
  ]
  return (
    <div
      role="radiogroup" aria-label={t`View`} className="view-mode-toggle"
      style={{ '--view-mode-h': `var(--control-height-${size}, var(--control-height-sm))` } as CSSProperties} onKeyDown={onRovingKeyDown}
    >
      {options.map(({ mode, label, icon }) => {
        const active = value === mode
        return (
          <button
            key={mode} type="button" role="radio" aria-checked={active} aria-label={label} tabIndex={active ? 0 : -1}
            className="view-mode-option" data-active={active || undefined} data-tip={label} onClick={() => onChange(mode)}
          >
            {icon}
          </button>
        )
      })}
    </div>
  )
}

export function DensityMenuItems({ value, onChange }: { value: Density; onChange: (density: Density) => void }) {
  const { t } = useLinguiMacro()
  const options = useDensityOptions()
  return (
    <>
      <Menu.Label>{t`Density`}</Menu.Label>
      {options.map((o) => (
        <Menu.Item key={o.value} onClick={() => onChange(o.value)} rightSection={o.value === value ? <IconCheck size={16} /> : undefined} aria-current={o.value === value || undefined}>
          {o.label}
        </Menu.Item>
      ))}
    </>
  )
}

export function ToolbarMenuButton({ size = 'input-sm', ...rest }: { size?: string | number } & ComponentPropsWithRef<'button'>) {
  const { t } = useLinguiMacro()
  return <Tooltip label={t`More options`}><ActionIcon {...rest} variant="default" size={size} aria-label={t`More options`}><IconDots size={16} /></ActionIcon></Tooltip>
}

function DensityMenuButton({ size, ...rest }: { size: string } & ComponentPropsWithRef<'button'>) {
  const { t } = useLinguiMacro()
  return <Tooltip label={t`Density`}><ActionIcon {...rest} variant="default" size={size} aria-label={t`Density`}><IconDotsNine size={16} /></ActionIcon></Tooltip>
}

export function DensityMenu({ value, onChange, size = 'sm' }:  { value: Density; onChange: (density: Density) => void; size?: string }) {
  return (
    <Menu position="bottom-end" withinPortal>
      <Menu.Target> <DensityMenuButton size={`input-${size}`} /> </Menu.Target>
      <Menu.Dropdown> <DensityMenuItems value={value} onChange={onChange} /> </Menu.Dropdown>
    </Menu>
  )
}

export function ViewPrefsControls({ prefs, size = 'sm' }:  { prefs: ViewPrefs; size?: string }) {
  return <> <ViewModeToggle size={size} value={prefs.viewMode} onChange={prefs.setViewMode} /> <DensityMenu value={prefs.density} onChange={prefs.setDensity} size={size} /> </>
}
