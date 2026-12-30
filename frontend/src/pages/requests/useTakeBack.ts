import { useQueryClient } from '@tanstack/react-query'
import { useLingui } from '@lingui/react/macro'
import { errorText } from '../../api/errorText'
import { askForSeries, seriesRequestsQuery, takeBackRequest, type SeriesRequest } from '../../api/requests'
import { forget, willLeave, willReturn } from '../../lib/reflow'
import { notifications } from '../../lib/toast'

/**
 * Takes the signed-in person off a request at once. Undo asks for the same again, which joins the
 * others when some were on it.
 */
export function useTakeBack() {
  const { t } = useLingui()
  const queryClient = useQueryClient()
  const { queryKey } = seriesRequestsQuery('all')
  const refresh = () => queryClient.invalidateQueries({ queryKey: ['requests'] })

  return async (request: SeriesRequest) => {
    const { id, title, coverUrl } = request
    await queryClient.cancelQueries({ queryKey })
    const before = queryClient.getQueryData(queryKey)
    willLeave(`request:${id}`)
    queryClient.setQueryData(queryKey, (rows) => rows?.filter((r) => r.id !== id))
    try {
      await takeBackRequest(id)
    } catch (error) {
      forget(`request:${id}`)
      queryClient.setQueryData(queryKey, before)
      void refresh()
      const reason = errorText(error)
      notifications.show({ color: 'var(--danger)', message: t`Could not take back ${title}: ${reason}` })
      return
    }
    void refresh()
    notifications.undo({
      name: title,
      cover: coverUrl,
      did: t`Request taken back`,
      onUndo: async () => {
        // The range as it was asked for, unless others are still on the one an admin adjusted.
        const original = request.editedAt !== null && request.others === 0
        const again = await askForSeries({
          kind: request.kind,
          metadataProviderId: request.metadataProviderId,
          seriesId: request.kind === 'Chapters' ? request.seriesId : null,
          chapterStart: original ? request.originalChapterStart : request.chapterStart,
          chapterEnd: original ? request.originalChapterEnd : request.chapterEnd,
          note: request.note,
        })
        willReturn(`request:${again.id}`)
        await refresh()
      },
    })
  }
}
