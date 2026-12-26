import type { ReactNode } from 'react'
import type { Meta, StoryObj } from '@storybook/react-vite'
import { Button, DirectionProvider } from '@mantine/core'
import { http, HttpResponse } from 'msw'
import { expect, waitFor, within } from 'storybook/test'
import { api, failWith, neverResolve } from '../../../.storybook/mocks/api'
import { onPhone } from '../../../.storybook/phone'
import { settingsMsw } from '../../../.storybook/mocks/settings'
import { useReadFileCleanupSettings } from '../../api/hooks'
import { SettingRow } from '../../components/settings/SettingRow'
import { SettingsRows } from '../../components/settings/SettingsRow'
import { SettingsShownContext } from '../../components/settings/settingsPlace'
import { formatNumber } from '../../format'
import { IconClock, IconLock, IconPlugConnected, IconTrash } from '../../lib/icons'
import { DownloadQueueSection, FlareSolverrCard, MadokamiCard, ReadFileCleanupSection, SourceProxyCard } from './DownloadCards'
import { NewSettingsContext } from './newSettings'
import { SettingsGroup, SettingsPlace, SettingsSummary } from './SettingsGroup'
import { SettingsSection } from './SettingsSection'

/** A card that says on its row what is stored, as the ones in a layout do. */
function Cleanup() {
  const settings = useReadFileCleanupSettings()
  return (
    <SettingsSection
      id="read-cleanup"
      icon={IconTrash}
      title="Clean up read chapters"
      hint="Deletes a chapter's file once everyone has read it."
      summary={
        <SettingsSummary query={settings}>
          {() => (settings.data!.enabled ? `${formatNumber(settings.data!.days)} days after reading` : 'Off')}
        </SettingsSummary>
      }
      panelProps={{ p: 0 }}
    >
      <SettingsRows>
        <SettingRow icon={IconClock} label="Days after reading" value={settings.data?.days} />
      </SettingsRows>
    </SettingsSection>
  )
}

/** The same card in its four ways, and beside them a service that opens in place. */
function FourWays() {
  return (
    <>
      <SettingsGroup section="queue" actions={<Button size="xs" variant="default">Search now</Button>}>
        <SettingsPlace entry="downloads" as="rows">
          <DownloadQueueSection />
        </SettingsPlace>
        <SettingsPlace entry="read-cleanup" as="page">
          <Cleanup />
        </SettingsPlace>
      </SettingsGroup>
      <SettingsGroup section="connections" note="Each one is tested once a day.">
        <SettingsPlace entry="flaresolverr" as="fold">
          <FlareSolverrCard />
        </SettingsPlace>
        <SettingsPlace entry="madokami" as="page">
          <MadokamiCard />
        </SettingsPlace>
      </SettingsGroup>
      <ReadFileCleanupSection />
    </>
  )
}

const meta = {
  title: 'pages/settings/SettingsGroup',
  tags: ['ai-generated'],
  parameters: { layout: 'padded', msw: settingsMsw() },
  decorators: [
    (Story) => (
      <div style={{ display: 'grid', gap: 32, maxWidth: 860 }}>
        <Story />
      </div>
    ),
  ],
  render: () => <FourWays />,
} satisfies Meta

export default meta
type Story = StoryObj<typeof meta>
type Canvas = ReturnType<typeof within>

const rowOf = async (canvas: Canvas, name: RegExp) => {
  const row = await canvas.findByRole('button', { name })
  await waitFor(() => expect(row).toBeEnabled())
  return row
}

export const AllFourWays: Story = {
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('heading', { name: 'Queue' })).toBeVisible()
    await expect(await canvas.findByRole('switch', { name: 'Check quiet series less often' })).toBeInTheDocument()
    await expect(canvas.getByText('Check quiet series less often')).toBeVisible()
    // One heading for the section; only the card outside a group has one of its own.
    await expect(canvas.queryByRole('heading', { name: 'Download queue' })).toBeNull()
    await expect(await canvas.findByRole('heading', { name: 'Clean up read chapters' })).toBeVisible()
    await expect(await rowOf(canvas, /^Clean up read chapters Off/)).toBeVisible()
    await expect(await rowOf(canvas, /^FlareSolverr/)).toHaveAttribute('aria-expanded', 'false')
  },
}

export const PageOpen: Story = {
  play: async ({ canvas, userEvent }) => {
    await userEvent.click(await rowOf(canvas, /^Madokami/))
    await expect(await canvas.findByRole('button', { name: 'Back Madokami' })).toHaveFocus()
    await expect(await canvas.findByRole('textbox', { name: 'Username' })).toBeVisible()
    await expect(canvas.queryByRole('button', { name: /^FlareSolverr/ })).toBeNull()
  },
}

