import { Button, Checkbox, Group, Image, SimpleGrid, Stack, Text } from '@mantine/core'
import { useState } from 'react'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import { plural } from '@lingui/core/macro'
import { Modal } from '../../components/ui/Modal'
import { useHealthAction, useHealthData, type OperationDetail } from '../../api/health'
import { MetaList } from '../../components/ui/MetaList'
import { Panel } from '../../components/ui/Panel'
import { PanelTitle } from '../../components/ui/PanelTitle'
import { ModalFooter, ModalHeading } from '../../components/ui/ModalShell'
import { Note } from '../../components/ui/Note'
import { MonoValue } from '../../components/ui/MonoValue'
import { formatDateTime } from '../../format'
import { MODAL_SIZE } from '../../components/ui/modalSizes'
import { bytes, chapterSpan, color, FINISHED_STATES, RUNNING_STATES } from './shared'
import { ReviewSkeleton, Status } from './parts'

export function OperationReview({ id, close, open }: { id: number; close: () => void; open: (id: number) => void }) {
  const { t } = useLingui()
  const { data, error } = useHealthData<OperationDetail>(`/operations/${id}`, true, (detail) =>
    detail && RUNNING_STATES.includes(detail.operation.status) ? 3000 : false,
  )
  const action = useHealthAction()
  const [confirm, setConfirm] = useState(false)
  const [reset, setReset] = useState(false)
  const chaptersCount = data?.chapters.length ?? 0
  const finished = !!data && FINISHED_STATES.includes(data.operation.status)
  const chapterLabel =
    (data && chapterSpan(data.chapters)) ?? plural(chaptersCount, { one: '# chapter', other: '# chapters' })
  const relinkPath = data?.relinkTo?.relativePath ?? ''

  return (
    <Modal
      opened
      onClose={close}
      title={<ModalHeading title={finished ? t`Operation details` : t`Review operation`} />}
      size={MODAL_SIZE.xwide}
      phone="full"
    >
      <Stack gap="lg">
        {(error ?? action.error) && <Note tone="danger" role="alert">{(error ?? action.error)?.message}</Note>}
        {!data ? (
          <ReviewSkeleton />
        ) : (
          <div className="health-review">
            <div className="health-review-column">
              {data.operation.error && <Note tone="danger" role="alert">{data.operation.error}</Note>}
              {finished ? (
                <OperationOutcome detail={data} />
              ) : data.operation.kind === 'delete' ? (
                <Note
                  tone={data.file.size < 0 || data.relinkTo || chaptersCount === 0 ? 'warn' : 'danger'}
                  role={data.file.size < 0 || data.relinkTo || chaptersCount === 0 ? undefined : 'alert'}
                >
                  {data.file.size < 0 ? (
                    <Trans>
                      This file is already gone from disk, so nothing is deleted. It drops the record that
                      still links these chapters to it, so they stop reading as downloaded.
                    </Trans>
                  ) : data.relinkTo ? (
                    plural(chaptersCount, {
                      one: `This permanently deletes the archive. ${chapterLabel} then reads from the identical copy at ${relinkPath}, so nothing becomes unavailable.`,
                      other: `This permanently deletes the archive. ${chapterLabel} then read from the identical copy at ${relinkPath}, so nothing becomes unavailable.`,
                    })
                  ) : chaptersCount > 0 ? (
                    plural(chaptersCount, {
                      one: `This permanently deletes the archive, and ${chapterLabel} reads from it. It will show as not downloaded. Chapter records and reading history remain.`,
                      other: `This permanently deletes the archive, and ${chapterLabel} read from it. They will show as not downloaded. Chapter records and reading history remain.`,
                    })
                  ) : (
                    <Trans>This permanently deletes the archive. No chapter reads from it.</Trans>
                  )}{' '}
                  {!data.relinkTo && data.chapters.some((c) => c.wanted) && (
                    <Trans>Wanted chapters may be downloaded again by existing automation.</Trans>
                  )}
                </Note>
              ) : (
                <>
                  <Text size="sm" c="var(--ink-3)">
                    <Trans>Review every candidate before applying. Originals remain unchanged until approval.</Trans>
                  </Text>
                  {data.candidates.map((candidate) => {
                    const chapter = data.chapters.find((c) => c.id === candidate.chapterId)
                    const chapterName = (chapter && (chapterSpan([chapter]) ?? chapter.title)) || t`Chapter`
                    const pageCount = candidate.analysis.pages.length
                    return (
                      <Panel key={candidate.chapterId} p="md">
                        <Group justify="space-between" wrap="nowrap" className="panel-title-row">
                          <PanelTitle>
                            <Trans>
                              {chapterName}: <Plural value={pageCount} one="# page" other="# pages" />
                            </Trans>
                          </PanelTitle>
                          <Status value={candidate.analysis.status} />
                        </Group>
                        {candidate.analysis.problems.map((p, i) => (
                          <Text key={i} c={color(p.severity)} size="sm">
                            {p.message}
                          </Text>
                        ))}
                        <SimpleGrid cols={{ base: 1, sm: 2 }}>
                          {candidate.analysis.pages.slice(0, 4).map((p, index) => {
                            const pageNumber = index + 1
                            return (
                              <Image
                                key={p.name}
                                h={200}
                                fit="contain"
                                className="health-page-preview"
                                src={`/api/v1/health/operations/${id}/candidates/${candidate.chapterId}/pages/${index}`}
                                alt={t`Candidate page ${pageNumber}`}
                              />
                            )
                          })}
                        </SimpleGrid>
                      </Panel>
                    )
                  })}
                </>
              )}
            </div>

            <div className="health-review-column">
              <Panel p="md">
                <Status value={data.operation.status} />
                <Text size="xs" c="var(--ink-3)" mt="xs" component="div">
                  <Trans>Operation</Trans> <MonoValue value={String(id)} copy />
                </Text>
                <Text fw={600} mt="sm" component="div">
                  <MonoValue value={data.file.relativePath} copy />
                </Text>
                <Text component="div" size="sm" c="var(--ink-3)" mt={4}>
                  <MetaList
                    items={[
                      bytes(data.file.size, t`Missing`),
                      <Plural key="chapters" value={chaptersCount} one="# affected chapter" other="# affected chapters" />,
                    ]}
                  />
                </Text>
              </Panel>

              {!finished && (data.operation.status === 'review' || (data.operation.kind === 'repair' && data.requiresReset)) && (
                <Panel p="md">
                  <Stack gap="sm">
                    {data.operation.kind === 'repair' && data.requiresReset && (
                      <Checkbox
                        checked={reset}
                        onChange={(e) => setReset(e.currentTarget.checked)}
                        label={t`Reset bookmarks and resume positions for affected chapters across all users. Completed status and reading history are preserved.`}
                      />
                    )}
                    {data.operation.status === 'review' && (
                      <Checkbox
                        checked={confirm}
                        onChange={(e) => setConfirm(e.currentTarget.checked)}
                        label={
                          data.operation.kind !== 'delete'
                            ? t`I approve applying these replacement files.`
                            : data.file.size < 0
                              ? t`I confirm removing the file links for this missing archive.`
                              : t`I confirm permanent deletion of this archive and all its file links.`
                        }
                      />
                    )}
                  </Stack>
                </Panel>
              )}
            </div>
          </div>
        )}
      </Stack>
      {data && (
        <ModalFooter
          status={<Plural value={chaptersCount} one="# affected chapter" other="# affected chapters" />}
        >
          {finished ? (
            <>
              <Button
                variant="default"
                loading={action.isPending && action.variables?.path.endsWith('/dismiss')}
                onClick={() => action.mutate({ path: `/operations/${id}/dismiss` }, { onSuccess: close })}
              >
                <Trans>Dismiss</Trans>
              </Button>
              {data.retryable && (
                <Button
                  loading={action.isPending && action.variables?.path.endsWith('/retry')}
                  onClick={() =>
                    action.mutate({ path: `/operations/${id}/retry` }, { onSuccess: (next) => open(next.id) })
                  }
                >
                  <Trans>Retry</Trans>
                </Button>
              )}
            </>
          ) : (
            <>
              <Button
                variant="default"
                loading={action.isPending && action.variables?.path.endsWith('/cancel')}
                disabled={action.isPending}
                onClick={() => action.mutate({ path: `/operations/${id}/cancel` }, { onSuccess: close })}
              >
                <Trans>Cancel operation</Trans>
              </Button>
              {data.operation.status === 'review' && (
                <Button
                  color={data.operation.kind === 'delete' ? 'var(--danger-fill)' : undefined}
                  loading={action.isPending && action.variables?.path.endsWith('/apply')}
                  disabled={action.isPending || !confirm || (data.operation.kind === 'repair' && data.requiresReset && !reset)}
                  onClick={() =>
                    action.mutate(
                      {
                        path: `/operations/${id}/apply`,
                        body: { version: data.operation.version, confirmed: confirm, resetPositions: reset },
                      },
                      { onSuccess: close },
                    )
                  }
                >
                  {data.operation.kind !== 'delete' ? (
                    <Trans>Apply replacement</Trans>
                  ) : data.file.size < 0 ? (
                    <Trans>Remove the record</Trans>
                  ) : (
                    <Trans>Permanently delete</Trans>
                  )}
                </Button>
              )}
            </>
          )}
        </ModalFooter>
      )}
    </Modal>
  )
}

