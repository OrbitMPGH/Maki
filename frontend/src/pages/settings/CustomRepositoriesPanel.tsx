import { onVal } from '@/lib/events'
import { Muted, Hint, DefBtn, XsBtn } from '@/components/ui/Text'
import { useEffect, useState } from 'react'
import { Button, Group, List, Stack, Switch, Text, TextInput } from '@mantine/core'
import { IconRefresh, IconTrash } from '@/lib/icons'
import { ModalFooter, ModalNote } from '@/components/ui/ModalShell'
import { Panel } from '@/components/ui/Panel'
import { EmptyState } from '@/components/ui/EmptyState'
import { ListState, SkeletonRows } from '@/components/ui/ListState'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import { errorText } from '@/api/errorText'
import { languageName } from '@/api/titles'
import { formatDateTime } from '@/format'
import { ConfirmDialog } from '@/components/ui/ConfirmDialog'
import {
  failedStepsOf, identityChangeOf, useAddRepository, useApplyCustomSourceUpdate, useCustomRepositories,
  useCustomSourceUpdatePreview, useInstallFromRepository, useRefreshRepositories, useRemoveRepository,
  useSetRepositoryAutoUpdate, type CustomRepository, type CustomRepositoryEntry, type IdentityReason,
} from '@/api/customSources'
import { MetaList } from '@/components/ui/MetaList'
import { MonoValue } from '@/components/ui/MonoValue'
import { MODAL_SIZE } from '@/components/ui/modalSizes'
import { Tooltip } from '@/components/ui/Tooltip'
import { FormModal } from '@/components/FormModal'

function useReasonLabels(): Record<IdentityReason, string> {
  const { t } = useLingui()
  return {
    language: t`The language changes.`, host: t`The site's address changes.`, chapters: t`The sample series lists different chapter numbers or ids.`,
    imageHosts: t`Page images come from different hosts.`, unverified: t`Maki could not list the sample series under both versions to compare them.`,
  }
}

function IdentityConfirm({ error, onConfirm, loading }: { error: unknown; onConfirm: () => void; loading: boolean }) {
  const identity = identityChangeOf(error)
  const reasons = useReasonLabels()
  if (!identity) return null
  return (
    <ModalNote tone="warn">
      <Text size="sm" fw={600}>{identity.error}</Text>
      <List size="sm" spacing={2}> {identity.reasons.map((r) => <List.Item key={r}>{reasons[r] ?? r}</List.Item>)} </List>
      <Group justify="flex-end" mt="xs"><XsBtn loading={loading} onClick={onConfirm}><Trans>Go ahead anyway</Trans></XsBtn></Group>
    </ModalNote>
  )
}

export function CustomSourceUpdateDialog({ id, opened, onClose, onApplied }:  {
  id: string | null; opened: boolean; onClose: () => void; onApplied?: () => void;
}) {
  const { t } = useLingui()
  const preview = useCustomSourceUpdatePreview(opened ? id : null)
  const apply = useApplyCustomSourceUpdate()
  const identity = identityChangeOf(apply.error)
  useEffect(() => { apply.reset() }, [opened, id])
  function run(confirm: boolean) {
    if (!id) return
    apply.mutate({ id, confirm }, {
      onSuccess: () => { onApplied?.(); onClose() },
    })
  }
  return (
    <FormModal opened={opened} onClose={onClose} size={MODAL_SIZE.default} closeButtonProps={{ 'aria-label': t`Close` }} title={<Trans>Update {id}</Trans>} actions={<><DefBtn onClick={onClose}><Trans>Cancel</Trans></DefBtn>
        <Button onClick={() => run(false)} loading={apply.isPending && !identity} disabled={!preview.data || identity !== null}><Trans>Apply update</Trans></Button></>}>
      {preview.error && <ModalNote tone="danger">{errorText(preview.error)}</ModalNote>}
        {preview.data && (
          <>
            <Text size="sm"><Trans>Version {preview.data.fromVersion} to {preview.data.toVersion}. These parts of the definition change:</Trans></Text>
            <div className="hair-table-wrap">
              <table className="hair-table">
                <thead><tr><th><Trans>Field</Trans></th><th><Trans>Now and after</Trans></th></tr></thead>
                <tbody>
                  {preview.data.changedFields.map((field) => (
                    <tr key={field}>
                      <td style={{ fontFamily: 'var(--mantine-font-family-monospace)', verticalAlign: 'top', paddingTop: 10 }}>{field}</td>
                      <td style={{ paddingBlock: 8 }}>
                        <pre style={{ margin: 0, whiteSpace: 'pre-wrap', fontSize: 'var(--type-micro)', color: 'var(--ink-3)' }}>
                          {JSON.stringify(preview.data!.current[field] ?? null)}
                        </pre>
                        <pre style={{ margin: 0, whiteSpace: 'pre-wrap', fontSize: 'var(--type-micro)' }}>{JSON.stringify(preview.data!.next[field] ?? null)}</pre>
                      </td>
                    </tr>
                  ))}
                </tbody>
              </table>
            </div>
          </>
        )}
        {apply.error && !identity && <ModalNote tone="danger">{errorText(apply.error)}</ModalNote>}
        <IdentityConfirm error={apply.error} onConfirm={() => run(true)} loading={apply.isPending} />
    </FormModal>
  )
}

