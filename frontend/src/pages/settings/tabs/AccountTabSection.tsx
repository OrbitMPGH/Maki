import { ApiKeysSection, SignInSection } from '../../../components/settings/AccountSection'

export default function AccountTabSection({ id }: { id: string }) {
  switch (id) {
    case 'sign-in':
      return <SignInSection />
    case 'api-keys':
      return <ApiKeysSection />
    default:
      return null
  }
}
