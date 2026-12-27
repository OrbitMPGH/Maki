import { QualityFormatsSection, UpgradeProfilesSection } from '../../../components/settings/UpgradeProfilesSection'
import {
  DownloadClientCard,
  DownloadQueueSection,
  FlareSolverrCard,
  IndexerSection,
  MadokamiCard,
  ReadFileCleanupSection,
  SourceLanguageSection,
  SourcePrioritySection,
  SourceProxyCard,
  UpgradeScanSection,
  VolumeReleasesSection,
} from '../DownloadCards'

export { Layout } from './DownloadsTabLayout'

export default function DownloadsTabSection({ id }: { id: string }) {
  switch (id) {
    case 'downloads':
      return <DownloadQueueSection />
    case 'read-cleanup':
      return <ReadFileCleanupSection />
    case 'languages':
      return <SourceLanguageSection />
    case 'sources':
      return <SourcePrioritySection />
    case 'flaresolverr':
      return <FlareSolverrCard />
    case 'madokami':
      return <MadokamiCard />
    case 'source-proxy':
      return <SourceProxyCard />
    case 'indexer':
      return <IndexerSection />
    case 'downloadclient':
      return <DownloadClientCard />
    case 'profiles':
      return <UpgradeProfilesSection />
    case 'formats':
      return <QualityFormatsSection />
    case 'upgrades':
      return <UpgradeScanSection />
    case 'volume-releases':
      return <VolumeReleasesSection />
    default:
      return null
  }
}
