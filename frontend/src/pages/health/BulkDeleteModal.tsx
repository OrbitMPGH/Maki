import { Checkbox, Stack, Text } from '@mantine/core'
import { useMemo, useState } from 'react'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import { plural } from '@lingui/core/macro'
import { ConfirmDialog } from '../../components/ui/ConfirmDialog'
import type { DeletePlan } from '../../lib/healthPicks'

/**
 * One confirmation for a whole batch of deletions.
 *
 * The single-file flow spends a review screen and a checkbox on this, and a batch has no less at
 * stake, so the count and the paths are put in front of the user before the checkbox unlocks the
 * button. The archives go; chapter records, Wanted flags and reading history do not.
 */
export function BulkDeleteModal({
  opened,
  close,
  plan,
  pending,
  onConfirm,
}: {
  opened: boolean
  close: () => void
  plan: DeletePlan
  pending: boolean
  onConfirm: () => void
}) {
  const { i18n } = useLingui()
  const [confirmed, setConfirmed] = useState(false)
  const files = [...plan.files, ...plan.spares]
  const count = files.length
  const fileCount = plan.files.length
  const spareCount = plan.spares.length
  // Every one is a spare copy, so no chapter loses anything. With other files among them that can't be
  // promised: one of those may be the copy a spare is identical to.
  const spares = fileCount === 0
  // Nothing is left on disk, so only records go.
  const records = count > 0 && plan.gone === count
  const dismiss = () => {
    setConfirmed(false)
    close()
  }

  // `plural` is the core macro, which reads the catalogue when it runs rather than subscribing.
  // `i18n.locale` in the deps is what makes these follow a language switch.
  const [title, confirmLabel] = useMemo(
    () => [
      records
        ? plural(count, { one: 'Clear # record?', other: 'Clear # records?' })
        : spares
          ? plural(count, { one: 'Delete # spare copy?', other: 'Delete # spare copies?' })
          : plural(count, { one: 'Delete # archive?', other: 'Delete # archives?' }),
      plural(count, {
        one: 'I confirm permanent deletion of # archive.',
        other: 'I confirm permanent deletion of # archives.',
      }),
    ],
    [count, records, spares, i18n.locale],
  )
  const keptLine = plan.kept.length > 0 && [
    {
      effect: 'stays' as const,
      label: <Plural value={plan.kept.length} one="# kept copy stays" other="# kept copies stay" />,
    },
  ]

  const wantedLine = {
    effect: 'stays' as const,
    label: <Trans>Chapter records, Wanted flags and reading history</Trans>,
    note: <Trans>Anything still wanted can be downloaded again.</Trans>,
  }

  return (
    <ConfirmDialog
      opened={opened}
      onClose={dismiss}
      title={title}
      status={
        records || spares || confirmed ? <Plural value={count} one="# file" other="# files" /> : <Trans>Tick the box to continue</Trans>
      }
      confirmLabel={
        records ? (
          <Plural value={count} one="Clear # record" other="Clear # records" />
        ) : spares ? (
          <Plural value={count} one="Delete spare copy" other="Delete # spare copies" />
        ) : (
          <Plural value={count} one="Delete # archive" other="Delete # archives" />
        )
      }
      confirmDisabled={!records && !spares && !confirmed}
      loading={pending}
      onConfirm={onConfirm}
      items={
        records
          ? [
              {
                effect: 'goes',
                label: <Plural value={count} one="# record of a file that is gone" other="# records of files that are gone" />,
                note: (
                  <Plural
                    value={count}
                    _1="Its chapters show as not downloaded. This can't be undone."
                    other="Their chapters show as not downloaded. This can't be undone."
                  />
                ),
              },
              ...(keptLine || []),
              wantedLine,
            ]
          : spares
            ? [
                {
                  effect: 'goes',
                  label: <Plural value={count} one="# spare copy, nothing is lost" other="# spare copies, nothing is lost" />,
                  note: (
                    <Trans>
                      <Plural value={count} one="No chapter reads from it" other="No chapter reads from them" />, so deleting
                      frees the space and clears the duplicate findings. This can't be undone.
                    </Trans>
                  ),
                },
                ...(keptLine || []),
              ]
            : [
                {
                  effect: 'goes',
                  label: <Plural value={fileCount} one="# archive" other="# archives" />,
                  note: (
                    <Plural
                      value={fileCount}
                      _1="Its chapters show as not downloaded. This can't be undone."
                      other="Their chapters show as not downloaded. This can't be undone."
                    />
                  ),
                },
                ...(spareCount > 0
                  ? [
                      {
                        effect: 'goes' as const,
                        label: <Plural value={spareCount} one="# spare copy" other="# spare copies" />,
                        note: <Trans>A spare copy whose only other copy goes with these files is refused and stays.</Trans>,
                      },
                    ]
                  : []),
                ...(keptLine || []),
                wantedLine,
              ]
      }
    >
      <Stack gap="md">
        <div className="confirm-files health-delete-files">
          {files.map((file) => (
            <div key={file.id} className="confirm-file">
              {file.relativePath}
            </div>
          ))}
        </div>
        {!records && !spares && (
          <Text size="sm" c="var(--ink-3)">
            <Trans>
              A file with an identical copy in the same series folder hands its chapters to that copy, and an
              archive already gone from disk only loses the record that says its chapters are downloaded.
            </Trans>
          </Text>
        )}
        {!records && !spares && (
          <Checkbox checked={confirmed} onChange={(e) => setConfirmed(e.currentTarget.checked)} label={confirmLabel} />
        )}
      </Stack>
    </ConfirmDialog>
  )
}
