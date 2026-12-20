import { useMemo, useState, type CSSProperties } from 'react'
import { TagsInput, Title } from '@mantine/core'
import { errorText } from '../api/errorText'
import { Note } from './ui/Note'
import { useCreateTag, useSetSeriesTags, useTags } from '../api/hooks'
import { Trans, useLingui } from '@lingui/react/macro'

export function SeriesTagsEditor({ seriesId, tagIds }: { seriesId: number; tagIds: number[] }) {
  const { t } = useLingui()
  const { data: tags } = useTags()
  const createTag = useCreateTag({ silent: true })
  const setSeriesTags = useSetSeriesTags()
  const [editing, setEditing] = useState(false)
  const [failure, setFailure] = useState<string | null>(null)
  const assigned = useMemo(() => (tags ?? []).filter((t) => tagIds.includes(t.id)), [tags, tagIds])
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
    } catch (err) { const detail = errorText(err); setFailure(t`Failed to update tags: ${detail}`) }
  }
  if (!editing) {
    return (
      <div>
        <Title order={4} fz="var(--type-body)" mb={10}><Trans>Your tags</Trans></Title>
        <div className="tag-chips">
          {assigned.map((tag) => (
            <span key={tag.id} className="tag-chip" style={{ '--bucket': `var(--mantine-color-${tag.color}-6)` } as CSSProperties}>
              <i className="tag-dot" />
              <span>{tag.label}</span>
            </span>
          ))}
          <button type="button" className="tag-more" onClick={() => setEditing(true)}>{assigned.length > 0 ? <Trans>Edit</Trans> : <Trans>+ Add tags</Trans>}</button>
        </div>
        {failure && (<Note tone="danger" role="alert" mt> {failure} </Note>)}
      </div>
    )
  }
  return (
    <TagsInput
      label={t`Your tags`} description={t`Press Enter to create a new tag`} data={(tags ?? []).map((tag) => tag.label)}
      value={assigned.map((tag) => tag.label)} onChange={(labels) => void apply(labels)} onBlur={() => setEditing(false)} error={failure}
      disabled={setSeriesTags.isPending || createTag.isPending} clearable autoFocus maw={480}
    />
  )
}
