import GridBackground from '../components/GridBackground'

type Props = {
  /** The names being renewed; empty while they load. */
  names: string[]
  /** Seconds until the portal; null while the countdown hasn't started. */
  secondsLeft: number | null
  signInUrl: string
  /** Into the portal now (Continue pressed). */
  onGo: () => void
}

/**
 * "Payment received" between the checkout and the Business Portal. The few seconds it's on
 * screen let the portal set up the new account, so the sign-in link lands straight in.
 */
export default function PortalHandoff({ names, secondsLeft, signInUrl, onGo }: Props) {
  return (
    <div className="relative isolate overflow-auto flex-1">
      <GridBackground />
      <div className="mx-auto max-w-lg px-6 py-16 sm:py-24">
        <div className="rounded-xl bg-white p-8 text-center shadow-lg ring-1 ring-gray-200">
          <div className="mx-auto flex h-14 w-14 items-center justify-center rounded-full bg-green-100">
            <svg className="h-8 w-8 text-green-600" fill="none" viewBox="0 0 24 24" strokeWidth="2" stroke="currentColor" aria-hidden>
              <path strokeLinecap="round" strokeLinejoin="round" d="M5 13l4 4L19 7" />
            </svg>
          </div>
          <h1 className="mt-5 text-2xl font-bold tracking-tight text-gray-900">Payment received</h1>
          <p className="mt-3 text-base text-gray-700">
            {names.length === 0 ? (
              <>Your business name renewal is being processed.</>
            ) : names.length === 1 ? (
              <>Your business name <strong className="text-gray-900">{names[0]}</strong> is being renewed.</>
            ) : (
              <>Your business names <strong className="text-gray-900">{names.slice(0, -1).join(', ')}</strong> and{' '}
                <strong className="text-gray-900">{names[names.length - 1]}</strong> are being renewed.</>
            )}
          </p>

          <p className="mt-3 text-base text-gray-700">Shortly you will be redirected to the Business Names Portal.</p>

          <div className="mt-6 rounded-lg bg-gray-50 p-4 text-left text-sm text-gray-700 ring-1 ring-gray-100">
            <p className="font-medium text-gray-900">Inside the portal you can:</p>
            <ul className="mt-2 list-disc space-y-1 pl-5">
              <li>Track your business name renewal</li>
              <li>Renew additional business names</li>
              <li>Create or cancel business names</li>
              <li>Update your details</li>
              <li>Contact support</li>
            </ul>
          </div>

          <p className="mt-6 text-sm text-gray-500" aria-live="polite">
            {secondsLeft === null
              ? <>Redirecting…</>
              : secondsLeft > 0
                ? <>Redirecting in {secondsLeft}…</>
                : <>Opening the portal…</>}
          </p>
          <a
            href={signInUrl}
            onClick={(e) => { e.preventDefault(); onGo() }}
            className="mt-3 flex w-full justify-center rounded-md bg-brand px-4 py-3 text-sm font-semibold text-white shadow-sm hover:bg-brand-dark"
          >
            Continue to my portal
          </a>
        </div>
      </div>
    </div>
  )
}
