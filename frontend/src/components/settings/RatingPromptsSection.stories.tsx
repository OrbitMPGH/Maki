import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor, within } from 'storybook/test'
import { http } from 'msw'
import { settingsMsw } from '../../../.storybook/mocks/settings'
import { api, failWith, neverResolve } from '../../../.storybook/mocks/api'
import { expectSavedAtOnce, recordServer } from '../../../.storybook/mocks/record'
import { pastTheClaimWindow, toastsSaying } from '../../../.storybook/mocks/toasts'
import type { RatingPromptsSettings } from '../../api/hooks'
import { RatingPromptsSection } from './RatingPromptsSection'

const meta = {
  component: RatingPromptsSection,
  tags: ['ai-generated'],
  parameters: { layout: 'padded', msw: settingsMsw() },
  decorators: [
    (Story) => (
      <div style={{ maxWidth: 760 }}>
        <Story />
      </div>
    ),
  ],
} satisfies Meta<typeof RatingPromptsSection>

export default meta
type Story = StoryObj<typeof meta>

export const Default: Story = {
  play: async ({ canvas }) => {
    const ask = within(await canvas.findByRole('radiogroup', { name: 'Ask how a series is going' }))
    await expect(ask.getAllByRole('radio').map((radio) => (radio as HTMLInputElement).value)).toEqual(['never', 'sometimes', 'volumes'])
    await waitFor(() => expect(ask.getByRole('radio', { checked: true })).toBeEnabled())
  },
}

const prompts = recordServer<RatingPromptsSettings>('/settings/rating-prompts', { enabled: true, volumes: true })

export const SavesAtOnce: Story = {
  parameters: { msw: settingsMsw(...prompts.handlers) },
  beforeEach: prompts.reset,
  play: async ({ canvas, userEvent }) => {
    const volumes = await canvas.findByRole('radio', { name: 'Also each volume' })
    await expect(volumes).toBeChecked()
    await expectSavedAtOnce(
      { canvas, userEvent },
      prompts,
      () => userEvent.click(canvas.getByRole('radio', { name: 'Never' })),
      { enabled: false },
    )
    await waitFor(() => expect(volumes).toBeChecked())
    await expectSavedAtOnce(
      { canvas, userEvent },
      prompts,
      () => userEvent.click(canvas.getByRole('radio', { name: 'Now and then' })),
      { volumes: false },
    )
    await waitFor(() => expect(volumes).toBeChecked())
  },
}

/** A placeholder row while the settings load, not a choice that looks made. */
export const Loading: Story = {
  parameters: { msw: [http.get(api('/settings/rating-prompts'), () => neverResolve()), ...settingsMsw()] },
  play: async ({ canvas, canvasElement }) => {
    await waitFor(() => expect(canvasElement.querySelector('[aria-busy]')).not.toBeNull())
    await expect(canvas.queryByRole('radio')).toBeNull()
  },
}

/** A failed load says so with Retry instead of leaving the choice disabled for good. */
export const LoadFailed: Story = {
  parameters: {
    msw: [http.get(api('/settings/rating-prompts'), () => failWith(500, 'Settings store is offline')), ...settingsMsw()],
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText("Couldn't load your rating prompt settings")).toBeVisible()
    await expect(canvas.getByRole('button', { name: 'Retry' })).toBeVisible()
    await pastTheClaimWindow()
    await expect(toastsSaying('Settings store is offline')).toHaveLength(0)
  },
}