function EntryAction({ repository, entry, onUpdate }:  {
  repository: CustomRepository; entry: CustomRepositoryEntry; onUpdate: (id: string) => void;
}) {
  const install = useInstallFromRepository()
  const steps = failedStepsOf(install.error)
  const identity = identityChangeOf(install.error)
  const run = (confirm: boolean) => install.mutate({ url: repository.url, id: entry.id, confirm })
  let action
  switch (entry.state) {
    case 'available':
      action = <DefBtn size="compact-xs" loading={install.isPending} onClick={() => run(false)}><Trans>Install</Trans></DefBtn>
      break
    case 'installed':
      action = <Hint><Trans>Installed, version {entry.installedVersion}</Trans></Hint>
      break
    case 'updateAvailable':
      action = (<Button size="compact-xs" variant="light" onClick={() => onUpdate(entry.id)}><Trans>Update to version {entry.version}</Trans></Button>)
      break
    case 'detached':
      action = (
        <Group gap={6} justify="flex-end">
          <Hint><Trans>Edited locally</Trans></Hint>
          <DefBtn size="compact-xs" loading={install.isPending} onClick={() => run(false)}><Trans>Replace with repository version</Trans></DefBtn>
        </Group>
      )
      break
    case 'idTaken':
      action = <Text size="xs" c="var(--warn)"><Trans>Another custom source already has this id</Trans></Text>
      break
    default:
      action = <Hint><Trans>Needs a newer Maki</Trans></Hint>
  }
  return (
    <Stack gap={4} align="flex-end">
      {action}
      {install.error && !identity && (
        <Stack gap={2} align="flex-end">
          <Text size="xs" c="var(--danger)" ta="right"> {errorText(install.error)} </Text>
          {steps ?.filter((s) => s.status === 'failed')
            .map((s) => {
              const name = s.name
              const reason = s.error ?? ''
              return (
                <Text key={s.name} size="xs" c="var(--danger)" ta="right">
                  <Trans context="failed install step">
                    {name}: {reason}
                  </Trans>
                </Text>
              )
            })}
        </Stack>
      )}
      <IdentityConfirm error={install.error} onConfirm={() => run(true)} loading={install.isPending} />
    </Stack>
  )
}

