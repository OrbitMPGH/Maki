import { Anchor, Checkbox, Group, Table, Text } from '@mantine/core'
import { useMergedRef } from '@mantine/hooks'
import { useRef } from 'react'
import { Trans, useLingui } from '@lingui/react/macro'
import type { HealthFile, HealthFilesPage } from '../../api/health'
import { IconChevronRight } from '../../lib/icons'
import { listRow } from '../../lib/useListKeys'
import { MonoValue } from '../../components/ui/MonoValue'
import { Panel } from '../../components/ui/Panel'
import { Reflow } from '../../components/ui/Reflow'
import { StatusDot } from '../../components/ui/StatusDot'
import { TimeAgo } from '../../components/ui/TimeAgo'
import { useLabel } from '../../i18n-context'
import { bytes, CASE_LABEL, COPY_ROLE, copyRole, FINDING_LABEL, tone } from './shared'
import { Status } from './parts'
import type { FileDetails } from './useFileDetails'
import type { FilesTabState } from './useFilesTab'

/** One row per file. The row is the button for the file's details. */
export function FileRows({ data, list, details }: { data: HealthFilesPage; list: FilesTabState; details: FileDetails }) {
  const { t } = useLingui()
  const { files, filesStale, pagePickBox, pagePicked, pickedOnPage, togglePage } = list
  const { listProps, rowState } = details.rows
  const body = useRef<HTMLTableSectionElement>(null)
  const bodyRef = useMergedRef(body, listProps.ref)
  return (
    <Panel
      p={0}
      className="table-panel filter-results"
      data-stale={files.isPlaceholderData || undefined}
      aria-busy={files.isPlaceholderData || undefined}
    >
      <Table.ScrollContainer minWidth={720}>
        {/* Fixed, so the archive path takes what the other columns leave and loses its middle. */}
        <Table highlightOnHover className="panel-table" layout="fixed">
          <Table.Thead>
            <Table.Tr>
              <Table.Th w={40}>
                <Checkbox
                  ref={pagePickBox}
                  aria-label={t`Select every file on this page`}
                  disabled={filesStale}
                  checked={pagePicked}
                  indeterminate={pickedOnPage > 0 && !pagePicked}
                  onChange={(e) => togglePage(e.currentTarget.checked)}
                />
              </Table.Th>
              <Table.Th>
                <Trans>Archive</Trans>
              </Table.Th>
              <Table.Th w={90}>
                <Trans>Size</Trans>
              </Table.Th>
              <Table.Th w={120}>
                <Trans>Status</Trans>
              </Table.Th>
              <Table.Th w={200}>
                <Trans>Findings</Trans>
              </Table.Th>
              <Table.Th w={40} />
            </Table.Tr>
          </Table.Thead>
          <Table.Tbody {...listProps} ref={bodyRef}>
            <Reflow within={body} kind="row">
              {data.items.map((file) => (
                <Row key={file.id} file={file} state={rowState(file.id)} list={list} openFile={details.openFile} />
              ))}
            </Reflow>
          </Table.Tbody>
        </Table>
      </Table.ScrollContainer>
    </Panel>
  )
}

function Row({
  file,
  state,
  list,
  openFile,
}: {
  file: HealthFile
  state: ReturnType<FileDetails['rows']['rowState']>
  list: FilesTabState
  openFile: (id: number) => void
}) {
  const { t } = useLingui()
  const renderLabel = useLabel()
  const { grouped, filesStale, rowEntries, selected, toggle, moves, fileCase } = list
  const { relativePath } = file
  const entries = rowEntries(file)
  const rowSelected = entries.every(([id]) => selected.has(id))
  const others = grouped ? (file.copies ?? []).filter((c) => c.id !== file.id) : []
  const foundAt = moves?.rows[String(file.id)]
  // Only worth a label while the list mixes cases.
  const fileCaseOf = !fileCase ? file.detail?.case : undefined
  return (
    <Table.Tr {...listRow(file.id, state)} data-reflow={`health-file:${file.id}`} data-selected={rowSelected || undefined}>
      <Table.Td>
        <Checkbox
          aria-label={grouped ? t`Select every copy of ${relativePath}` : t`Select ${relativePath}`}
          disabled={filesStale}
          checked={rowSelected}
          indeterminate={!rowSelected && entries.some(([id]) => selected.has(id))}
          onChange={(e) => toggle(entries, e.currentTarget.checked)}
        />
      </Table.Td>
      <Table.Td>
        <MonoValue value={relativePath} fz="var(--type-meta)" />
        {grouped ? (
          <ul className="health-copy-list">
            {others.length === 0 && (
              <li>
                <Text size="xs" c="var(--ink-3)">
                  <Trans>No other copy is left. Verify this file to clear the finding.</Trans>
                </Text>
              </li>
            )}
            {others.map((copy) => {
              const { relativePath: copyPath } = copy
              return (
                <li key={copy.id}>
                  <span className="health-copy-role" data-role={copyRole(copy)}>
                    {renderLabel(COPY_ROLE[copyRole(copy)])}
                  </span>
                  <Anchor
                    component="button"
                    type="button"
                    size="xs"
                    className="health-copy-link"
                    underline="hover"
                    disabled={filesStale}
                    aria-label={t`Review ${copyPath}`}
                    onClick={() => {
                      if (!filesStale) openFile(copy.id)
                    }}
                  >
                    {copyPath}
                  </Anchor>
                </li>
              )
            })}
          </ul>
        ) : (
          <Text size="xs" c="var(--ink-3)">
            {file.analyzedAt ? <TimeAgo value={file.analyzedAt} /> : <Trans>Not analyzed</Trans>}
          </Text>
        )}
        {foundAt && (
          <Text size="xs" c="var(--ink-3)" className="health-row-note">
            <span className="health-copy-role" data-role={foundAt.evidence === 'nameOnly' ? 'spare' : 'keep'}>
              {foundAt.evidence === 'nameOnly' ? <Trans>Possible match</Trans> : <Trans>Found</Trans>}
            </span>
            <span className="health-row-path">{foundAt.targetPath}</span>
          </Text>
        )}
        {fileCaseOf && (
          <Text size="xs" c="var(--ink-3)" className="health-row-note">
            <span className="health-copy-role">{renderLabel(CASE_LABEL[fileCaseOf])}</span>
          </Text>
        )}
      </Table.Td>
      <Table.Td>{bytes(file.size, t`Missing`)}</Table.Td>
      <Table.Td>
        <Status value={file.status} hint={file.status === 'partial'} />
      </Table.Td>
      <Table.Td>
        <Group gap="xs">
          {file.findings.map((f) => (
            <StatusDot key={f.id} tone={tone(f.severity)}>
              {renderLabel(FINDING_LABEL[f.kind] ?? f.kind)}
            </StatusDot>
          ))}
        </Group>
      </Table.Td>
      <Table.Td>
        <IconChevronRight size={16} className="health-row-chevron" aria-hidden />
      </Table.Td>
    </Table.Tr>
  )
}
