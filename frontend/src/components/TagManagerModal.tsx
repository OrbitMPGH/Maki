import { useState } from 'react'
import {
  ActionIcon,
  Badge,
  Button,
  ColorSwatch,
  Group,
  Popover,
  Stack,
  TextInput,
} from '@mantine/core'
import { IconCheck, IconPencil, IconPlus, IconTrash, IconX } from '../lib/icons'
import { Trans, Plural, useLingui } from '@lingui/react/macro'
import { useCreateTag, useDeleteTag, useTags, useUpdateTag } from '../api/hooks'
import { ConfirmDialog } from './ui/ConfirmDialog'
import { Modal } from './ui/Modal'
import { EmptyState } from './ui/EmptyState'
import { ListState, SkeletonRows } from './ui/ListState'
import { ModalHeading } from './ui/ModalShell'
import { MODAL_SIZE } from './ui/modalSizes'

const COLORS = ['blue', 'grape', 'teal', 'orange', 'violet', 'cyan', 'pink', 'lime', 'indigo', 'red', 'gray']

/** Library-wide tag admin: create, rename, recolour, delete. Deleting unlinks it everywhere. */
export function TagManagerModal({ opened, onClose }: { opened: boolean; onClose: () => void }) {
  const { t } = useLingui()
  const tagsQuery = useTags(opened)
  const tags = tagsQuery.data
  const createTag = useCreateTag()
  const updateTag = useUpdateTag()
  const deleteTag = useDeleteTag()

  const [newLabel, setNewLabel] = useState('')
  const [editingId, setEditingId] = useState<number | null>(null)
  const [editLabel, setEditLabel] = useState('')
  const [deleting, setDeleting] = useState<{ id: number; label: string; seriesCount: number } | null>(null)
  const deletingSeriesCount = deleting?.seriesCount ?? 0
  const deletingLabel = deleting?.label

  const create = () => {
    const label = newLabel.trim()
    if (!label) return
    createTag.mutate({ label }, { onSuccess: () => setNewLabel('') })
  }

  const saveLabel = (id: number) => {
    const label = editLabel.trim()
    if (!label) return setEditingId(null)
    updateTag.mutate({ id, label }, { onSuccess: () => setEditingId(null) })
  }

  return (
    <Modal
      opened={opened}
      onClose={onClose}
      size={MODAL_SIZE.narrow}
      title={
        <ModalHeading title={<Trans>Manage tags</Trans>} />
      }
    >
      <Stack gap="sm">
        <Group gap="xs">
          <TextInput
            aria-label={t`New tag…`}
            placeholder={t`New tag…`}
            value={newLabel}
            onChange={(e) => setNewLabel(e.currentTarget.value)}
            onKeyDown={(e) => e.key === 'Enter' && create()}
            style={{ flex: 1 }}
          />
          <Button
            leftSection={<IconPlus size={16} />}
            onClick={create}
            loading={createTag.isPending}
            disabled={!newLabel.trim()}
          >
            <Trans>Add</Trans>
          </Button>
        </Group>

        <ListState
          query={tagsQuery}
          skeleton={<SkeletonRows rows={4} height={28} gap={12} />}
          errorTitle={t`Couldn't load your tags`}
          empty={<EmptyState compact mood="asleep" title={t`No tags yet`} />}
        >
          <div>
            {(tags ?? []).map((tag) => {
              const { id, label, color, seriesCount } = tag
              return (
                <div key={id} className="tag-manager-row">
                  {editingId === id ? (
                    <>
                      <TextInput
                        aria-label={t`Rename ${label}`}
                        // Mantine closes the dialog on a window capture listener; this attribute makes it skip the field.
                        data-mantine-stop-propagation="true"
                        value={editLabel}
                        onChange={(e) => setEditLabel(e.currentTarget.value)}
                        onKeyDown={(e) => {
                          if (e.key === 'Enter') saveLabel(id)
                          else if (e.key === 'Escape') {
                            // Cancels the rename, not the whole dialog.
                            e.stopPropagation()
                            setEditingId(null)
                          }
                        }}
                        size="xs"
                        style={{ flex: 1 }}
                        autoFocus
                      />
                      <ActionIcon variant="subtle" color="var(--ok)" onClick={() => saveLabel(id)} aria-label={t`Save`}>
                        <IconCheck size={16} />
                      </ActionIcon>
                      <ActionIcon variant="subtle" color="var(--neutral)" onClick={() => setEditingId(null)} aria-label={t`Cancel`}>
                        <IconX size={16} />
                      </ActionIcon>
                    </>
                  ) : (
                    <>
                      <Popover position="bottom-start" withArrow>
                        <Popover.Target>
                          <Badge
                            size="sm"
                            color={color}
                            variant="light"
                            style={{ cursor: 'pointer' }}
                            role="button"
                            tabIndex={0}
                            aria-label={t`Change the colour of ${label}`}
                            data-tip={t`Change colour`}
                            onKeyDown={(e) => {
                              if (e.key === 'Enter' || e.key === ' ') {
                                e.preventDefault()
                                e.currentTarget.click()
                              }
                            }}
                          >
                            {label}
                          </Badge>
                        </Popover.Target>
                        <Popover.Dropdown p="xs">
                          <Group gap={6} maw={200}>
                            {COLORS.map((c) => (
                              <ColorSwatch
                                key={c}
                                component="button"
                                color={`var(--mantine-color-${c}-6)`}
                                size={20}
                                style={{
                                  cursor: 'pointer',
                                  // A ring, not an outline, so the focus outline still shows on the chosen colour.
                                  boxShadow: c === color ? '0 0 0 2px var(--ink-hi)' : undefined,
                                }}
                                aria-pressed={c === color}
                                aria-label={t`Colour ${c}`}
                                onClick={() => updateTag.mutate({ id, color: c })}
                              />
                            ))}
                          </Group>
                        </Popover.Dropdown>
                      </Popover>
                      <span className="tag-manager-count">
                        <Plural value={seriesCount} one="# series" other="# series" />
                      </span>
                      <Group gap={2} wrap="nowrap" className="tag-manager-actions">
                        <ActionIcon
                          variant="subtle"
                          color="var(--ink-3)"
                          onClick={() => {
                            setEditingId(id)
                            setEditLabel(label)
                          }}
                          aria-label={t`Rename ${label}`}
                        >
                          <IconPencil size={16} />
                        </ActionIcon>
                        <ActionIcon
                          variant="subtle"
                          color="var(--danger)"
                          className="tag-manager-delete"
                          onClick={() => setDeleting({ id, label, seriesCount })}
                          aria-label={t`Delete ${label}`}
                        >
                          <IconTrash size={16} />
                        </ActionIcon>
                      </Group>
                    </>
                  )}
                </div>
              )
            })}
          </div>
        </ListState>
      </Stack>

      <ConfirmDialog
        opened={deleting !== null}
        onClose={() => setDeleting(null)}
        title={deletingLabel ? t`Delete ${deletingLabel}?` : <Trans>Delete this tag?</Trans>}
        confirmLabel={<Trans>Delete tag</Trans>}
        loading={deleteTag.isPending}
        onConfirm={() => deleting && deleteTag.mutate(deleting.id, { onSuccess: () => setDeleting(null) })}
      >
        <Plural
          value={deletingSeriesCount}
          one="It comes off # series. This can't be undone."
          other="It comes off # series. This can't be undone."
        />
      </ConfirmDialog>
    </Modal>
  )
}