function RepositoryCard({ repository, onUpdate }: { repository: CustomRepository; onUpdate: (id: string) => void }) {
  const { t } = useLingui()
  const autoUpdate = useSetRepositoryAutoUpdate()
  const refresh = useRefreshRepositories()
  const remove = useRemoveRepository()
  const [removing, setRemoving] = useState(false)
  const installed = repository.definitions.filter((d) => d.installedVersion !== null)
  return (
    <Panel p="md">
      <Stack gap="xs">
        <Group justify="space-between" align="flex-start">
          <div style={{ minWidth: 0, flex: '1 1 14rem' }}>
            <Text fw={600}>{repository.name}</Text>
            <MonoValue value={repository.url} copy wrap fz="var(--mantine-font-size-xs)" c="var(--ink-3)" />
          </div>
          <Group gap={6} wrap="nowrap">
            <DefBtn size="compact-xs" leftSection={<IconRefresh size={12} />} loading={refresh.isPending} onClick={() => refresh.mutate(repository.url)}>
              <Trans>Check now</Trans>
            </DefBtn>
            <Button size="compact-xs" variant="subtle" color="var(--danger)" leftSection={<IconTrash size={12} />} onClick={() => setRemoving(true)}><Trans>Remove</Trans></Button>
          </Group>
        </Group>
        <Tooltip label={t`Only a repository served over https can keep its sources up to date on its own.`} disabled={repository.secure} maw={260}>
          <div style={{ width: 'fit-content' }}>
            <Switch
              size="sm" label={t`Keep up to date`} description={t`Apply updates that pass their test and don't change chapter identity. Anything else waits for you.`}
              checked={repository.autoUpdate} disabled={!repository.secure} onChange={(e) => autoUpdate.mutate({ url: repository.url, autoUpdate: e.currentTarget.checked })}
            />
          </div>
        </Tooltip>
        <Hint>{repository.lastCheckedUtc ? <Trans>Last checked {formatDateTime(repository.lastCheckedUtc)}</Trans>: <Trans>Not checked yet</Trans>}</Hint>
        {repository.lastError && <ModalNote tone="warn">{repository.lastError}</ModalNote>}
        {(autoUpdate.error || refresh.error || remove.error) && (<ModalNote tone="danger">{errorText(autoUpdate.error ?? refresh.error ?? remove.error)}</ModalNote>)}
        {repository.definitions.length === 0 ? (<Muted><Trans>This repository lists no definitions.</Trans></Muted>) : (
          <div className="hair-table-wrap">
            <table className="hair-table">
              <tbody>
                {repository.definitions.map((entry) => (
                  <tr key={entry.id}>
                    <td>
                      <Text size="sm" fw={600} c="var(--ink-hi)">{entry.name}</Text>
                      <Text component="div" size="xs" c="var(--ink-3)">
                        <MetaList items={[languageName(entry.language) ?? entry.language, <Trans key="version">version {entry.version}</Trans>]} />
                      </Text>
                    </td>
                    <td data-end style={{ paddingBlock: 6 }}> <EntryAction repository={repository} entry={entry} onUpdate={onUpdate} /> </td>
                  </tr>
                ))}
              </tbody>
            </table>
          </div>
        )}
      </Stack>
      <ConfirmDialog
        opened={removing} onClose={() => setRemoving(false)} title={<Trans>Remove {repository.name}?</Trans>} confirmLabel={<Trans>Remove</Trans>}
        loading={remove.isPending} onConfirm={() => remove.mutate(repository.url, { onSuccess: () => setRemoving(false) })}
      >
        {installed.length === 0 ? (<Trans>Nothing was installed from it.</Trans>) : (
          <Stack gap={6}>
            <Text size="sm"><Trans>These keep working as hand-made custom sources, and no longer get updates:</Trans></Text>
            <List size="sm">{installed.map((d) => <List.Item key={d.id}>{d.name}</List.Item>)}</List>
          </Stack>
        )}
      </ConfirmDialog>
    </Panel>
  )
}

export function CustomRepositoriesPanel({ opened, onClose }: { opened: boolean; onClose: () => void }) {
  const { t } = useLingui()
  const repositoriesQuery = useCustomRepositories(opened)
  const repositories = repositoriesQuery.data
  const add = useAddRepository()
  const [url, setUrl] = useState('')
  const [updating, setUpdating] = useState<string | null>(null)
  return (
    <FormModal opened={opened} onClose={onClose} size={MODAL_SIZE.wide} closeButtonProps={{ 'aria-label': t`Close` }} title={<Trans>Repositories</Trans>} gap={false}>
      <Stack gap="md">
        <ModalNote tone="info">
          <Trans>
            Only add repositories you trust: a definition decides which site Maki reads.
          </Trans>
        </ModalNote>
        <Group align="flex-end" gap="xs" wrap="nowrap">
          <TextInput
            style={{ flex: 1 }} label={t`Repository address`} placeholder="https://example.com/maki-sources/index.json" value={url} onChange={onVal(setUrl)}
          />
          <Button onClick={() => add.mutate(url.trim(), { onSuccess: () => setUrl('') })} loading={add.isPending} disabled={!url.trim()}><Trans>Add</Trans></Button>
        </Group>
        {add.error && <ModalNote tone="danger">{errorText(add.error)}</ModalNote>}
        <ListState
          query={repositoriesQuery} skeleton={<SkeletonRows rows={2} height={120} gap={16} />} errorTitle={t`Couldn't load your repositories`}
          empty={<EmptyState compact framed mood="asleep" title={t`No repositories yet`} />}
        >
          <Stack gap="md">{repositories?.map((repository) => (<RepositoryCard key={repository.url} repository={repository} onUpdate={setUpdating} />))}</Stack>
        </ListState>
      </Stack>
      <ModalFooter status={ repositories && repositories.length > 0 ? <Plural value={repositories.length} one="# repository" other="# repositories" />: null }>
        <DefBtn onClick={onClose}><Trans>Done</Trans></DefBtn>
      </ModalFooter>
      <CustomSourceUpdateDialog id={updating} opened={updating !== null} onClose={() => setUpdating(null)} />
    </FormModal>
  )
}
