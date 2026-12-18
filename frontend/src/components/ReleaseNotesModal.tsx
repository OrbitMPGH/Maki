import '../styles/settings-modals.css'
import type { ReactNode } from 'react'
import { Anchor, Box, Button, Code, Modal, Stack, Text, Title } from '@mantine/core'
import { useMediaQuery } from '@mantine/hooks'
import { Trans, useLingui } from '@lingui/react/macro'
import { IconExternalLink } from '../lib/icons'
import { ModalFooter, ModalHeading } from './ui/ModalShell'
import { MODAL_SIZE } from './ui/modalSizes'
import { nestListItems, parseReleaseNotes, type ListNode } from '../lib/releaseNotes'

const REPO_URL = 'https://github.com/OrbitMPGH/Maki'

/** Bold, inline code, links, bare URLs and `#123` references; anything else stays text. */
function Inline({ text }: { text: string }) {
  const out: ReactNode[] = []
  const pattern =
    /\*\*(.+?)\*\*|`([^`]+)`|\[([^\]]+)\]\((https:\/\/[^)\s]+)\)|(https:\/\/[^\s)]+)|(^|[\s(])#(\d+)\b/g
  let at = 0
  let m: RegExpExecArray | null
  while ((m = pattern.exec(text))) {
    const start = m.index + (m[6]?.length ?? 0)
    if (start > at) out.push(text.slice(at, start))
    const key = out.length
    if (m[1] !== undefined) out.push(<strong key={key}><Inline text={m[1]} /></strong>)
    else if (m[2] !== undefined) out.push(<Code key={key}>{m[2]}</Code>)
    else if (m[3] !== undefined) out.push(<ExternalLink key={key} href={m[4]}><Inline text={m[3]} /></ExternalLink>)
    else if (m[5] !== undefined) out.push(<ExternalLink key={key} href={m[5]}>{m[5]}</ExternalLink>)
    else out.push(<ExternalLink key={key} href={`${REPO_URL}/issues/${m[7]}`}>#{m[7]}</ExternalLink>)
    at = m.index + m[0].length
  }
  if (at < text.length) out.push(text.slice(at))
  return <>{out}</>
}

function ExternalLink({ href, children }: { href: string; children: ReactNode }) {
  return (
    <Anchor href={href} target="_blank" rel="noreferrer" c="var(--brand-fg)" inherit>
      {children}
    </Anchor>
  )
}

export function ReleaseNotesBody({ notes }: { notes: string }) {
  // The modal title already names the release, so a leading "Release vX" heading would repeat it.
  const blocks = parseReleaseNotes(notes).filter((b, i) => !(i === 0 && b.kind === 'heading' && b.level === 1))

  return (
    <Stack gap="sm" className="release-notes">
      {blocks.map((b, i) => {
        switch (b.kind) {
          case 'heading':
            return (
              <Title key={i} order={b.level <= 2 ? 3 : 4} fz={b.level <= 2 ? 'lg' : 'md'} mt={i === 0 ? 0 : 'md'}>
                <Inline text={b.text} />
              </Title>
            )
          case 'video':
            return (
              <video
                key={i}
                className="release-notes-media"
                src={b.src}
                controls
                muted
                playsInline
                preload="metadata"
              />
            )
          case 'image':
            return <img key={i} className="release-notes-media" src={b.src} alt={b.alt} loading="lazy" />
          case 'list':
            return <BulletList key={i} nodes={nestListItems(b.items)} />
          default:
            return (
              <Text key={i} size="sm" c="var(--ink-2)">
                <Inline text={b.text} />
              </Text>
            )
        }
      })}
    </Stack>
  )
}

function BulletList({ nodes, nested }: { nodes: ListNode[]; nested?: boolean }) {
  return (
    <Box component="ul" m={0} mt={nested ? 4 : 0} pl="lg" className="release-notes-list">
      {nodes.map((node, i) => (
        <Text key={i} component="li" size="sm" c="var(--ink-2)">
          <Inline text={node.text} />
          {node.children.length > 0 && <BulletList nodes={node.children} nested />}
        </Text>
      ))}
    </Box>
  )
}

export function ReleaseNotesModal({
  opened,
  onClose,
  version,
  notes,
  releaseUrl,
}: {
  opened: boolean
  onClose: () => void
  version: string
  notes: string
  releaseUrl?: string | null
}) {
  const { t } = useLingui()
  const phone = useMediaQuery('(max-width: 48em)') ?? false

  return (
    <Modal
      opened={opened}
      onClose={onClose}
      size={MODAL_SIZE.wide}
      fullScreen={phone}
      title={<ModalHeading title={t`What's new in Maki ${version}`} />}
    >
      <Stack gap="lg">
        {opened && <ReleaseNotesBody notes={notes} />}
        <ModalFooter>
          <Button
            component="a"
            href={releaseUrl ?? `${REPO_URL}/releases/tag/v${version}`}
            target="_blank"
            rel="noreferrer"
            variant="default"
            leftSection={<IconExternalLink size={16} />}
          >
            <Trans>Open on GitHub</Trans>
          </Button>
          <Button onClick={onClose}>
            <Trans>Done</Trans>
          </Button>
        </ModalFooter>
      </Stack>
    </Modal>
  )
}
