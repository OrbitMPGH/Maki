import { DefBtn } from '@/components/ui/Text'
import { useState } from 'react'
import { Button, Radio } from '@mantine/core'
import { Plural, Trans } from '@lingui/react/macro'
import { useArchivePreview } from '@/api/hooks'
import { ModalNote } from '../ui/ModalShell'
import { FormModal } from '../FormModal'

type Choice = 'download' | 'only'

export function RestoreSeriesDialog({ opened, onClose, seriesId = null, removedCount = 0, onRestore, canDownload = true, loading }:  {
  opened: boolean; onClose: () => void; seriesId?: number | null; removedCount?: number; onRestore: (redownload: boolean) => void;
  canDownload?: boolean; loading?: boolean;
}) {
  const { data: preview } = useArchivePreview(seriesId, opened)
  const count = seriesId === null ? removedCount : preview?.redownloadableChapters
  const nothingWanted = seriesId !== null && count === 0
  const offerDownload = canDownload && count !== 0
  const [choice, setChoice] = useState<Choice>('download')
  const download = offerDownload && choice === 'download'
  return (
    <FormModal opened={opened} onClose={onClose} title={<Trans context="series">Restore to the library?</Trans>} gap="md" status={ offerDownload && count ? <Plural value={count} one="# chapter wanted" other="# chapters wanted" /> : null } actions={<><DefBtn onClick={onClose} disabled={loading}><Trans>Cancel</Trans></DefBtn>
        <Button loading={loading} onClick={() => onRestore(download)}>
          {download ? (<Trans context="series">Restore and download</Trans>) : nothingWanted ? (<Trans context="series">Restore</Trans>) : (<Trans context="series">Restore only</Trans>)}
        </Button></>}>
      {nothingWanted && (<ModalNote tone="info"><Trans>None of the removed chapters are still wanted, so nothing would be downloaded.</Trans></ModalNote>)}
        {!nothingWanted && !offerDownload && (<ModalNote tone="info"><Trans>Restores the series without downloading anything.</Trans></ModalNote>)}
        {offerDownload && (
          <Radio.Group
            value={choice} onChange={(next) => setChoice(next as Choice)}
            label={
              count ? (<Plural value={count} one="Download the # removed chapter again?" other="Download the # removed chapters again?" />) : (<Trans>Download the removed chapters again?</Trans>)
            }
          >
            <div className="modal-choice-list">
              <Radio value="download" label={<Trans context="series">Restore and download</Trans>} description={<Trans>Queues the removed chapters that are still wanted.</Trans>} />
              <Radio value="only" label={<Trans context="series">Restore only</Trans>} />
            </div>
          </Radio.Group>
        )}
    </FormModal>
  )
}