export const FoldOpen: Story = {
  play: async ({ canvas, userEvent }) => {
    await userEvent.click(await rowOf(canvas, /^FlareSolverr/))
    await expect(await canvas.findByRole('textbox', { name: 'URL' })).toBeVisible()
    await expect(await rowOf(canvas, /^Madokami/)).toBeVisible()
  },
}

/** Typed on a page and in a fold, both closed again. */
export const NotSavedOnAClosedRow: Story = {
  play: async ({ canvas, userEvent }) => {
    await userEvent.click(await rowOf(canvas, /^Madokami/))
    await userEvent.type(await canvas.findByRole('textbox', { name: 'Username' }), '2')
    await expect(await canvas.findByText('Username is not saved')).toBeVisible()
    await userEvent.click(canvas.getByRole('button', { name: 'Back Madokami' }))
    await expect(await rowOf(canvas, /^Madokami.*Not saved/)).toHaveFocus()

    const flare = await rowOf(canvas, /^FlareSolverr/)
    await userEvent.click(flare)
    await userEvent.type(await canvas.findByRole('textbox', { name: 'URL' }), '/v2')
    await expect(await canvas.findByRole('button', { name: 'Save' })).toBeVisible()
    await userEvent.click(flare)
    await expect(await rowOf(canvas, /^FlareSolverr.*Not saved/)).toBeVisible()
    await waitFor(() => expect(canvas.queryByRole('button', { name: 'Save' })).toBeNull())
  },
}

export const UnsavedOnThePage: Story = {
  play: async ({ canvas, userEvent }) => {
    await userEvent.click(await rowOf(canvas, /^Madokami/))
    await userEvent.type(await canvas.findByRole('textbox', { name: 'Username' }), '2')
    await expect(await canvas.findByRole('button', { name: 'Save' })).toBeVisible()
  },
}

export const UnsavedInAFold: Story = {
  play: async ({ canvas, userEvent }) => {
    await userEvent.click(await rowOf(canvas, /^FlareSolverr/))
    const field = await canvas.findByRole('textbox', { name: 'URL' })
    await userEvent.type(field, '/v2')
    const save = await canvas.findByRole('button', { name: 'Save' })
    await expect(save).toBeVisible()
    await waitFor(() =>
      expect(field.getBoundingClientRect().bottom).toBeLessThanOrEqual(save.closest('.settings-fold-foot')!.getBoundingClientRect().top),
    )
  },
}

export const Loading: Story = {
  parameters: {
    msw: settingsMsw(
      http.get(api('/settings/readcleanup'), neverResolve),
      http.get(api('/settings/download'), neverResolve),
      http.get(api('/settings/flaresolverr'), neverResolve),
    ),
  },
  play: async ({ canvas, canvasElement }) => {
    await expect(await canvas.findByRole('button', { name: 'Clean up read chapters' })).toBeVisible()
    await expect(canvasElement.querySelector('.settings-summary-wait')).toBeVisible()
  },
}

export const FailedToLoad: Story = {
  parameters: {
    msw: settingsMsw(
      http.get(api('/settings/readcleanup'), () => failWith(500)),
      http.get(api('/settings/download'), () => failWith(500)),
    ),
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('button', { name: "Clean up read chapters Couldn't load" })).toBeVisible()
  },
}

/** A page of a drill whose card stands as rows: the group's page, with the card's Save in its head. */
export const DrillInRows: Story = {
  play: async ({ canvas, userEvent }) => {
    await userEvent.click(await rowOf(canvas, /^Time limit per chapter/))
    const field = await canvas.findByRole('textbox', { name: 'Time limit per chapter' })
    await expect(canvas.queryByRole('switch', { name: 'Check quiet series less often' })).toBeNull()
    await userEvent.clear(field)
    await userEvent.type(field, '45')
    // The strip over the rows says it as well, for when they are back.
    await waitFor(() => expect(canvas.getAllByText('Time limit per chapter is not saved').filter((el) => el.closest('[hidden]') === null)).toHaveLength(1))
    await expect(await canvas.findByRole('button', { name: 'Save' })).toBeVisible()
  },
}

/** The same after the way back: the rows show what waits, and a strip above them has the Save. */
export const UnsavedInRows: Story = {
  play: async (context) => {
    await DrillInRows.play!(context)
    const { canvas, userEvent } = context
    await userEvent.click(canvas.getByRole('button', { name: 'Back Time limit per chapter' }))
    await expect(await rowOf(canvas, /^Time limit per chapter 45 minutes/)).toHaveFocus()
    await expect(await canvas.findByRole('button', { name: 'Save' })).toBeVisible()
  },
}

/** A field among the rows: the Save comes above it, and it stays where it is under the finger. */
export const TypingInRows: Story = {
  render: () => (
    <div style={{ minHeight: '200vh' }}>
      <SettingsGroup section="queue">
        <SettingsPlace entry="read-cleanup" as="rows">
          <ReadFileCleanupSection />
        </SettingsPlace>
      </SettingsGroup>
    </div>
  ),
  play: async ({ canvas, userEvent }) => {
    const field = await canvas.findByRole('textbox', { name: 'Days after reading' })
    await waitFor(() => expect(field).toBeEnabled())
    const before = field.getBoundingClientRect().top
    await userEvent.type(field, '1')
    await expect(await canvas.findByRole('button', { name: 'Save' })).toBeVisible()
    await expect(Math.abs(field.getBoundingClientRect().top - before)).toBeLessThan(2)
  },
}

