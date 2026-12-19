import { useState } from 'react'
import type { Meta, StoryObj } from '@storybook/react-vite'
import { Paper } from '@mantine/core'
import { expect, fn, waitFor } from 'storybook/test'
import { clickBtn, clickRole, isChecked, seeRole, type Scope } from '../../../.storybook/storyHelpers'
import { IconBook, IconCalendar } from '../../lib/icons'
import {
  DrillFooter, DrillGroup, DrillMultiChoices, DrillNumberRange,
  DrillSearch, DrillSliderRange, DrillSwitch, DrillTriChoices,
} from './DrillControls'
import { DrillRow } from './DrillPanel'

const TIERS = [{ value: 'small', label: 'Small pages', hint: 'Under 800 pixels wide.' }, { value: 'colour', label: 'Colour pages' }, { value: 'credits', label: 'Credit pages' }]
const GENRES = ['Action', 'Comedy', 'Drama', 'Fantasy', 'Horror', 'Romance'].map((g) => ({ value: g, label: g }))
const GENRE_RE = /^(Action|Comedy|Drama|Fantasy|Horror|Romance)/
const [onReset, onDone] = [fn(), fn()]
const checkedAttr = (el: Element, val: 'true' | 'false') => waitFor(() => expect(el).toHaveAttribute('aria-checked', val))
const box = (c: Scope, name: string | RegExp) => c.findByRole('checkbox', { name })

function Demo() {
  const [tiers, setTiers] = useState(['colour']), [include, setInclude] = useState(['Action']), [exclude, setExclude] = useState(['Horror'])
  const [query, setQuery] = useState(''), [from, setFrom] = useState<number | null>(2010), [to, setTo] = useState<number | null>(null)
  const [read, setRead] = useState<[number, number]>([0, 100]), [untagged, setUntagged] = useState(false)
  const genres = GENRES.filter((g) => g.label.toLowerCase().includes(query.toLowerCase()))
  return (
    <Paper withBorder radius="lg" p={6} w={320}>
      <DrillGroup heading="Reading">
        <DrillRow icon={IconBook} label="Read" value="Any" onClick={() => {}} />
        <DrillRow icon={IconCalendar} label="Year" value="From 2010" active onClick={() => {}} />
      </DrillGroup>
      <DrillMultiChoices label="Don't enhance" value={tiers} options={TIERS} onChange={setTiers} />
      <DrillSearch label="Search genres" placeholder="Search" value={query} onChange={setQuery} />
      <div id="genres-help">Tap once to include, again to leave out, a third time to clear.</div>
      <DrillTriChoices label="Genres" describedBy="genres-help" include={include} exclude={exclude} options={genres} onChange={(i, e) => { setInclude(i); setExclude(e) }} />
      <DrillNumberRange
        icon={IconCalendar} title="Year" inputProps={{ min: 0, max: 9999, allowDecimal: false, thousandSeparator: false }}
        from={{ label: 'Earliest year', placeholder: 'From', value: from, onChange: setFrom }}
        to={{ label: 'Latest year', placeholder: 'To', value: to, onChange: setTo }}
      />
      <DrillSliderRange icon={IconBook} title="Read" help="Leave at 0 to 100% to ignore." min={0} max={100} step={5} value={read} onChange={setRead} fromLabel="Read from" toLabel="Read to" format={(n) => `${n}%`} />
      <DrillSwitch label="Untagged only" checked={untagged} onChange={setUntagged} />
      <DrillFooter onReset={onReset} status="128 series" onDone={onDone} />
    </Paper>
  )
}

const meta = { component: Demo, tags: ['ai-generated'], parameters: { layout: 'padded' } } satisfies Meta<typeof Demo>
export default meta
type Story = StoryObj<typeof meta>

export const MultiPick: Story = {
  play: async ({ canvas, userEvent }) => {
    await seeRole(canvas, 'group', "Don't enhance")
    await checkedAttr(await clickRole(canvas, userEvent, 'checkbox', /^Small pages/), 'true')
    await expect(await box(canvas, 'Colour pages')).toHaveAttribute('aria-checked', 'true')
  },
}
export const IncludeAndLeaveOut: Story = {
  play: async ({ canvas, userEvent }) => {
    await expect(await box(canvas, 'Action Included')).toHaveAttribute('aria-checked', 'true')
    await expect(await box(canvas, 'Horror Left out')).toHaveAttribute('aria-checked', 'false')
    await expect(await canvas.findByRole('group', { name: 'Genres' })).toHaveAccessibleDescription(/Tap once to include/)
    const comedy = await clickRole(canvas, userEvent, 'checkbox', 'Comedy')
    await checkedAttr(comedy, 'true')
    await userEvent.click(comedy); await checkedAttr(comedy, 'false')
    await expect(comedy).toHaveAccessibleName('Comedy Left out')
    await userEvent.click(comedy); await checkedAttr(comedy, 'false')
  },
}
export const SearchNarrowsTheList: Story = {
  play: async ({ canvas, userEvent }) => {
    await userEvent.type(await canvas.findByRole('textbox', { name: 'Search genres' }), 'dra')
    await waitFor(() => expect(canvas.getAllByRole('checkbox', { name: GENRE_RE })).toHaveLength(1))
    await clickBtn(canvas, userEvent, 'Clear search')
    await waitFor(() => expect(canvas.getAllByRole('checkbox', { name: GENRE_RE })).toHaveLength(6))
  },
}
export const Ranges: Story = {
  play: async ({ canvas, userEvent }) => {
    await waitFor(() => expect(canvas.getByRole('textbox', { name: 'Earliest year' })).toHaveValue('2010'))
    await userEvent.type(await canvas.findByRole('textbox', { name: 'Latest year' }), '2024')
    await waitFor(() => expect(canvas.getByRole('textbox', { name: 'Latest year' })).toHaveValue('2024'))
    const lo = await canvas.findByRole('slider', { name: 'Read from' })
    lo.focus(); await userEvent.keyboard('{ArrowRight}')
    await waitFor(() => expect(lo).toHaveAttribute('aria-valuenow', '5'))
  },
}
export const SwitchAndFooter: Story = {
  play: async ({ canvas, userEvent }) => {
    await clickRole(canvas, userEvent, 'switch', /Untagged only/); await isChecked(canvas, 'switch', /Untagged only/)
    await expect(await canvas.findByRole('status')).toHaveTextContent('128 series')
    await clickBtn(canvas, userEvent, 'Reset'); await clickBtn(canvas, userEvent, 'Done')
    await waitFor(() => expect(onReset).toHaveBeenCalled()); await waitFor(() => expect(onDone).toHaveBeenCalled())
  },
}
