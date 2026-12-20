import { Muted, DefBtn } from '@/components/ui/Text'
import { useState } from 'react'
import { Anchor, Button, Skeleton, Stack, Text } from '@mantine/core'
import { Link } from 'react-router-dom'
import { warnToast, okToast } from '@/lib/toast'
import { Trans, Plural, useLingui } from '@lingui/react/macro'
import { t as now } from '@lingui/core/macro'
import { useRenameSeries, useSeriesRenamePreview } from '@/api/hooks'
import { ApiError } from '@/api/client'
import { errorText } from '@/api/errorText'
import { Callout } from './ui/Callout'
import { MODAL_SIZE } from './ui/modalSizes'
import { EmptyState } from './ui/EmptyState'
import { ListError, listState } from './ui/ListState'
import { FormModal } from './FormModal'

const NAMING_SETTINGS = '/settings?tab=library&s=naming'

function changedPart(from: string, to: string): [string, string, string] {
  const a = Array.from(from)
  const b = Array.from(to)
  let start = 0
  while (start < a.length && start < b.length && a[start] === b[start]) start++
  let end = 0
  while (end < a.length - start && end < b.length - start && a[a.length - 1 - end] === b[b.length - 1 - end]) end++
  return [b.slice(0, start).join(''), b.slice(start, b.length - end).join(''), b.slice(b.length - end).join('')]
}
const SHORT_CHANGE = 16

function RenameRow({ from, to }: { from: string; to: string }) {
  const [head, change, tail] = changedPart(from, to)
  return (
    <div className="rename-row">
      <span className="rename-from">{from}</span>
      <span className="rename-to">{head} {change && (<mark className="rename-change" data-short={change.length <= SHORT_CHANGE || undefined}> {change} </mark>)} {tail}</span>
    </div>
  )
}

export function RenameSeriesModal({ seriesId, opened, onClose }:  { seriesId: number; opened: boolean; onClose: () => void }) {
  const { t } = useLingui()
  const preview = useSeriesRenamePreview(seriesId, opened)
  const { data: plan, isLoading, refetch } = preview
  const phase = listState(preview)
  const rename = useRenameSeries(seriesId)
  const [refusal, setRefusal] = useState<{ fingerprint: string; message: string } | null>(null)
  const refused = refusal !== null && refusal.fingerprint === plan?.fingerprint ? refusal.message : null
  const conflicted = (plan?.conflicts.length ?? 0) > 0
  const fileCount = plan?.files.length ?? 0
  const chapterLanguageToken = '{Chapter Language}'
  return (
    <FormModal opened={opened} onClose={onClose} size={MODAL_SIZE.default} title={t`Rename files`} description={<Trans>Matches your naming formats. Only the highlighted parts change.</Trans>} gap="md" status={
          plan?.hasChanges && !conflicted ? (
            fileCount > 0 ? (<Plural value={fileCount} one="# file will be renamed" other="# files will be renamed" />) : (<Trans>The folder will be renamed</Trans>)
          ) : null
        } actions={<><DefBtn onClick={onClose}>{plan?.hasChanges ? <Trans>Cancel</Trans> : <Trans>Close</Trans>}</DefBtn>
        {plan?.hasChanges && (
          <Button
            loading={rename.isPending} disabled={conflicted || refused !== null}
            onClick={() =>
              rename.mutate(plan.fingerprint, {
                onError: (error) => {
                  if (error instanceof ApiError && error.code === 'error.seriesRename.planChanged') { warnToast(errorText(error)); void refetch(); return }
                  setRefusal({ fingerprint: plan.fingerprint, message: errorText(error) })
                },
                onSuccess: (result) => {
                  for (const warning of result.warnings) { warnToast(warning) }
                  okToast(now`Renamed`)
                  onClose()
                },
              })
            }
          >
            <Trans>Rename files</Trans>
          </Button>
        )}</>}>
      {isLoading && (<Stack gap="xs" aria-hidden> {[0, 1, 2, 3].map((i) => (<Skeleton key={i} h={12} w={i % 2 ? '70%' : '85%'} />))} </Stack>)}
        {phase === 'offline' && <EmptyState compact title={t`Not available offline`} />}
        {phase === 'error' && (<ListError title={t`Couldn't preview the renames`} error={preview.error} onRetry={refetch} />)}
        {plan && !plan.hasChanges && (<EmptyState compact mood="pleased" title={t`The folder and every file already match the current naming formats.`} />)}
        {conflicted && (
          <Callout tone="warn" title={<Trans>Two chapters want one name</Trans>}>
            {plan?.conflicts.map((c) => (<Text key={c} size="sm"> {c} </Text>))}
            <Muted mt={4}>
              <Trans>
                Add {chapterLanguageToken} to the chapter format to tell them apart.
              </Trans>{' '}
              <Anchor component={Link} to={NAMING_SETTINGS} size="sm"><Trans>Open naming formats</Trans></Anchor>
            </Muted>
          </Callout>
        )}
        {refused && (<Callout tone="danger" title={<Trans>Nothing was renamed</Trans>}><Text size="sm">{refused}</Text></Callout>)}
        {plan?.folderChanged && (<div><Text fw={600} size="sm" mb={4}><Trans>Folder</Trans></Text><RenameRow from={plan.folderFrom} to={plan.folderTo} /></div>)}
        {plan && plan.files.length > 0 && (
          <div>
            <Text fw={600} size="sm" mb={4}><Trans>Files</Trans></Text>
            <div className="rename-list">{plan.files.map((file) => (<RenameRow key={file.chapterFileId} from={file.from} to={file.to} />))}</div>
          </div>
        )}
    </FormModal>
  )
}
