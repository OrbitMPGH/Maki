import { useState } from 'react'
import {
  Button,
  Divider,
  Group,
  Modal,
  ScrollArea,
  Stack,
  Text,
  TextInput,
  UnstyledButton,
} from '@mantine/core'
import { useDebouncedValue } from '@mantine/hooks'
import { useMutation } from '@tanstack/react-query'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import { api } from '../../api/client'
import { errorText } from '../../api/errorText'
import { useMetadataSearch } from '../../api/hooks'
import type { MetadataSearchResult } from '../../api/types'
import { IconChevronRight } from '../../lib/icons'
import { EmptyState } from '../ui/EmptyState'
import { ListError, SkeletonRows, listState } from '../ui/ListState'
import { ModalFooter, ModalHeading } from '../ui/ModalShell'
import { StatusDot } from '../ui/StatusDot'
import { Thumb } from '../ui/Thumb'
import { MODAL_SIZE } from '../ui/modalSizes'

/**
 * Picks a MangaBaka match by hand, for an import folder or a series imported without one: a title
 * search (the same endpoint the Add dialog uses) or a pasted MangaBaka id, or a MangaBaka, AniList or
 * MyAnimeList link, which the server resolves to the MangaBaka series. Pasting needs the import
 * permission, so `allowPaste` hides it from everyone else.
 */
export function ImportMatchFinder({
  name,
  initialQuery,
  onPick,
  onClose,
  allowPaste = true,
  picking = false,
}: {
  name: string
  initialQuery: string
  onPick: (match: MetadataSearchResult) => void
  onClose: () => void
  allowPaste?: boolean
  picking?: boolean
}) {
  const { t } = useLingui()
  // Named for the message's placeholder, which keeps its translations; it can be a series title too.
  const folderName = name
  const [query, setQuery] = useState(initialQuery)
  const [debounced] = useDebouncedValue(query, 400)
  const [pasted, setPasted] = useState('')
  const search = useMetadataSearch(debounced)
  const resolve = useMutation({
    mutationFn: (value: string) =>
      api<MetadataSearchResult>(`/libraryimport/resolve?value=${encodeURIComponent(value)}`),
    onSuccess: onPick,
    meta: { silent: true },
  })
  const results = search.data ?? []

  const phase = debounced.trim().length > 1 ? listState(search) : null

  return (
    <Modal
      opened
      onClose={onClose}
      title={
        <ModalHeading title={t`Find a match for ${folderName}`} />
      }
      size={MODAL_SIZE.default}
    >
      <Stack gap="sm">
        <TextInput
          label={t`Search by title`}
          value={query}
          onChange={(e) => setQuery(e.currentTarget.value)}
          rightSection={search.isFetching ? <StatusDot tone="info" live aria-hidden /> : null}
          data-autofocus
        />
        {phase === 'pending' && (
          <div className="delayed-fallback" aria-busy>
            <SkeletonRows rows={3} height={48} gap={4} />
          </div>
        )}
        {phase === 'offline' && <EmptyState compact title={t`Not available offline`} />}
        {phase === 'error' && (
          <ListError title={t`Couldn't search for that title`} error={search.error} onRetry={search.refetch} />
        )}
        {phase === 'empty' && <EmptyState compact mood="asking" title={t`Nothing found for that title.`} />}
        {results.length > 0 && (
          <ScrollArea.Autosize mah={320} mx={-10} scrollbars="y">
            <div className="modal-list" style={{ marginInline: 10 }}>
              {results.map((r) => (
                <UnstyledButton
                  key={r.providerId}
                  onClick={() => onPick(r)}
                  disabled={picking}
                  className="modal-list-row"
                >
                  <Thumb src={r.coverUrl} size="sm" />
                  <div style={{ minWidth: 0, flex: 1 }}>
                    <Text size="sm" fw={600} lineClamp={1}>
                      {r.title}
                    </Text>
                    {r.year && (
                      <Text size="xs" c="var(--ink-3)">
                        {r.year}
                      </Text>
                    )}
                  </div>
                  <IconChevronRight size={16} color="var(--ink-4)" aria-hidden />
                </UnstyledButton>
              ))}
            </div>
          </ScrollArea.Autosize>
        )}
        {allowPaste && (
          <>
            <Divider label={t`or paste an id or link`} labelPosition="center" />
            <form
              onSubmit={(e) => {
                e.preventDefault()
                if (pasted.trim()) resolve.mutate(pasted.trim())
              }}
            >
              <Group align="flex-end" wrap="nowrap">
                <TextInput
                  style={{ flex: 1 }}
                  label={t`MangaBaka id, or a MangaBaka, AniList or MyAnimeList link`}
                  placeholder="https://anilist.co/manga/30013"
                  value={pasted}
                  onChange={(e) => {
                    setPasted(e.currentTarget.value)
                    resolve.reset()
                  }}
                  error={resolve.isError ? errorText(resolve.error) : undefined}
                />
                <Button type="submit" loading={resolve.isPending} disabled={!pasted.trim() || picking}>
                  <Trans>Use</Trans>
                </Button>
              </Group>
            </form>
          </>
        )}
        <ModalFooter status={<Plural value={results.length} one="# result" other="# results" />}>
          <Button variant="default" onClick={onClose}>
            <Trans>Cancel</Trans>
          </Button>
        </ModalFooter>
      </Stack>
    </Modal>
  )
}
