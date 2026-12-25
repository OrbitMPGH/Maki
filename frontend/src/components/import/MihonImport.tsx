import { useEffect, useRef, useState } from 'react'
import { Button, FileButton, FileInput, Group, Progress, Stack, Text } from '@mantine/core'
import { IconFileZip } from '../../lib/icons'
import { useMutation, useQueryClient } from '@tanstack/react-query'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import { ApiError } from '../../api/client'
import { errorText } from '../../api/errorText'
import { IMPORT_BATCH_SIZE } from '../../api/libraryImport'
import {
  importMihon,
  parseMihonBackup,
  resolveMihon,
  type MihonImportResult,
  type MihonParseResponse,
  type MihonResolveResult,
} from '../../api/mihonImport'
import { randomUUID } from '../../lib/uuid'
import { Callout } from '../ui/Callout'
import { Panel } from '../ui/Panel'
import { PanelTitle } from '../ui/PanelTitle'
import { MihonReview, type MihonImportOptions } from './MihonReview'
import { MihonSummary, type MihonOutcomeRow } from './MihonSummary'
import type { MihonGroup, MihonRow } from './mihonRows'

type Phase =
  | { kind: 'pick' }
  | { kind: 'resolving'; done: number; total: number }
  | { kind: 'resolveFailed'; done: number; total: number; message: string }
  | { kind: 'review' }
  | { kind: 'importing'; done: number; total: number }
  | { kind: 'done' }

const BACKUP_TYPES = '.tachibk,.proto.gz,.gz'
const MAX_BACKUP_MB = 100
const MAX_BACKUP_BYTES = MAX_BACKUP_MB * 1024 * 1024

/**
 * Importing a Mihon backup: upload, match every library manga to MangaBaka in batches, review, then
 * create the series in batches. The server is stateless, so each step is driven from here.
 */
