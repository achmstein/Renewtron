import { useEffect, useState } from 'react'
import { useSearchParams } from 'react-router-dom'
import { api } from '../api/client'
import GridBackground from '../components/GridBackground'
import SignStep from '../wizard/SignStep'

/*
 * /sign?t=… — the link we email a client who hasn't signed the declaration ASIC needs before it
 * will send their ASIC key (they paid before the signing page existed, or left it). Same page as
 * after paying, greeting them by name; then a thank-you.
 */

type View =
  | { kind: 'loading' }
  | { kind: 'open'; firstName: string; names: string[] }
  | { kind: 'done' }
  | { kind: 'invalid' }

export default function SignLinkPage() {
  const [params] = useSearchParams()
  const token = params.get('t') ?? ''
  const [view, setView] = useState<View>(token ? { kind: 'loading' } : { kind: 'invalid' })

  useEffect(() => {
    if (!token) return
    let active = true
    api.signLink(token)
      .then((r) => {
        if (!active) return
        if (r.status === 'open') setView({ kind: 'open', firstName: r.firstName, names: r.names })
        else setView({ kind: r.status === 'signed' ? 'done' : 'invalid' })
      })
      .catch(() => { if (active) setView({ kind: 'invalid' }) })
    return () => { active = false }
  }, [token])

  if (view.kind === 'open') {
    return (
      <SignStep
        names={view.names}
        fromLink={{ firstName: view.firstName }}
        send={async (signature) => {
          const r = await api.sign({ token, signature })
          if (r.status !== 'signed') throw new Error('This link has expired. Please contact us for a new one.')
        }}
        onDone={() => setView({ kind: 'done' })}
      />
    )
  }

  return (
    <div className="relative isolate flex-1 overflow-auto">
      <GridBackground />
      <div className="mx-auto max-w-md px-6 py-16 sm:py-24">
        <div className="rounded-xl bg-white p-8 text-center shadow-lg ring-1 ring-gray-200">
          {view.kind === 'loading' ? (
            <svg className="mx-auto h-8 w-8 animate-spin text-brand" fill="none" viewBox="0 0 24 24" aria-label="Loading">
              <circle className="opacity-25" cx="12" cy="12" r="10" stroke="currentColor" strokeWidth="4" />
              <path className="opacity-75" fill="currentColor" d="M4 12a8 8 0 018-8V0C5.373 0 0 5.373 0 12h4z" />
            </svg>
          ) : view.kind === 'done' ? (
            <>
              <div className="mx-auto flex h-14 w-14 items-center justify-center rounded-full bg-green-100">
                <svg className="h-8 w-8 text-green-600" fill="none" viewBox="0 0 24 24" strokeWidth="2" stroke="currentColor" aria-hidden>
                  <path strokeLinecap="round" strokeLinejoin="round" d="M5 13l4 4L19 7" />
                </svg>
              </div>
              <h1 className="mt-5 text-2xl font-bold tracking-tight text-gray-900">Thank you, you’ve signed</h1>
              <p className="mt-3 text-base text-gray-700">
                We’ll send your request to ASIC now, and ASIC will email your ASIC key. There’s nothing else you need to do.
              </p>
            </>
          ) : (
            <>
              <h1 className="text-2xl font-bold tracking-tight text-gray-900">This link doesn’t work</h1>
              <p className="mt-3 text-base text-gray-700">It may have expired. Please contact us and we’ll send you a new one.</p>
              <a href="mailto:businessnames@applyforanabn.com.au" className="mt-5 inline-block font-medium text-brand hover:text-brand-dark">
                businessnames@applyforanabn.com.au
              </a>
            </>
          )}
        </div>
      </div>
    </div>
  )
}
