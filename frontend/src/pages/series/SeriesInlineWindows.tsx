import { type FormEvent, useState } from 'react'
import { plural, t as staticT } from '@lingui/core/macro'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import { Button, Checkbox, NumberInput, Radio, Select, Stack, Text } from '@mantine/core'
import { errorText } from '../../api/errorText'
import { useMoveSeries, useUpdateComicInfo } from '../../api/hooks'
import { useCreateSeriesRequest } from '../../api/requests'
import type { SeriesDto } from '../../api/types'
import { LazyOverlay, LazyWindow } from '../../components/LazyOverlay'
import { RemoveOfflineSeriesDialog } from '../../components/OfflineRemoval'
import { RequestForm } from '../../components/RequestForm'
import { Modal } from '../../components/ui/Modal'
import { ModalFooter, ModalHeading } from '../../components/ui/ModalShell'
import { TorrentProposalCard } from '../../components/upgrades/TorrentProposalCard'
import { IconFileText } from '../../lib/icons'
import { removeSeriesOffline } from '../../pwa/offlineChapters'
import { notify } from './shared'
import type { SeriesActions } from './useSeriesActions'
import type { SeriesPage } from './useSeriesPage'
import { type SeriesWindowsState, useOpened } from './useSeriesWindows'

/** On-demand inline modals for the series page, loaded when any of them is first opened. */
export function SeriesInlineWindows({
  page,
  series,
  windows,
  actions,
}: {
  page: SeriesPage
  series: SeriesDto
  windows: SeriesWindowsState
  actions: SeriesActions
}) {
  const { t } = useLingui()
  const {
    missingWanted,
    canDownload,
    pendingProposal,
    seriesId,
    rootFolders,
    offlineSaved,
    offlineBytes,
  } = page
  const { searchMissing, queueAllWanted, queueNext, downloadNext } = actions
  const moveSeries = useMoveSeries()
  const updateComicInfo = useUpdateComicInfo()
  const createRequest = useCreateSeriesRequest()
  const [nextCount, setNextCount] = useState<number | string>(10)
  const [{ replaceComicInfoTitles }, setComicInfo] = useOpened(windows, 'comicInfo', { replaceComicInfoTitles: false })
  const [{ moveTarget, moveFiles }, setMove] = useOpened(windows, 'move', { moveTarget: null as string | null, moveFiles: true })
  const [{ requestStart, requestEnd, requestNote }, setRequest] = useOpened(windows, 'request', {
    requestStart: '' as number | '',
    requestEnd: '' as number | '',
    requestNote: '',
  })
  const seriesTitle = series.title

  return (
    <>
      <LazyOverlay open={windows.isOpen('downloadAll')}>
        {(committed, onExited) => (
          <Modal
            opened={committed && windows.isOpen('downloadAll')}
            onExitTransitionEnd={onExited}
            onClose={() => windows.close('downloadAll')}
            title={
              <ModalHeading
                title={plural(missingWanted, {
                  one: 'Download # wanted chapter?',
                  other: 'Download # wanted chapters?',
                })}
              />
            }
          >
            <Stack gap="sm">
              {canDownload && pendingProposal && (
                <>
                  <Text size="sm" c="var(--ink-3)">
                    <Trans>
                      A volume release for this series is waiting for your answer. Grabbing it instead may bring these
                      chapters in one download.
                    </Trans>
                  </Text>
                  <TorrentProposalCard proposal={pendingProposal} banner />
                </>
              )}
              <ModalFooter>
                <Button variant="default" onClick={() => windows.close('downloadAll')}>
                  <Trans>Cancel</Trans>
                </Button>
                <Button
                  loading={searchMissing.isPending}
                  onClick={() => {
                    windows.close('downloadAll')
                    queueAllWanted()
                  }}
                >
                  {plural(missingWanted, { one: 'Download # chapter', other: 'Download # chapters' })}
                </Button>
              </ModalFooter>
            </Stack>
          </Modal>
        )}
      </LazyOverlay>

      <LazyOverlay open={windows.isOpen('nextCount')}>
        {(committed, onExited) => (
          <Modal
            opened={committed && windows.isOpen('nextCount')}
            onExitTransitionEnd={onExited}
            onClose={() => windows.close('nextCount')}
            title={<ModalHeading title={t`Download next chapters`} />}
          >
            <Stack
              component="form"
              gap="sm"
              onSubmit={(e: FormEvent) => {
                e.preventDefault()
                queueNext(Math.max(1, Number(nextCount) || 1))
              }}
            >
              <NumberInput
                label={t`How many`}
                description={
                  <Plural
                    value={missingWanted}
                    one="# wanted chapter is missing"
                    other="# wanted chapters are missing"
                  />
                }
                min={1}
                value={nextCount}
                onChange={setNextCount}
                data-autofocus
              />
              <ModalFooter>
                <Button variant="default" onClick={() => windows.close('nextCount')}>
                  <Trans>Cancel</Trans>
                </Button>
                <Button type="submit" loading={downloadNext.isPending}>
                  <Trans>Download</Trans>
                </Button>
              </ModalFooter>
            </Stack>
          </Modal>
        )}
      </LazyOverlay>

      <LazyOverlay open={windows.isOpen('comicInfo')}>
        {(committed, onExited) => (
          <Modal
            opened={committed && windows.isOpen('comicInfo')}
            onExitTransitionEnd={onExited}
            onClose={() => {
              if (!updateComicInfo.isPending) windows.close('comicInfo')
            }}
            closeOnClickOutside={!updateComicInfo.isPending}
            closeOnEscape={!updateComicInfo.isPending}
            withCloseButton={!updateComicInfo.isPending}
            title={
              <ModalHeading
                title={t`Update ComicInfo`}
                description={t`Rewrites ComicInfo.xml inside each CBZ of this series. Hardlinked archives are skipped.`}
              />
            }
          >
            <Checkbox
              mb="lg"
              label={t`Replace existing chapter titles`}
              description={t`Overwrites existing embedded titles with the current chapter title format.`}
              checked={replaceComicInfoTitles}
              disabled={updateComicInfo.isPending}
              onChange={(e) => setComicInfo({ replaceComicInfoTitles: e.currentTarget.checked })}
            />
            <ModalFooter>
              <Button
                variant="default"
                disabled={updateComicInfo.isPending}
                onClick={() => windows.close('comicInfo')}
              >
                <Trans>Cancel</Trans>
              </Button>
              <Button
                leftSection={<IconFileText size={16} />}
                loading={updateComicInfo.isPending}
                onClick={() =>
                  updateComicInfo.mutate(
                    { seriesId, replaceTitles: replaceComicInfoTitles },
                    {
                      onSuccess: (r) => {
                        windows.close('comicInfo')
                        const { updated, skippedHardlinks } = r
                        const updatedText = plural(updated, { one: '# file updated', other: '# files updated' })
                        if (skippedHardlinks > 0) {
                          const skippedText = plural(skippedHardlinks, {
                            one: '# hardlinked file skipped',
                            other: '# hardlinked files skipped',
                          })
                          notify.ok(t`${updatedText}, ${skippedText}`)
                        } else {
                          notify.ok(updatedText)
                        }
                      },
                      onError: (err) => {
                        notify.err(errorText(err))
                      },
                    },
                  )
                }
              >
                <Trans>Update</Trans>
              </Button>
            </ModalFooter>
          </Modal>
        )}
      </LazyOverlay>

      <LazyOverlay open={windows.isOpen('move')}>
        {(committed, onExited) => (
          <Modal
            opened={committed && windows.isOpen('move')}
            onExitTransitionEnd={onExited}
            onClose={() => windows.close('move')}
            title={
              <ModalHeading
                title={t`Move series`}
                description={
                  <>
                    <Trans>Re-triggers a Kavita scan of both locations either way.</Trans>{' '}
                    <Trans>
                      Blocked while a download for this series is in flight, unless Maki isn't touching the files
                      itself.
                    </Trans>
                  </>
                }
              />
            }
          >
            <Stack gap="md">
              <Select
                label={t`Destination root folder`}
                placeholder={t`Pick a root folder`}
                data={(rootFolders ?? [])
                  .filter((f) => f.id !== series.rootFolderId)
                  .map((f) => ({ value: String(f.id), label: f.path }))}
                value={moveTarget}
                onChange={(moveTarget) => setMove({ moveTarget })}
                comboboxProps={{ withinPortal: true }}
              />
              <Radio.Group
                label={t`Files`}
                value={moveFiles ? 'move' : 'already-moved'}
                onChange={(v) => setMove({ moveFiles: v === 'move' })}
              >
                <Stack gap={6} mt={6}>
                  <Radio value="move" label={t`Move the files on disk to the new root folder`} />
                  <Radio
                    value="already-moved"
                    label={t`Just point the series at the new root folder, I already moved the files`}
                  />
                </Stack>
              </Radio.Group>
              <ModalFooter>
                <Button variant="default" onClick={() => windows.close('move')}>
                  <Trans>Cancel</Trans>
                </Button>
                <Button
                  loading={moveSeries.isPending}
                  disabled={!moveTarget}
                  onClick={() =>
                    moveTarget &&
                    moveSeries.mutate(
                      { seriesId, rootFolderId: Number(moveTarget), moveFiles },
                      {
                        onSuccess: () => {
                          notify.ok(staticT`Series moved`)
                          windows.close('move')
                        },
                      },
                    )
                  }
                >
                  <Trans>Move</Trans>
                </Button>
              </ModalFooter>
            </Stack>
          </Modal>
        )}
      </LazyOverlay>

      <LazyWindow>
        {windows.isOpen('removeOffline') && (
          <RemoveOfflineSeriesDialog
            opened
            onClose={() => windows.close('removeOffline')}
            seriesTitle={series.displayTitle}
            chapterCount={offlineSaved}
            bytes={offlineBytes}
            onConfirm={() => {
              windows.close('removeOffline')
              void removeSeriesOffline(seriesId).catch(() => {})
            }}
          />
        )}
      </LazyWindow>

      <LazyOverlay open={windows.isOpen('request')}>
        {(committed, onExited) => (
          <Modal
            opened={committed && windows.isOpen('request')}
            onExitTransitionEnd={onExited}
            onClose={() => windows.close('request')}
            title={<ModalHeading title={t`Request chapters of ${seriesTitle}`} />}
          >
            <RequestForm
              chapterStart={requestStart}
              chapterEnd={requestEnd}
              note={requestNote}
              onChapterStart={(requestStart) => setRequest({ requestStart })}
              onChapterEnd={(requestEnd) => setRequest({ requestEnd })}
              onNote={(requestNote) => setRequest({ requestNote })}
              pending={createRequest.isPending}
              label={t`Send request`}
              onCancel={() => windows.close('request')}
              onSubmit={() =>
                createRequest.mutate(
                  {
                    kind: 'Chapters',
                    seriesId,
                    chapterStart: requestStart === '' ? null : requestStart,
                    chapterEnd: requestEnd === '' ? null : requestEnd,
                    note: requestNote.trim() || null,
                  },
                  {
                    onSuccess: () => {
                      windows.close('request')
                      notify.ok(staticT`Requested, an admin will see it on the Requests page`)
                    },
                  },
                )
              }
            />
          </Modal>
        )}
      </LazyOverlay>
    </>
  )
}
