import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor, within } from 'storybook/test'
import { settingsMsw } from '../../../.storybook/mocks/settings'
import { expectSavedAtOnce, recordServer } from '../../../.storybook/mocks/record'
import { toastsSaying } from '../../../.storybook/mocks/toasts'
import type { RatingSettings } from '../../api/ratings'
import { RatingsSection } from './RatingsSection'

const ratings = recordServer<RatingSettings>('/settings/ratings', {
  precision: 'decimal',
  categories: [
    { key: 'art', name: null, enabled: true, weight: 2 },
    { key: 'story', name: null, enabled: false, weight: 1 },
    { key: 'c-humour', name: 'Humour', enabled: true, weight: 0.5 },
  ],
})

const meta = {
  component: RatingsSection,
  tags: ['ai-generated'],
  parameters: { layout: 'padded', msw: settingsMsw(...ratings.handlers) },
  beforeEach: ratings.reset,
  decorators: [
    (Story) => (
      <div style={{ maxWidth: 760 }}>
        <Story />
      </div>
    ),
  ],
} satisfies Meta<typeof RatingsSection>

export default meta
type Story = StoryObj<typeof meta>

/** The precision shares its record with the categories, so those go along unchanged. */
export const PrecisionSavesAtOnce: Story = {
  play: async ({ canvas, userEvent }) => {
    await waitFor(() => expect(canvas.getByRole('radio', { name: 'One decimal' })).toBeChecked())
    await expectSavedAtOnce(
      { canvas, userEvent },
      ratings,
      () => userEvent.click(canvas.getByRole('radio', { name: 'Whole numbers' })),
      { precision: 'whole' },
    )
  },
}

export const NotSaved: Story = {
  play: async ({ canvas, userEvent }) => {
    await waitFor(() => expect(canvas.getByRole('radio', { name: 'One decimal' })).toBeChecked())
    ratings.fail()
    await userEvent.click(canvas.getByRole('radio', { name: 'Whole numbers' }))
    await expect(await canvas.findByText('Not saved. The disk is full')).toBeVisible()
    await expect(canvas.getByRole('radio', { name: 'One decimal' })).toBeChecked()
    await expect(toastsSaying('The disk is full')).toHaveLength(0)
  },
}

/** The row says which categories count, and opens the window that changes them. */
export const OpensTheCategories: Story = {
  play: async ({ canvas, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Breakdown categories Art and Humour' }))
    const dialog = within(await within(document.body).findByRole('dialog', { name: 'Breakdown categories' }))
    await userEvent.click(await dialog.findByRole('switch', { name: 'Story' }))
    await waitFor(() => expect(ratings.stored().categories[1].enabled).toBe(true))
    await expect(ratings.stored().precision).toBe('decimal')
  },
}
