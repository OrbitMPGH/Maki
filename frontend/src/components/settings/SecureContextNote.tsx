import { Anchor } from '@mantine/core'
import { Trans } from '@lingui/react/macro'
import { Note } from '../ui/Note'

const PROXY_DOCS = 'https://github.com/OrbitMPGH/Maki/blob/main/docs/exposing-to-the-internet.md'

export function SecureContextNote() {
  return (
    <Note action={ <Anchor href={PROXY_DOCS} target="_blank" rel="noreferrer" size="sm"><Trans>Reverse proxy setup</Trans></Anchor>}>
      <Trans>
        Offline reading and push notifications need Maki to be opened over HTTPS. Browsers switch
        them off on plain HTTP addresses other than localhost. Put Maki behind a reverse proxy with a
        certificate to use them.
      </Trans>
    </Note>
  )
}