/** What a finished operation did, in place of the review it no longer needs. */
function OperationOutcome({ detail }: { detail: OperationDetail }) {
  const { operation, file, retryable } = detail
  const requested = formatDateTime(operation.createdAt)
  const finishedAt = operation.finishedAt ? formatDateTime(operation.finishedAt) : null
  return (
    <Stack gap="xs">
      <Text>
        {operation.status === 'completed' ? (
          operation.kind !== 'delete' ? (
            <Trans>The replacement was applied.</Trans>
          ) : file.size < 0 ? (
            <Trans>The record of the missing archive was removed.</Trans>
          ) : (
            <Trans>The archive was deleted.</Trans>
          )
        ) : operation.status === 'cancelled' ? (
          <Trans>Cancelled. Nothing in the library was changed.</Trans>
        ) : (
          <Trans>Nothing in the library was changed.</Trans>
        )}
      </Text>
      {operation.status === 'failed' && (
        <Text size="sm" c="var(--ink-3)">
          {retryable ? (
            <Trans>The file has not changed since, so you can run this again.</Trans>
          ) : (
            <Trans>The file has changed or is gone since, so this cannot run again.</Trans>
          )}
        </Text>
      )}
      <Text size="sm" c="var(--ink-3)">
        {finishedAt ? (
          <Trans>
            Requested {requested}, finished {finishedAt}
          </Trans>
        ) : (
          <Trans>Requested {requested}</Trans>
        )}
      </Text>
    </Stack>
  )
}
