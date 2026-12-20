import { Button, Group, Stack, Text } from '@mantine/core'
import { Trans } from '@lingui/react/macro'
import { IconTrash } from '../lib/icons'

export function PermanentDeleteFallback({ onConfirm, loading }: { onConfirm: () => void; loading?: boolean }) {
  return (
    <Stack gap="xs">
      <Text size="sm" c="var(--danger)">
        <Trans>
          These files cannot go to the recycle bin. You can delete them permanently instead, and they
          cannot be restored afterwards.
        </Trans>
      </Text>
      <Group justify="flex-end">
        <Button variant="light" color="var(--danger)" leftSection={<IconTrash size={16} />} loading={loading} onClick={onConfirm}><Trans>Delete permanently</Trans></Button>
      </Group>
    </Stack>
  )
}
