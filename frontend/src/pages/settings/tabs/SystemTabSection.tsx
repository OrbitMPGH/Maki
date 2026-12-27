import { NetworkSection } from '../../../components/settings/SecuritySection'
import { LogsSection } from '../LogsSection'
import { SetupGuideSection } from '../ServerOverview'
import { BackupSection, HealthSettingsSection, ImageCacheSection, UpdatesSection } from '../SystemCards'

export { Layout } from './SystemTabLayout'

export default function SystemTabSection({ id }: { id: string }) {
  switch (id) {
    case 'network':
      return <NetworkSection />
    case 'backup':
      return <BackupSection />
    case 'image-cache':
      return <ImageCacheSection />
    case 'health':
      return <HealthSettingsSection />
    case 'logs':
      return <LogsSection />
    case 'updates':
      return <UpdatesSection />
    case 'setup-guide':
      return <SetupGuideSection />
    default:
      return null
  }
}
