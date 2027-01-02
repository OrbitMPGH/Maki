import { type CSSProperties, useMemo } from 'react'
import { plural } from '@lingui/core/macro'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import { Button, Divider, Group, Loader, Skeleton, Spoiler, Stack, Text } from '@mantine/core'
import { hasReviewIds } from '../../api/hooks'
import { altTitleLabel, readableTitles } from '../../api/titles'
import type { SeriesDto } from '../../api/types'
import { AnimeCoverageBar } from '../../components/AnimeCoverageBar'
import { TYPE_LABELS } from '../../components/CatalogueFilters'
import { ScoreFigure } from '../../components/discover/ScoreFigure'
import { GlossaryText, GlossedChip } from '../../components/glossary/Glossary'
import { keyboardFocus } from '../../components/glossary/glossName'
import { SeriesRails } from '../../components/SeriesRails'
import { everythingListed } from '../../components/releases/outlookText'
import { NextChapterPanel } from '../../components/releases/NextChapterPanel'
import { ScoredSiteChips } from '../../components/ScoredSiteChips'
import { AnimeResumeCallout } from '../../components/series/AnimeResumeCallout'
import { HoverTooltip } from '../../components/series/HoverTooltip'
import { MetadataLock } from '../../components/series/MetadataLock'
import { SeriesReadingPanel } from '../../components/series/SeriesReadingPanel'
import { SeriesReviews } from '../../components/series/SeriesReviews'
import { SeriesScrobbleSection } from '../../components/SeriesScrobbleSection'
import { SeriesTagsEditor } from '../../components/SeriesTagsEditor'
import { SourceMappingsSection } from '../../components/SourceMappingsSection'
import { TagBuckets } from '../../components/TagBuckets'
import { Callout } from '../../components/ui/Callout'
import { FigureStripReveal } from '../../components/ui/FigureStrip'
import { MonoValue } from '../../components/ui/MonoValue'
import { Panel } from '../../components/ui/Panel'
import { PanelTitle } from '../../components/ui/PanelTitle'
import { contentRatingVisual, seriesStatusVisual } from '../../components/ui/status'
import { formatDate } from '../../format'
import { useLabel } from '../../i18n-context'
import { useGlossaryOptions } from '../../lib/glossary/useGlossary'
import { IconCheck, IconDatabase, IconFileText, IconFilter, IconHistory, IconLinkOff } from '../../lib/icons'
import { parseNumberingClash } from '../../lib/numberingClash'
import { cleanSynopsis, splitSynopsis } from '../../lib/synopsis'
import type { ChapterFilter } from './chapterFilters'
import { sameCreators, TOOLTIP_EVENTS } from './shared'
import { CreatorNames, ListedChapters, ReadTimeEstimateText, RecordRow } from './text'
import type { DetailsState } from './useDetails'
import type { SeriesPage } from './useSeriesPage'
import { useSourcesArrival } from './useSourcesArrival'
import type { SeriesWindowsState } from './useSeriesWindows'

