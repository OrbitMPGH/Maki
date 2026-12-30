import { Button, Text, Textarea } from '@mantine/core'
import { Trans, useLingui } from '@lingui/react/macro'
import { IconThumbUp } from '../../lib/icons'
import { PanelTitle } from '../ui/PanelTitle'
import { TimeAgo } from '../ui/TimeAgo'

/** In the place of the request form when somebody here asked for the series already. It never says who. */
export function JoinRequest({
  asked,
  note,
  onNote,
  onJoin,
  onOther,
  pending,
}: {
  /** When they asked. */
  asked: string
  note: string
  onNote: (value: string) => void
  onJoin: () => void
  /** Ask for some of the chapters instead, which is a request of its own. */
  onOther: () => void
  pending: boolean
}) {
  const { t } = useLingui()
  return (
    <>
      <PanelTitle order={2}>
        <Trans>Someone here asked for this</Trans>
      </PanelTitle>
      <Text size="xs" c="var(--ink-3)" className="panel-title-note">
        <Trans comment="When somebody asked for this series, such as Asked 3h ago. The answer is the admin's.">
          Asked <TimeAgo value={asked} />. The answer reaches you too.
        </Trans>
      </Text>
      <Textarea
        mt="sm"
        label={t`Note (optional)`}
        placeholder={t`Anything the admin should know`}
        value={note}
        onChange={(e) => onNote(e.currentTarget.value)}
        // The server refuses a longer note (error.requests.noteTooLong).
        maxLength={1000}
        autosize
        minRows={2}
        maxRows={4}
      />
      <Button fullWidth mt="sm" leftSection={<IconThumbUp size={16} />} onClick={onJoin} loading={pending}>
        <Trans comment="Button: I want this series as well">Me too</Trans>
      </Button>
      <Button fullWidth mt={4} size="xs" variant="subtle" onClick={onOther} disabled={pending}>
        <Trans>Ask for some chapters only</Trans>
      </Button>
    </>
  )
}
