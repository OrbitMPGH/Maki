import { useState, type ReactNode } from 'react'
import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor, within } from 'storybook/test'
import { Button, SegmentedControl, Switch } from '@mantine/core'
import { IconClock, IconDownload, IconHome, IconLock, IconRefresh, IconStar } from '../../lib/icons'
import { SettingsSection } from '../../pages/settings/SettingsSection'
import { SaveCue } from './SaveCue'
import { SettingRow } from './SettingRow'
import { SettingSelect, SettingStepper, STEPPER_SETTLE_MS } from './SettingControls'
import { SettingsNumberInput } from './SettingsNumberInput'
import { SettingsRow, SettingsRows } from './SettingsRow'
import { useInstantSave, type SaveCueState } from './useInstantSave'

const meta = {
  component: SettingRow,
  tags: ['ai-generated'],
  parameters: { layout: 'padded' },
  args: { label: 'Setting', control: <Switch /> },
} satisfies Meta<typeof SettingRow>

export default meta
type Story = StoryObj

const Card = ({ title = 'Download queue', width = 1000, children }: { title?: string; width?: number; children: ReactNode }) => (
  <div style={{ maxWidth: width }}>
    <SettingsSection id="example" title={title} panelProps={{ p: 0 }}>
      <SettingsRows>{children}</SettingsRows>
    </SettingsSection>
  </div>
)

const LANGUAGES = [
  { value: 'en', label: 'English' },
  { value: 'long', label: 'Changes, failures and requests slower than the limit' },
]
const PAGES = [
  { value: 'home', label: 'Home' },
  { value: 'library', label: 'Library' },
  { value: 'discover', label: 'Discover' },
]
const SCALES = ['100%', '125%', '150%', '175%', '200%']

const still: Pick<SaveCueState, 'hold' | 'release'> = { hold: () => {}, release: () => {} }

function Forms({ width }: { width?: number }) {
  return (
    <Card width={width}>
      <SettingRow label="Check quiet series less often" control={<Switch defaultChecked />} />
      <SettingRow label="Look for new sources" hint="Every half hour, searches a few series on each site." control={<Switch />} />
      <SettingRow label="Text size" control={<SegmentedControl data={SCALES} />} />
      <SettingRow icon={IconHome} label="Maki opens on" control={<SegmentedControl data={PAGES} />} />
      <SettingRow label="Request logging" control={<SettingSelect data={LANGUAGES} value="long" onChange={() => {}} />} />
      <SettingRow icon={IconDownload} label="Chapters at once" control={<SettingStepper value={2} min={1} max={8} onChange={() => {}} />} />
      <SettingRow label="Files to keep" hint="Older files are deleted." control={<SettingsNumberInput value={7} min={1} max={365} onChange={() => {}} />} />
      <SettingRow icon={IconClock} label="Time limit per chapter" value="120 minutes" onOpen={() => {}} />
      <SettingRow icon={IconStar} label="Search limits" value="3 missing, 10 a run, proposals kept 30 days" onOpen={() => {}} />
      <SettingRow label="High contrast" changed onReset={() => {}} control={<Switch defaultChecked />} />
      <SettingRow label="Moving covers" hint="Covers fly to the series page." disabled="Your device asks for reduced motion." control={<Switch />} />
    </Card>
  )
}

/** Every form of the row: a switch, a choice, a list, a small number, a typed number, and a value that opens something. */
export const AllForms: Story = { render: () => <Forms /> }

export const AllFormsNarrow: Story = { render: () => <Forms width={358} /> }

const CUES: { label: string; cue: SaveCueState }[] = [
  { label: 'Nothing to say', cue: { phase: 'idle', ...still } },
  { label: 'Slow save', cue: { phase: 'saving', ...still } },
  { label: 'Just saved', cue: { phase: 'saved', undo: () => {}, ...still } },
  { label: 'Undone', cue: { phase: 'saved', ...still } },
  { label: 'Failed', cue: { phase: 'failed', reason: 'Maki did not answer.', retry: () => {}, ...still } },
  {
    label: 'Failed with a lot to say',
    cue: { phase: 'failed', reason: 'The folder is on a disk that is full, so Maki could not write its settings file there.', retry: () => {}, ...still },
  },
  { label: 'Saved, needs a restart', cue: { phase: 'saved', waitsForRestart: true, undo: () => {}, ...still } },
  { label: 'Still waits for a restart', cue: { phase: 'idle', waitsForRestart: true, ...still } },
]

