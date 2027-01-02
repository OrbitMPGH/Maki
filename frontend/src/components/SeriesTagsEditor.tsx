import { useMemo, useState, type CSSProperties } from 'react'
import { TagsInput } from '@mantine/core'
import { errorText } from '../api/errorText'
import { Note } from './ui/Note'
import { PanelTitle } from './ui/PanelTitle'
import { useAuth } from '../auth/AuthProvider'
import { useCreateTag, useSetSeriesTags, useTags } from '../api/hooks'
import { Trans, useLingui } from '@lingui/react/macro'

/**
 * Tag assignment for a single series. Works in labels rather than ids because the input has to
 * create as you type: unknown labels are created first (the create endpoint is idempotent, so a
 * label that already exists just comes back), then the whole set is written in one PUT.
 */
export function SeriesTagsEditor({ seriesId, tagIds }: { seriesId: number; tagIds: number[] }) {
  const { t } = useLingui()
  const canEdit = useAuth().can('ManageTags')
  const { data: tags } = useTags()
  const createTag = useCreateTag({ silent: true })
  const setSeriesTags = useSetSeriesTags()
  const [editing, setEditing] = useState(false)
  // A failed change leaves its reason under the tags until the next change, so Edit is the retry.
  const [failure, setFailure] = useState<string | null>(null)

  const assigned = useMemo(
    () => (tags ?? []).filter((t) => tagIds.includes(t.id)),
    [tags, tagIds],
  )

  const apply = async (labels: string[]) => {
    setFailure(null)
    try {
      const byLabel = new Map((tags ?? []).map((t) => [t.label.toLowerCase(), t]))
      const ids: number[] = []
      for (const raw of labels) {
        const label = raw.trim()
        if (!label) continue
        const existing = byLabel.get(label.toLowerCase())
        ids.push(existing ? existing.id : (await createTag.mutateAsync({ label })).id)
      }
      await setSeriesTags.mutateAsync({ seriesId, tagIds: [...new Set(ids)] })
    } catch (err) {
      const detail = errorText(err)
      setFailure(t`Failed to update tags: ${detail}`)
    }
  }

  if (!editing) {
    // Same chips as the provider tags right above, so the two lists read as one system and the
    // labels are what tells them apart. The dot keeps carrying the colour the user picked.
    return (
      <div>
        <PanelTitle>
          <Trans>Your tags</Trans>
        </PanelTitle>
        <div className="tag-chips">
          {assigned.map((tag) => (
            <span
              key={tag.id}
              className="tag-chip"
              style={{ '--bucket': `var(--mantine-color-${tag.color}-6)` } as CSSProperties}
            >
              <i className="tag-dot" />
              <span>{tag.label}</span>
            </span>
          ))}
          {canEdit && (
            <button type="button" className="tag-more" onClick={() => setEditing(true)}>
              {assigned.length > 0 ? <Trans>Edit</Trans> : <Trans>+ Add tags</Trans>}
            </button>
          )}
        </div>
        {failure && (
          <Note tone="danger" role="alert" mt>
            {failure}
          </Note>
        )}
      </div>
    )
  }

  return (
    <TagsInput
      label={t`Your tags`}
      description={t`Press Enter to create a new tag`}
      data={(tags ?? []).map((tag) => tag.label)}
      value={assigned.map((tag) => tag.label)}
      onChange={(labels) => void apply(labels)}
      onBlur={() => setEditing(false)}
      error={failure}
      disabled={setSeriesTags.isPending || createTag.isPending}
      clearable
      autoFocus
      maw={480}
    />
  )
}