export function DetailsTab({
  page,
  series,
  windows,
  details,
  setChapterFilterPreference,
}: {
  page: SeriesPage
  series: SeriesDto
  windows: SeriesWindowsState
  details: DetailsState
  setChapterFilterPreference: (filter: ChapterFilter) => void
}) {
  const renderLabel = useLabel()
  const { t, i18n } = useLingui()
  const glossary = useGlossaryOptions()
  const {
    providerDetail,
    providerTags,
    animeResume,
    isMobile,
    lastChapterNumber,
    highestReadChapter,
    belowFoldReady,
    changeTab,
    can,
    canEditMetadata,
    canManageSources,
    bundleReady,
    settled,
    archivedReason,
    archived,
    seriesId,
    sourceMappings,
    enabledMappings,
    scanning,
    readingStats,
    readTimeEstimate,
  } = page
  const {
    applyAnimeResume,
    dismissAnimeResumeMutation,
    markAnimeWatched,
    readFromAnime,
    dismissAnimeResume,
    openSynopsis,
    setOpenSynopsis,
    delistedWithFileIds,
    alertDelistedIds,
    clearDelisted,
    keepDelisted,
  } = details
  const sourcesRef = useSourcesArrival(canManageSources && bundleReady)
  const communityScore = providerDetail?.rating ?? null
  const sourceRatings = providerDetail?.sourceRatings ?? []
  const numberingClashes = useMemo(() => parseNumberingClash(series?.numberingClash), [series?.numberingClash])
  const status = seriesStatusVisual(series.status)
  const contentRating = contentRatingVisual(series.contentRating)
  const altTitles = readableTitles(series.altTitles ?? [], i18n.locale)
  const synopsis = splitSynopsis(cleanSynopsis(series.overview))
  const seriesTagNames = providerTags.length > 0 ? providerTags.map((tag) => tag.name) : series.metadataTags
  const synopsisSource = synopsis.source
  const synopsisExtras = (synopsis.notes.length > 0 || synopsisSource) && (
      <div className="series-synopsis-extras">
        {synopsis.notes.length > 0 && (
            <ul className="series-synopsis-notes">
              {synopsis.notes.map((note, i) => <li key={i}>{note}</li>)}
            </ul>
        )}
        {synopsisSource && (
            <Text size="xs" c="var(--ink-4)">
              <Trans>Source: {synopsisSource}</Trans>
            </Text>
        )}
      </div>
  )

  return (
      <Stack className="series-detail-overview" gap="lg">
        {animeResume && (
            <AnimeResumeCallout
                resume={animeResume}
                variant="library"
                pending={
                  applyAnimeResume.isPending
                    ? applyAnimeResume.variables?.markWatched
                      ? 'mark'
                      : 'read'
                    : dismissAnimeResumeMutation.isPending
                      ? 'dismiss'
                      : null
                }
                onMarkWatched={markAnimeWatched}
                onRead={readFromAnime}
                readChapterId={animeResume.resumeDownloaded ? animeResume.resumeChapterId : null}
                onDismiss={() => void dismissAnimeResume()}
            />
        )}
        <div className="series-split">
          <Panel className="series-detail-synopsis">
            <div data-part="synopsis">
            <PanelTitle order={2} icon={IconFileText}>
              <Trans>Synopsis</Trans>
              {series.lockedFields.includes('overview') && <MetadataLock />}
            </PanelTitle>
            {series.overview && isMobile ? (
                // About four lines on a phone, where the whole text pushed the sources and tags
                // several screens down. The panel beside Sources has the room on a laptop.
                <Spoiler
                    mt="sm"
                    maxHeight={96}
                    showLabel={t`Show more`}
                    hideLabel={t`Show less`}
                    attributes={{ content: { 'aria-label': t`Synopsis` } }}
                    expanded={openSynopsis === series.overview}
                    onExpandedChange={(open) => setOpenSynopsis(open ? series.overview : null)}
                >
                  {/* Keyboard focus below the fold (a glossary word, the source link) opens the
                      whole text; a tap only opens that word's card. */}
                  <div
                      onFocusCapture={(e) => {
                        if (keyboardFocus(e)) setOpenSynopsis(series.overview)
                      }}
                  >
                    <Text size="sm" c="var(--ink-3)" style={{ lineHeight: 1.66 }}>
                      <GlossaryText text={synopsis.body} tags={seriesTagNames} raw={series.overview} />
                    </Text>
                    {synopsisExtras}
                  </div>
                </Spoiler>
            ) : series.overview ? (
                <>
                  <Text size="sm" mt="sm" c="var(--ink-3)" style={{ lineHeight: 1.66, maxWidth: '75ch' }}>
                    <GlossaryText text={synopsis.body} tags={seriesTagNames} raw={series.overview} />
                  </Text>
                  {synopsisExtras}
                </>
            ) : (
                <Text size="sm" mt="sm" c="var(--ink-3)">
                  {series.mangaBakaId === null ? (
                      <Trans>Edit metadata to add one.</Trans>
                  ) : (
                      <Trans>Refresh metadata to fetch one.</Trans>
                  )}
                </Text>
            )}
            </div>

            {(series.animeStart || series.animeEnd) && (
                <div data-part="anime">
                  <Divider my="md" color="var(--hairline)" />
                  <PanelTitle>
                    <Trans>Anime coverage</Trans>
                  </PanelTitle>
                  <AnimeCoverageBar
                      start={series.animeStart}
                      end={series.animeEnd}
                      totalChapters={series.totalChapters ?? lastChapterNumber}
                      readChapter={highestReadChapter}
                      hideResumeHint={Boolean(animeResume)}
                  />
                </div>
            )}

            <Divider my="md" color="var(--hairline)" />

            <Stack gap="md" data-part="facts">
              {series.genres.length > 0 && (
                  <div data-part="genres">
                    <PanelTitle>
                      <Trans>Genres</Trans>
                      {series.lockedFields.includes('genres') && <MetadataLock />}
                    </PanelTitle>
                    {/* Genres carry no relevance weight, so they are one flat row rather than
                        buckets, on their own dot colour to read apart from the tags below. */}
                    <div className="tag-chips" style={{ '--bucket': 'var(--neutral)' } as CSSProperties}>
                      {series.genres.map((g) => (
                          <GlossedChip key={g} name={g} options={glossary} />
                      ))}
                    </div>
                  </div>
              )}
              {belowFoldReady && (providerTags.length > 0 || series.metadataTags.length > 0) && (
                  <div data-part="tags">
                    <Divider my="md" color="var(--hairline)" />
                    <PanelTitle>
                      <Trans>Tags</Trans>
                    </PanelTitle>
                    <div>
                      {providerTags.length > 0 ? (
                          <TagBuckets tags={providerTags} />
                      ) : (
                          // No weights available (no MangaBaka id, or the local dump is not
                          // installed): show the stored names ungrouped rather than nothing.
                          <div className="tag-chips">
                            {series.metadataTags.map((t) => (
                                <GlossedChip key={t} name={t} options={glossary} />
                            ))}
                          </div>
                      )}
                    </div>
                  </div>
              )}
              {(can('ManageTags') || series.tagIds.length > 0) && (
                <>
                  <Divider mt="sm" color="var(--hairline)" />
                  <div data-part="own-tags">
                    <SeriesTagsEditor seriesId={series.id} tagIds={series.tagIds} />
                  </div>
                </>
              )}
              {((series.links?.length ?? 0) > 0 || communityScore != null || sourceRatings.length > 0) && (
                  <div data-part="scores">
                    <Divider mb="sm" color="var(--hairline)" />
                    <PanelTitle>
                      {communityScore != null || sourceRatings.length > 0 ? (
                          <Trans>Scores and links</Trans>
                      ) : (
                          <Trans>Open on</Trans>
                      )}
                    </PanelTitle>
                    <Stack gap="sm" align="flex-start">
                      {communityScore != null && (
                          <ScoreFigure score={communityScore} standing={providerDetail?.scoreStanding} />
                      )}
                      <ScoredSiteChips
                          links={series.links ?? []}
                          sourceRatings={sourceRatings}
                          extra={hasReviewIds(series) && <SeriesReviews ids={series} />}
                      />
                    </Stack>
                  </div>
              )}
            </Stack>
          </Panel>

          <div className="series-split-row">
            <Panel ref={sourcesRef} className="series-detail-source-panel series-machine">
              <FigureStripReveal shown={delistedWithFileIds.length > 0}>
                {alertDelistedIds.length > 0 && (
                  <Callout
                      icon={IconLinkOff}
                      style={{ marginBottom: 'var(--mantine-spacing-md)' }}
                      title={plural(alertDelistedIds.length, {
                        one: '# downloaded chapter is no longer listed',
                        other: '# downloaded chapters are no longer listed',
                      })}
                      actions={
                        <>
                      <Button
                          size="xs"
                          variant="light"
                          leftSection={<IconFilter size={16} />}
                          onClick={() => {
                            setChapterFilterPreference('delisted')
                            changeTab('chapters')
                          }}
                      >
                        <Plural value={alertDelistedIds.length} _1="Show it" other="Show them" />
                      </Button>
                      {canEditMetadata && (
                          <Button
                              size="xs"
                              variant="subtle"
                              leftSection={<IconCheck size={16} />}
                              loading={clearDelisted.isPending}
                              onClick={() => keepDelisted(alertDelistedIds)}
                          >
                            <Plural value={alertDelistedIds.length} _1="Keep it" other="Keep them" />
                          </Button>
                      )}
                        </>
                      }
                  >
                    <Text size="sm">
                      <Plural
                          value={alertDelistedIds.length}
                          _1="No source lists it any more. A source may have filed it here by mistake, or dropped it after a licence takedown, so check the file before reading it."
                          other="No source lists them any more. A source may have filed them here by mistake, or dropped them after a licence takedown, so check the files before reading them."
                      />
                    </Text>
                  </Callout>
                )}
              </FigureStripReveal>
              {canManageSources && bundleReady && (
                <>
                  {/* The inner div is inert rather than every control inside getting a disabled
                      prop: the section is shared, and the outer one stays hoverable so the reason
                      can show. */}
                  <HoverTooltip label={archivedReason} disabled={!archived} events={TOOLTIP_EVENTS}>
                    <div style={archived ? { cursor: 'not-allowed' } : undefined}>
                      <div inert={archived} style={archived ? { opacity: 0.55 } : undefined}>
                        <SourceMappingsSection
                            seriesId={seriesId}
                            seriesTitle={series.title}
                            altTitles={series.altTitles}
                            matching={series.sourceMatchPending}
                            numberingClashes={numberingClashes}
                        />
                      </div>
                    </div>
                  </HoverTooltip>
                  <Divider my="md" color="var(--hairline)" />
                </>
              )}
              <Text size="xs" c="var(--ink-3)">
                {!settled ? (
                    <Skeleton component="span" display="block" h={10} my={4} w="14rem" maw="100%" />
                ) : scanning ? (
                    <Group gap={6} component="span" wrap="nowrap">
                      <Loader size={12} />
                      <Trans>Scanning for upgrades…</Trans>
                    </Group>
                ) : series.lastUpgradeScan ? (
                    (() => {
                      const at = formatDate(series.lastUpgradeScan.at)
                      const { probed, queued, checked } = series.lastUpgradeScan
                      return (
                          <>
                            {checked == null ? (
                                <Trans>
                                  Last upgrade scan: {at}, <Plural value={probed} one="# probed" other="# probed" />
                                  ,{' '}
                                  <Plural value={queued} one="# queued" other="# queued" />
                                </Trans>
                            ) : (
                                <Trans>
                                  Last upgrade scan: {at}, <Plural value={checked} one="# chapter checked" other="# chapters checked" />
                                  , <Plural value={probed} one="# probed" other="# probed" />
                                  ,{' '}
                                  <Plural value={queued} one="# queued" other="# queued" />
                                </Trans>
                            )}
                          </>
                      )
                    })()
                ) : (
                    <Trans>Never scanned for upgrades</Trans>
                )}
              </Text>
            </Panel>
            <NextChapterPanel
                seriesId={seriesId}
                series={series}
                ready={bundleReady}
                idleReason={
                  everythingListed({ ...series, lastChapterNumber })
                      ? 'finished'
                      : archived
                        ? 'archived'
                        : sourceMappings && enabledMappings === 0
                          ? 'noSource'
                          : undefined
                }
            />
            {readingStats && (
                <SeriesReadingPanel stats={readingStats} estimate={readTimeEstimate} />
            )}
            <Panel className="series-detail-metadata-panel series-machine">
              <Group justify="space-between" align="baseline" wrap="nowrap" className="panel-title-row">
                <PanelTitle order={2} icon={IconDatabase}>
                  <Trans>Metadata</Trans>
                </PanelTitle>
                <Button
                  variant="default"
                  size="compact-sm"
                  leftSection={<IconHistory size={16} />}
                  onClick={() => windows.open('metadataHistory')}
                >
                  <Trans>History</Trans>
                </Button>
              </Group>
              <div className="series-records">
                {series.originalTitle && (
                    <RecordRow label={t`Original title`}>{series.originalTitle}</RecordRow>
                )}
                {series.displayTitle !== series.title && (
                    // What the folder on disk and every file in it are named after. Shown
                    // whenever a title-language preference has moved the heading off it.
                    <RecordRow label={t`Library title`}>{series.title}</RecordRow>
                )}
                {altTitles.length > 0 && (
                    <RecordRow label={t`Alt titles`}>
                      {altTitles.map(altTitleLabel).join(', ')}
                    </RecordRow>
                )}
                {series.authorStory && sameCreators(series.authorStory, series.authorArt) ? (
                    <RecordRow label={t`Story and art`}>
                      <CreatorNames role="author" names={series.authorStory} />
                    </RecordRow>
                ) : series.authorStory && (
                    <RecordRow label={t`Story`}>
                      <CreatorNames role="author" names={series.authorStory} />
                    </RecordRow>
                )}
                {series.authorArt && !sameCreators(series.authorStory, series.authorArt) && (
                    <RecordRow label={t`Art`}>
                      <CreatorNames role="artist" names={series.authorArt} />
                    </RecordRow>
                )}
                {series.publisher && (
                    <RecordRow label={t`Publisher`}>
                      <CreatorNames role="studio" names={series.publisher} />
                    </RecordRow>
                )}
                {series.type && <RecordRow label={t`Type`}>{renderLabel(TYPE_LABELS[series.type] ?? series.type)}</RecordRow>}
                {series.year && <RecordRow label={t`Year`}>{series.year}</RecordRow>}
                <RecordRow label={t`Status`}>
                  {renderLabel(status.label)}
                  {series.lockedFields.includes('status') && <>{' '}<MetadataLock /></>}
                </RecordRow>
                {contentRating && <RecordRow label={t`Content rating`}>{renderLabel(contentRating.label)}</RecordRow>}
                {series.totalVolumes != null && (
                    <RecordRow label={t`Volumes`}>
                      {series.totalVolumes}
                      {series.lockedFields.includes('totalVolumes') && <>{' '}<MetadataLock /></>}
                    </RecordRow>
                )}
                {series.totalChapters != null && (
                    <RecordRow label={t`Total chapters`}>
                      {series.totalChapters}
                      {series.lockedFields.includes('totalChapters') && <>{' '}<MetadataLock /></>}
                    </RecordRow>
                )}
                <RecordRow label={t`Listed`}>
                  <ListedChapters known={series.knownChapterCount} specials={series.listedSpecials ?? 0} />
                </RecordRow>
                {readTimeEstimate && !readingStats && (
                    <RecordRow label={t`Time to finish`}>
                      <ReadTimeEstimateText estimate={readTimeEstimate} />
                    </RecordRow>
                )}
                {series.rootFolderPath && (
                    <RecordRow label={t`Folder`} wide>
                      <MonoValue value={series.rootFolderPath} copy wrap c="var(--ink-3)" />
                    </RecordRow>
                )}
              </div>
            </Panel>
          </div>
        </div>

        {bundleReady && belowFoldReady && <SeriesScrobbleSection seriesId={seriesId} />}
        {bundleReady && belowFoldReady && <SeriesRails seriesId={seriesId} />}
      </Stack>
  )
}
