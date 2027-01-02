import { Skeleton, UnstyledButton } from '@mantine/core'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import type { SourceInfo } from '../../api/hooks'
import { SettingsRowsBlock } from '../../components/settings/SettingsRow'
import { ListError, listState, type ListQuery } from '../../components/ui/ListState'
import { MetaList } from '../../components/ui/MetaList'
import { SourceIcon } from '../../sourceIcons'

const SHOWN = 8

/**
 * The sources in use, eight at most: in the order Maki asks them, numbered, or with the most used first when
 * the measured quality decides. A press opens Manage sources at that source.
 */
export function SourceTiles({
  query,
  waiting,
  enabled,
  ranked,
  languages,
  onOpen,
}: {
  query: ListQuery & { data: SourceInfo[] | undefined }
  /** Their order is still on its way. */
  waiting: boolean
  /** Names of the sources that are on, by priority. */
  enabled: string[]
  ranked: boolean
  /** How many languages those cover. */
  languages: number
  onOpen: (source: string) => void
}) {
  const { t } = useLingui()
  const phase = listState(query)
  if (phase === 'pending' || (query.data && waiting)) {
    return (
      <div className="source-tiles delayed-fallback" aria-busy>
        {Array.from({ length: SHOWN }, (_, i) => (
          <Skeleton key={i} h={{ base: 44, xs: 56 }} radius="md" />
        ))}
      </div>
    )
  }
  if (phase === 'error') {
    return (
      <SettingsRowsBlock>
        <ListError
          title={t`Couldn't load the sources`}
          error={query.error}
          onRetry={query.refetch}
          retrying={query.isFetching}
        />
      </SettingsRowsBlock>
    )
  }
  if (!query.data) return null

  const byName = new Map(query.data.map((s) => [s.name, s]))
  const on = enabled.map((name) => byName.get(name)).filter((s) => s !== undefined)
  const order = ranked ? on : [...on].sort((a, b) => (b.seriesCount ?? 0) - (a.seriesCount ?? 0))
  const tiles = order.slice(0, SHOWN)
  const rest = order.slice(SHOWN)
  const more = rest.length
  const off = query.data.length - on.length
  const failing = rest.filter((s) => s.notAnswering).length

  return (
    <>
      {tiles.length > 0 && (
        <ul className="source-tiles">
          {tiles.map((source, i) => (
            <li key={source.name}>
              <UnstyledButton
                className="source-tile"
                data-failing={source.notAnswering || undefined}
                onClick={() => onOpen(source.name)}
              >
                {ranked && <span className="source-tile-rank">{i + 1}</span>}
                <SourceIcon name={source.name} label={source.displayName} size={28} />
                <span className="source-tile-text">
                  <span className="source-tile-name">{source.displayName}</span>
                  <span className="source-tile-state">
                    {source.notAnswering ? (
                      <Trans>Not answering</Trans>
                    ) : (
                      source.seriesCount != null && (
                        <Plural value={source.seriesCount} one="# series" other="# series" />
                      )
                    )}
                  </span>
                </span>
              </UnstyledButton>
            </li>
          ))}
        </ul>
      )}
      <div className="source-tiles-foot">
        <MetaList
          inline
          items={[
            tiles.length === 0 ? (
              <Trans key="none">No source is on</Trans>
            ) : more > 0 ? (
              <Trans key="more">
                {more} more enabled, {off} off
              </Trans>
            ) : (
              <Trans key="off">{off} off</Trans>
            ),
            failing > 0 && (
              <span key="failing" className="source-tiles-failing">
                <Plural value={failing} one="# more not answering" other="# more not answering" />
              </span>
            ),
            languages > 0 && <Plural key="languages" value={languages} one="Covers # language" other="Covers # languages" />,
          ]}
        />
      </div>
    </>
  )
}