/** A drill inside a page: Back goes through both. */
export const DrillOnAPage: Story = {
  render: () => (
    <SettingsGroup section="queue">
      <SettingsPlace entry="downloads" as="page">
        <DownloadQueueSection />
      </SettingsPlace>
    </SettingsGroup>
  ),
  play: async ({ canvas, userEvent }) => {
    await userEvent.click(await rowOf(canvas, /^Download queue/))
    await userEvent.click(await rowOf(canvas, /^Smart download/))
    await expect(await canvas.findByRole('textbox', { name: 'Chapters to fetch each time' })).toBeVisible()
  },
}

const withNew = (ids: string[], children: ReactNode) => <NewSettingsContext value={new Set(ids)}>{children}</NewSettingsContext>

/** New: a row's own entry, and one inside a closed row. */
export const NewOnRows: Story = {
  render: () => withNew(['stray-chapters', 'flaresolverr', 'madokami'], <FourWays />),
  play: async ({ canvas }) => {
    await expect(await rowOf(canvas, /^Madokami New/)).toBeVisible()
    await waitFor(() => expect(canvas.getAllByText('New')).toHaveLength(3))
  },
}

/** Everything in it is kept on this device, and a card with buttons and a state of its own. */
export const HeadingOfOneCard: Story = {
  render: () => (
    <>
      <SettingsGroup section="look">
        <SettingsPlace entry="appearance" as="rows">
          <SettingsSection id="appearance" title="Appearance" panelProps={{ p: 0 }}>
            <SettingsRows>
              <SettingRow icon={IconClock} label="Motion" value="Full" onOpen={() => {}} />
              <SettingRow icon={IconLock} label="Background" hint="Black saves power on an OLED screen." value="Ink" onOpen={() => {}} />
            </SettingsRows>
          </SettingsSection>
        </SettingsPlace>
      </SettingsGroup>
      <SettingsGroup section="connections">
        <SettingsPlace entry="source-proxy" as="rows">
          <SourceProxyCard />
        </SettingsPlace>
        <SettingsPlace entry="madokami" as="fold">
          <SettingsSection id="madokami" icon={IconPlugConnected} title="A name that is long enough to need the second line of a phone" summary="And what is set now, in a few words more than fit">
            Fields
          </SettingsSection>
        </SettingsPlace>
      </SettingsGroup>
    </>
  ),
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('This device')).toBeVisible()
  },
}

export const Phone: Story = { ...onPhone(), play: AllFourWays.play }
export const PhoneUnsavedOnThePage: Story = { ...onPhone(), play: UnsavedOnThePage.play }
export const PhoneUnsavedInAFold: Story = { ...onPhone(), play: UnsavedInAFold.play }
export const PhoneNotSaved: Story = { ...onPhone(), play: NotSavedOnAClosedRow.play }

const rightToLeft = (children: ReactNode) => (
  <DirectionProvider initialDirection="rtl" detectDirection={false}>
    <div dir="rtl" style={{ display: 'grid', gap: 32 }}>
      {children}
    </div>
  </DirectionProvider>
)
export const RightToLeft: Story = { render: () => rightToLeft(<FourWays />), play: AllFourWays.play }
export const RightToLeftOnThePage: Story = { render: () => rightToLeft(<FourWays />), play: UnsavedOnThePage.play }

/** A member: the entries that need an admin leave nothing behind. */
export const NothingToSee: Story = {
  parameters: { msw: settingsMsw(http.get(api('/settings/readcleanup'), () => HttpResponse.json({ enabled: true, days: 30, keepLast: true }))) },
  render: () => <MemberView />,
  play: async ({ canvas }) => {
    await expect(await rowOf(canvas, /^Clean up read chapters 30 days after reading/)).toBeVisible()
    await expect(canvas.queryByRole('heading', { name: 'Connections' })).toBeNull()
  },
}

function MemberView() {
  return (
    <SettingsShownContext value={new Set(['read-cleanup'])}>
      <SettingsGroup section="queue">
        <SettingsPlace entry="downloads" as="rows">
          <DownloadQueueSection />
        </SettingsPlace>
        <SettingsPlace entry="read-cleanup" as="page">
          <Cleanup />
        </SettingsPlace>
      </SettingsGroup>
      <SettingsGroup section="connections">
        <SettingsPlace entry="flaresolverr" as="fold">
          <FlareSolverrCard />
        </SettingsPlace>
      </SettingsGroup>
    </SettingsShownContext>
  )
}
