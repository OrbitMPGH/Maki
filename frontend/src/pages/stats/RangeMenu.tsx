import { Button, VisuallyHidden } from '@mantine/core'
import { Trans, useLingui } from '@lingui/react/macro'
import { useLabel } from '../../i18n-context'
import { IconChevronDown } from '../../lib/icons'
import { monthName } from '../../format'
import { RANGE_OPTIONS, rangeLabel, type RangePreset } from './StatsRange'
import { Menu } from '../../components/ui/Menu'
import { MetaList } from '../../components/ui/MetaList'

export interface StatsReaders {
  /** The reader being looked at, by user id. */
  value: string
  options: { value: string; label: string }[]
  onChange: (value: string) => void
  /** Their name. */
  name?: string
}

/**
 * The window picker on a phone: one button in the page's header, with the year and month under Year and,
 * for an admin, whose numbers these are. `RangeControl` is the same thing where there is room.
 */
export function RangeMenu({
  preset,
  onPresetChange,
  year,
  onYearChange,
  month,
  onMonthChange,
  yearOptions,
  pending = false,
  readers,
}: {
  preset: RangePreset
  onPresetChange: (preset: RangePreset) => void
  year: number
  onYearChange: (year: number) => void
  month: number | null
  onMonthChange: (month: number | null) => void
  yearOptions: string[]
  pending?: boolean
  readers?: StatsReaders
}) {
  const { t } = useLingui()
  const label = useLabel()
  const chosen = RANGE_OPTIONS.find((option) => option.value === preset)
  const window = preset === 'year' || !chosen ? rangeLabel(preset, year, month) : label(chosen.label)
  const short = preset === 'year' || !chosen ? rangeLabel(preset, year, month) : label(chosen.short)

  const choice = (value: string, text: string, stay = false) => (
    <Menu.RadioItem key={value} value={value} closeMenuOnClick={!stay}>
      {text}
    </Menu.RadioItem>
  )

  return (
    <Menu
      position="bottom-end"
      withinPortal
      sheetTitle={<MetaList inline items={[readers?.name, window]} />}
    >
      <Menu.Target>
        <Button
          className="stats-range-button"
          variant="default"
          rightSection={<IconChevronDown size={16} />}
          data-pending={pending || undefined}
          aria-busy={pending || undefined}
        >
          <VisuallyHidden>
            <Trans>Time range</Trans>{' '}
          </VisuallyHidden>
          <MetaList
            inline
            items={[
              readers?.name && (
                <span key="reader" className="stats-range-reader">
                  {readers.name}
                </span>
              ),
              short,
            ]}
          />
        </Button>
      </Menu.Target>
      <Menu.Dropdown className="stats-range-menu">
        {readers && (
          <>
            <Menu.Label>
              <Trans>Reader</Trans>
            </Menu.Label>
            <div role="group" aria-label={t`Reader`}>
              <Menu.RadioGroup value={readers.value} onChange={readers.onChange}>
                {readers.options.map((r) => choice(r.value, r.label))}
              </Menu.RadioGroup>
            </div>
            <Menu.Divider />
            <Menu.Label>
              <Trans>Time range</Trans>
            </Menu.Label>
          </>
        )}
        <div role="group" aria-label={t`Time range`}>
          <Menu.RadioGroup value={preset} onChange={(next) => onPresetChange(next as RangePreset)}>
            {/* Year asks which one, right below. */}
            {RANGE_OPTIONS.map((option) => choice(option.value, label(option.label), option.value === 'year'))}
          </Menu.RadioGroup>
        </div>
        {preset === 'year' && (
          <>
            <Menu.Divider />
            <Menu.Label>
              <Trans>Year</Trans>
            </Menu.Label>
            <div role="group" aria-label={t`Year`}>
              <Menu.RadioGroup value={String(year)} onChange={(next) => onYearChange(Number(next))}>
                {yearOptions.map((y) => choice(y, y, true))}
              </Menu.RadioGroup>
            </div>
            <Menu.Divider />
            <Menu.Label>
              <Trans>Month</Trans>
            </Menu.Label>
            <div role="group" aria-label={t`Month`}>
              <Menu.RadioGroup
                value={month === null ? 'all' : String(month)}
                onChange={(next) => onMonthChange(next === 'all' ? null : Number(next))}
              >
                {choice('all', t`Whole year`)}
                {Array.from({ length: 12 }, (_, i) => choice(String(i + 1), monthName(i + 1)))}
              </Menu.RadioGroup>
            </div>
          </>
        )}
      </Menu.Dropdown>
    </Menu>
  )
}
