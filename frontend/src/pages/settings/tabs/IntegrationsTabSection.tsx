import { NotificationsSection } from '../../../components/NotificationsSection'
import { ImportListSettingsSection, KavitaCard, ScrobbleSection } from '../IntegrationCards'
import { SuwayomiCard } from '../SuwayomiCards'

export { Layout } from './IntegrationsTabLayout'

export default function IntegrationsTabSection({ id }: { id: string }) {
  switch (id) {
    case 'kavita':
      return <KavitaCard />
    case 'suwayomi':
      return <SuwayomiCard />
    case 'scrobbling':
      return <ScrobbleSection />
    case 'import-lists':
      return <ImportListSettingsSection />
    case 'notifications':
      return <NotificationsSection />
    default:
      return null
  }
}