export function MihonImport() {
  const { t } = useLingui()
  const queryClient = useQueryClient()
  const [file, setFile] = useState<File | null>(null)
  const [phase, setPhase] = useState<Phase>({ kind: 'pick' })
  const [parsed, setParsed] = useState<MihonParseResponse | null>(null)
  const [rows, setRows] = useState<MihonRow[]>([])
  const [error, setError] = useState<string | null>(null)
  const [outcomes, setOutcomes] = useState<MihonOutcomeRow[]>([])
  // What a failed resolve batch leaves behind: finished results and the offset to resume from.
  const partialRef = useRef<{ data: MihonParseResponse; results: Map<number, MihonResolveResult>; offset: number } | null>(
    null,
  )
  // Bumped to abandon a resolve or import loop that is still awaiting a batch (cancel, restart or unmount).
  const runRef = useRef(0)

  useEffect(
    () => () => {
      runRef.current++
    },
    [],
  )

  const reset = () => {
    parse.reset()
    setFile(null)
    setParsed(null)
    setRows([])
    setOutcomes([])
    setError(null)
    partialRef.current = null
    setPhase({ kind: 'pick' })
  }

  const sizeMessage = () =>
    t`That backup is larger than the ${MAX_BACKUP_MB} MB limit, so it can't be imported.`

  const finishResolve = (data: MihonParseResponse, results: Map<number, MihonResolveResult>) => {
    partialRef.current = null
    setRows(
      data.manga.map((manga) => ({
        manga,
        result: results.get(manga.index) ?? {
          index: manga.index,
          status: 'notFound',
          matchedBy: null,
          match: null,
          candidates: [],
          library: 'none',
          seriesId: null,
        },
      })),
    )
    setPhase({ kind: 'review' })
  }

  const resolveAll = async (
    data: MihonParseResponse,
    from = 0,
    results = new Map<number, MihonResolveResult>(),
  ) => {
    const token = ++runRef.current
    const total = data.manga.length
    setPhase({ kind: 'resolving', done: from, total })
    let i = from
    try {
      for (; i < data.manga.length; i += IMPORT_BATCH_SIZE) {
        const batch = data.manga.slice(i, i + IMPORT_BATCH_SIZE)
        const res = await resolveMihon(
          batch.map(({ index, title, author, aniListId, malId, kitsuId, mangaBakaId }) => ({
            index,
            title,
            author,
            aniListId,
            malId,
            kitsuId,
            mangaBakaId,
          })),
        )
        if (token !== runRef.current) return
        for (const r of res) results.set(r.index, r)
        setPhase({ kind: 'resolving', done: Math.min(i + batch.length, total), total })
      }
    } catch (e) {
      if (token !== runRef.current) return
      partialRef.current = { data, results, offset: i }
      setPhase({ kind: 'resolveFailed', done: i, total, message: errorText(e) })
      return
    }
    finishResolve(data, results)
  }

  const retryResolve = () => {
    const partial = partialRef.current
    if (partial) void resolveAll(partial.data, partial.offset, partial.results)
  }

  const continueWithPartial = () => {
    const partial = partialRef.current
    if (partial) finishResolve(partial.data, partial.results)
  }

  const parse = useMutation({ mutationFn: parseMihonBackup, meta: { silent: true } })

  /** Reads a backup as soon as it is chosen. */
  const chooseFile = (chosen: File | null) => {
    reset()
    setFile(chosen)
    if (!chosen) return
    if (chosen.size > MAX_BACKUP_BYTES) {
      setError(sizeMessage())
      return
    }
    // Callbacks here rather than on the mutation: these stay quiet once another read has begun or
    // this one was cancelled, so an abandoned file cannot land its answer.
    parse.mutate(chosen, {
      onSuccess: (data) => {
        setParsed(data)
        if (data.manga.length > 0) void resolveAll(data)
      },
      onError: (e) => setError(e instanceof ApiError && e.status === 413 ? sizeMessage() : errorText(e)),
    })
  }

  const cancelResolve = () => {
    runRef.current++
    reset()
  }

  const runImport = async (groups: MihonGroup[], options: MihonImportOptions) => {
    const runId = randomUUID()
    const token = ++runRef.current
    const refresh = () =>
      void Promise.all(
        [['series'], ['tags'], ['chapters']].map((queryKey) => queryClient.invalidateQueries({ queryKey })),
      )
    const { applyTags, applyReadState } = options
    const collected: MihonOutcomeRow[] = []
    const titles = new Map(groups.map((g) => [g.providerId, g.title]))
    setOutcomes([])
    setPhase({ kind: 'importing', done: 0, total: groups.length })
    for (let i = 0; i < groups.length; i += IMPORT_BATCH_SIZE) {
      const batch = groups.slice(i, i + IMPORT_BATCH_SIZE)
      let results: MihonImportResult[]
      try {
        results = await importMihon({
          runId,
          ...options,
          items: batch.map((g) => ({
            providerId: g.providerId,
            categories: applyTags ? g.categories : [],
            readNumbers: applyReadState ? g.readNumbers : [],
            trackerLastRead: applyReadState ? g.trackerLastRead : null,
          })),
        })
      } catch (e) {
        // A batch the server never answered: report its rows as failed and carry on with the rest.
        const reason = errorText(e)
        results = batch.map((g) => ({
          providerId: g.providerId,
          outcome: 'failed' as const,
          seriesId: null,
          reason,
        }))
      }
      if (token !== runRef.current) {
        refresh()
        return
      }
      for (const r of results) collected.push({ ...r, title: titles.get(r.providerId) ?? r.providerId })
      setOutcomes([...collected])
      setPhase({ kind: 'importing', done: Math.min(i + batch.length, groups.length), total: groups.length })
    }
    setPhase({ kind: 'done' })
    refresh()
  }

  if (phase.kind === 'review' && parsed) {
    return <MihonReview parsed={parsed} rows={rows} onStart={(g, o) => void runImport(g, o)} />
  }

  if (phase.kind === 'done') {
    return <MihonSummary results={outcomes} onReset={reset} />
  }

  if (phase.kind === 'resolveFailed') {
    const { done, total, message } = phase
    return (
      <Panel>
        <Stack gap="sm">
          <Callout tone="danger" role="alert">
            {message}
          </Callout>
          <Text size="sm" c="var(--ink-2)">
            <Trans>
              {done} of {total} matched before this stopped. Retry to carry on, or review what matched so far. The
              rest will show as not found, and you can match them by hand.
            </Trans>
          </Text>
          <Group>
            <Button onClick={retryResolve}>
              <Trans>Retry</Trans>
            </Button>
            <Button variant="default" onClick={continueWithPartial}>
              <Trans>Continue to review with what resolved</Trans>
            </Button>
            <Button variant="subtle" onClick={cancelResolve}>
              <Trans>Cancel</Trans>
            </Button>
          </Group>
        </Stack>
      </Panel>
    )
  }

  if (parse.isPending) {
    const fileName = file?.name ?? ''
    return (
      <Panel>
        <Stack gap="sm">
          <PanelTitle icon={IconFileZip}>
            <span style={{ minWidth: 0, overflowWrap: 'anywhere' }}>
              <Trans>Reading {fileName}</Trans>
            </span>
          </PanelTitle>
          {/* The server answers once, at the end, so there is no share to show. */}
          <Progress.Root data-indeterminate="" role="progressbar" aria-label={t`Reading ${fileName}`}>
            <Progress.Section value={0} color="var(--info)" withAria={false} />
          </Progress.Root>
          <div>
            <Button variant="default" onClick={reset}>
              <Trans>Cancel</Trans>
            </Button>
          </div>
        </Stack>
      </Panel>
    )
  }

  if (phase.kind === 'resolving' || phase.kind === 'importing') {
    const { done, total } = phase
    return (
      <Panel>
        <Stack gap="sm">
          <PanelTitle>
            {phase.kind === 'resolving' ? <Trans>Matching your library to MangaBaka</Trans> : <Trans>Importing</Trans>}
          </PanelTitle>
          <Progress value={total === 0 ? 0 : (100 * done) / total} color="var(--info)" animated />
          <Text size="sm" c="var(--ink-3)">
            <Trans>
              {done} of {total}
            </Trans>
          </Text>
          {phase.kind === 'resolving' ? (
            <div>
              <Button variant="default" onClick={cancelResolve}>
                <Trans>Cancel</Trans>
              </Button>
            </div>
          ) : (
            <Text size="xs" c="var(--ink-3)">
              <Trans>Keep this page open until it finishes. Leaving it stops the import; run it again to carry on.</Trans>
            </Text>
          )}
        </Stack>
      </Panel>
    )
  }

  return (
    <Panel>
      <Stack gap="sm">
        <FileInput
          label={t`Mihon backup`}
          description={t`In Mihon, open More > Settings > Data and storage > Create backup, then choose the .tachibk file it makes. Only manga in your library are imported.`}
          placeholder={t`Choose a .tachibk file`}
          accept={BACKUP_TYPES}
          leftSection={<IconFileZip size={16} />}
          value={file}
          onChange={chooseFile}
          clearable
        />
        {error && (
          <Callout
            tone="danger"
            role="alert"
            actions={
              <FileButton accept={BACKUP_TYPES} onChange={chooseFile}>
                {(props) => (
                  <Button {...props} size="xs" variant="default">
                    <Trans>Choose another file</Trans>
                  </Button>
                )}
              </FileButton>
            }
          >
            {error}
          </Callout>
        )}
        {parsed && parsed.manga.length === 0 && (
          <Text size="sm" c="var(--ink-2)">
            <Plural
              value={parsed.skippedNonLibrary}
              one="This backup has no manga in the library. # manga that is not in the library was skipped."
              other="This backup has no manga in the library. # manga that are not in the library were skipped."
            />
          </Text>
        )}
      </Stack>
    </Panel>
  )
}