const Cues = ({ width }: { width?: number }) => (
  <Card title="Saved" width={width}>
    {CUES.map(({ label, cue }) => (
      <SettingRow key={label} label={label} cue={cue} control={<Switch defaultChecked />} />
    ))}
    {CUES.slice(2, 5).map(({ label, cue }) => (
      <SettingRow key={label} icon={IconLock} label={`${label}, with a hint`} hint="One sentence that adds a limit." cue={cue} control={<Switch />} />
    ))}
  </Card>
)

/** Everything a row can say about its last save. */
export const CueStates: Story = { render: () => <Cues /> }

export const CueStatesNarrow: Story = { render: () => <Cues width={358} /> }

const save = fn<(value: unknown) => Promise<void>>()

function Live() {
  const [stored, setStored] = useState({ on: false, page: 'home', count: 2 })
  const store = (patch: Partial<typeof stored>) => save(patch).then(() => setStored((s) => ({ ...s, ...patch })))
  const on = useInstantSave({ value: stored.on, save: (next) => store({ on: next }) })
  const page = useInstantSave({ value: stored.page, save: (next) => store({ page: next }) })
  const count = useInstantSave({ value: stored.count, save: (next) => store({ count: next }), settleMs: STEPPER_SETTLE_MS })
  return (
    <>
      <SettingRow
        label="Popup in Maki"
        cue={on.cue}
        control={<Switch checked={on.value} onChange={(e) => on.change(e.currentTarget.checked)} />}
      />
      <SettingRow
        label="Maki opens on"
        hint="On every device."
        cue={page.cue}
        changed={page.value !== 'home'}
        onReset={() => page.change('home')}
        control={<SegmentedControl data={PAGES} value={page.value} onChange={page.change} />}
      />
      <SettingRow label="Retries" cue={count.cue} control={<SettingStepper value={count.value} min={0} max={5} onChange={count.change} />} />
    </>
  )
}
const live = (width?: number): Story => ({
  beforeEach: () => {
    save.mockReset().mockResolvedValue()
  },
  render: () => (
    <Card title="Popups" width={width}>
      <Live />
    </Card>
  ),
})

const heights = (root: HTMLElement) => [...root.querySelectorAll('.setting-row')].map((row) => row.getBoundingClientRect().height)

/** Saved, then Undo, then nothing: at a full width and on a phone, with every row as tall as it was. */
export const SavesAtOnce: Story = {
  ...live(),
  play: async ({ canvas, canvasElement, userEvent }) => {
    const before = heights(canvasElement)
    await userEvent.click(await canvas.findByText('Popup in Maki'))
    const toggle = canvas.getByRole('switch', { name: 'Popup in Maki' })
    await waitFor(() => expect(toggle).toBeChecked())
    await userEvent.click(await canvas.findByRole('button', { name: 'Undo' }))
    await waitFor(() => expect(toggle).not.toBeChecked())
    await expect(await canvas.findByText('Saved')).toBeVisible()
    await expect(canvas.queryByRole('button', { name: 'Undo' })).toBeNull()
    await waitFor(() => expect(toggle).toHaveFocus())
    await expect(heights(canvasElement)).toEqual(before)
    await expect(save.mock.calls).toEqual([[{ on: true }], [{ on: false }]])
  },
}

export const SaysWhyItFailed: Story = {
  ...live(358),
  play: async ({ canvas, canvasElement, userEvent }) => {
    const before = heights(canvasElement)
    save.mockRejectedValueOnce(new Error('The disk is full.'))
    const pages = within(await canvas.findByRole('radiogroup', { name: 'Maki opens on' }))
    await userEvent.click(pages.getByRole('radio', { name: 'Library' }))
    await expect(await canvas.findByText('Not saved. The disk is full.')).toBeVisible()
    await waitFor(() => expect(pages.getByRole('radio', { name: 'Home' })).toBeChecked())
    await expect(heights(canvasElement)).toEqual(before)
    await userEvent.click(canvas.getByRole('button', { name: 'Retry' }))
    await waitFor(() => expect(pages.getByRole('radio', { name: 'Library' })).toBeChecked())
    await waitFor(() => expect(canvas.queryByText('Not saved. The disk is full.')).toBeNull())
    await userEvent.click(canvas.getByRole('button', { name: 'Reset Maki opens on' }))
    await waitFor(() => expect(pages.getByRole('radio', { name: 'Home' })).toBeChecked())
  },
}

