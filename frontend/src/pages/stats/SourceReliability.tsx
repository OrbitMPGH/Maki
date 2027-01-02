import { useMemo } from 'react'
import { Table, Text } from '@mantine/core'
import { useLingui } from '@lingui/react/macro'
import type { SourceReliabilityDto } from '../../api/stats'
import type { SourceUsage } from '../../api/hooks'
import { EmptyState } from '../../components/ui/EmptyState'
import { formatBytes, formatNumber, formatPercent, formatReadingTime } from '../../format'
import { PROTOCOL_LABELS, useNameLabel } from './labels'
import { ProgressBar } from '../../components/ui/ProgressBar'
import { useSourceLabel } from '../../sourceLabels'

interface SourceRow {
  name: string
  files: number
  bytes: number
  completed: number
  failed: number
  medianSecondsToComplete: number | null
}

// Source names come from two independent server tallies (what was downloaded, and what the queue
// did in the last 30 days) and are not spelled the same way ("mangadex" on disk, "MangaDex" in the
// mapping), so they join case-insensitively. Sources the queue touched but that never put a file on
// disk are left out; there is nothing to show for them yet.
function mergeRows(sources: SourceUsage[], reliability: SourceReliabilityDto[]): SourceRow[] {
  const rows = new Map<string, SourceRow>()
  for (const s of sources) {
    if (s.files === 0) continue
    rows.set(s.name.toLowerCase(), {
      name: s.name,
      files: s.files,
      bytes: s.bytes,
      completed: 0,
      failed: 0,
      medianSecondsToComplete: null,
    })
  }
  for (const r of reliability) {
    const existing = rows.get(r.name.toLowerCase())
    if (!existing) continue
    existing.completed += r.completed
    existing.failed += r.failed
    if (r.medianSecondsToComplete !== null) {
      existing.medianSecondsToComplete = r.medianSecondsToComplete
    }
  }
  return [...rows.values()].sort(
    (a, b) => b.bytes - a.bytes || b.completed + b.failed - (a.completed + a.failed),
  )
}

/**
 * Where the library's files came from, and how well each source has been delivering over the last
 * 30 days. Files/size are the all-time on-disk tally; success/wait are the queue's recent record.
 */
export function SourceReliability({
  sources,
  reliability,
}: {
  sources: SourceUsage[]
  reliability: SourceReliabilityDto[]
}) {
  const { t } = useLingui()
  const nameLabel = useNameLabel()
  const sourceLabel = useSourceLabel()
  const rows = useMemo(() => mergeRows(sources, reliability), [sources, reliability])
  // Without a queue record in the last 30 days both columns were n/a from top to bottom.
  const showSuccess = rows.some((r) => r.completed + r.failed > 0)
  const showWait = rows.some((r) => r.medianSecondsToComplete !== null)

  if (rows.length === 0) {
    return <EmptyState compact mood="asleep" title={t`Nothing downloaded yet.`} />
  }

  return (
    <Table.ScrollContainer minWidth={showSuccess || showWait ? 520 : 0}>
      <Table className="panel-table ops-table" style={{ whiteSpace: 'nowrap' }}>
        <Table.Thead>
          <Table.Tr>
            <Table.Th>{t`Source`}</Table.Th>
            <Table.Th ta="right">{t`Files`}</Table.Th>
            <Table.Th ta="right">{t`Size`}</Table.Th>
            {showSuccess && (
              <Table.Th ta="right">
                {t`Success`}{' '}
                <span className="stats-th-window">{t`30 days`}</span>
              </Table.Th>
            )}
            {showWait && (
              <Table.Th ta="right">
                {t`Median wait`}{' '}
                <span className="stats-th-window">{t`30 days`}</span>
              </Table.Th>
            )}
          </Table.Tr>
        </Table.Thead>
        <Table.Tbody>
          {rows.map((r) => {
            const attempts = r.completed + r.failed
            const successRate = attempts > 0 ? r.completed / attempts : null
            const low = successRate !== null && successRate < 0.8
            return (
              <Table.Tr key={r.name}>
                <Table.Td>
                  <Text size="sm">{r.name in PROTOCOL_LABELS ? nameLabel(PROTOCOL_LABELS, r.name) : sourceLabel(r.name)}</Text>
                </Table.Td>
                <Table.Td ta="right">
                  <Text size="sm" c="var(--ink-3)" className="tnum">
                    {formatNumber(r.files)}
                  </Text>
                </Table.Td>
                <Table.Td ta="right">
                  <Text size="sm" fw={600} className="tnum">
                    {formatBytes(r.bytes)}
                  </Text>
                </Table.Td>
                {showSuccess && (
                  <Table.Td ta="right">
                    {successRate === null ? (
                      <Text size="sm" c="var(--ink-3)">
                        {t`n/a`}
                      </Text>
                    ) : (
                      <div>
                        <Text size="sm" fw={600} className="tnum" c={low ? 'var(--warn)' : undefined}>
                          {formatPercent(successRate)}
                        </Text>
                        <ProgressBar
                          kind="share"
                          value={successRate * 100}
                          tone={low ? 'warn' : undefined}
                          size={4}
                          style={{ marginTop: 4 }}
                        />
                      </div>
                    )}
                  </Table.Td>
                )}
                {showWait && (
                  <Table.Td ta="right">
                    <Text size="sm" c="var(--ink-3)" className="tnum">
                      {r.medianSecondsToComplete == null
                        ? t`n/a`
                        : formatReadingTime(r.medianSecondsToComplete)}
                    </Text>
                  </Table.Td>
                )}
              </Table.Tr>
            )
          })}
        </Table.Tbody>
      </Table>
    </Table.ScrollContainer>
  )
}