/** Three presses are one save, and Undo takes back all three. */
export const StepperSavesOnce: Story = {
  ...live(),
  play: async ({ canvas, userEvent }) => {
    const stepper = within(await canvas.findByRole('group', { name: 'Retries' }))
    const more = stepper.getByRole('button', { name: 'Increase' })
    for (let i = 0; i < 4; i++) await userEvent.click(more)
    await waitFor(() => expect(stepper.getByText('5')).toBeVisible())
    await expect(more).toHaveAttribute('aria-disabled', 'true')
    await userEvent.click(await canvas.findByRole('button', { name: 'Undo' }))
    await waitFor(() => expect(stepper.getByText('2')).toBeVisible())
    await waitFor(() => expect(save.mock.calls).toEqual([[{ count: 5 }], [{ count: 2 }]]))
  },
}

const open = fn()

/** The label names the control, the hint and the reason it is off describe it, and a value row is one button. */
export const NamesAndDescribes: Story = {
  render: () => (
    <Card>
      <SettingRow label="Files to keep" hint="Older files are deleted." control={<SettingsNumberInput value={7} onChange={() => {}} />} />
      <SettingRow label="Log level" hint="How much is written." control={<SettingSelect data={LANGUAGES} value="long" onChange={() => {}} />} />
      <SettingRow label="Moving covers" hint="Not shown while off." disabled="Your device asks for reduced motion." control={<Switch />} />
      <SettingRow label="Scores" control={<SegmentedControl data={['8', '8.4']} />} />
      <SettingRow label="Retry limit" value="Up to 5 attempts" onOpen={open} />
      <SettingRow label="Health" value="All good" to="/health" />
    </Card>
  ),
  play: async ({ canvas, userEvent }) => {
    await expect(await canvas.findByRole('textbox', { name: 'Files to keep' })).toHaveAccessibleDescription('Older files are deleted.')
    const level = canvas.getByRole('combobox', { name: 'Log level' })
    await expect(level).toHaveAccessibleDescription('How much is written.')
    await waitFor(() => expect(level).toHaveAttribute('data-tip', LANGUAGES[1].label))
    const covers = canvas.getByRole('switch', { name: 'Moving covers' })
    await expect(covers).toBeDisabled()
    await expect(covers).toHaveAccessibleDescription('Your device asks for reduced motion.')
    await userEvent.click(canvas.getByText('Scores'))
    await waitFor(() => expect(canvas.getByRole('radio', { name: '8' })).toHaveFocus())
    open.mockClear()
    await userEvent.click(canvas.getByRole('button', { name: 'Retry limit Up to 5 attempts' }))
    await userEvent.click(canvas.getByText('Up to 5 attempts'))
    await expect(open).toHaveBeenCalledTimes(2)
    await expect(canvas.getByRole('link', { name: 'Health All good' })).toHaveAttribute('href', '/health')
  },
}

/** Settings and the items of a list share one panel. */
export const BesideListItems: Story = {
  render: () => (
    <Card title="Notifications">
      <SettingRow label="Send notifications" control={<Switch defaultChecked />} />
      <SettingsRow title="Discord" summary="Downloads, failures" status={{ tone: 'ok', label: 'Working' }} onToggle={() => {}}>
        Its own fields
      </SettingsRow>
      <SettingRow icon={IconRefresh} label="Retry a failed message" value="3 times" onOpen={() => {}} />
    </Card>
  ),
}

/** The cue on its own, beside a list whose order saves as it is dropped. */
export const CueBesideAnOrder: Story = {
  render: function Order() {
    const [stored, setStored] = useState(['MangaDex', 'Madokami', 'Comick'])
    const order = useInstantSave({ value: stored, save: setStored })
    return (
      <div>
        <SaveCue cue={order.cue} />
        <ol>
          {order.value.map((name) => (
            <li key={name}>{name}</li>
          ))}
        </ol>
        <Button onClick={() => order.change([...order.value].reverse())}>Turn round</Button>
      </div>
    )
  },
  play: async ({ canvas, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Turn round' }))
    await waitFor(() => expect(canvas.getAllByRole('listitem')[0]).toHaveTextContent('Comick'))
    await userEvent.click(await canvas.findByRole('button', { name: 'Undo' }))
    await waitFor(() => expect(canvas.getAllByRole('listitem')[0]).toHaveTextContent('MangaDex'))
  },
}
