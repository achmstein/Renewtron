import type { api } from '../../api/client'
import { sample } from '@/components/skeleton-samples'
import { sampleRows } from '@/components/skeletonizer'

export type RenewalsResponse = Awaited<ReturnType<typeof api.admin.renewals>>
export type Renewal = RenewalsResponse['items'][number]
export type Summary = RenewalsResponse['summary']
export type Facets = RenewalsResponse['facets']

export type ViewMode = 'Sentences' | 'Table'

const SAMPLE_STATUSES: Renewal['status'][] = ['Completed', 'Failed', 'Completed', 'Processing']
export const SKELETON_ROWS = sampleRows<Renewal>(8, (i) => ({
  id: sample.id(i), abn: sample.abn(i), businessName: sample.business(i), renewalYears: i % 3 === 0 ? 3 : 1,
  amount: sample.money(i), status: SAMPLE_STATUSES[i % SAMPLE_STATUSES.length], source: 'Renewtron', paymentType: 'Stripe',
  initiatedAt: sample.daysAgo(i), completedAt: i % 2 === 0 ? sample.daysAgo(i) : null, email: sample.email(i),
  errorMessage: i % 4 === 1 ? sample.text(0) : null, errorCategory: i % 4 === 1 ? 'CardDeclined' : null, attemptCount: 1, lastAttemptAt: sample.daysAgo(i),
  initiatedByLabel: 'Customer', stripePaymentSucceeded: true, cardBrand: 'visa', cardLast4: '4242',
  lead: { id: sample.id(100 + i), fullName: sample.name(i), email: sample.email(i) }, timeInStatusHours: 2 + i,
}))
export const PAGE_SIZE = 10

export function canRetry(r: Renewal) {
  return r.status === 'Failed' && ((r.paymentType === 'Stripe' && r.stripePaymentSucceeded) || r.paymentType === 'External')
}

/** Operator-friendly names for RenewalErrorCategories values. */
export function categoryLabel(category: string): string {
  switch (category) {
    case 'Transient':         return 'Network/ASIC'
    case 'NotDueYet':         return 'Not due yet'
    case 'AlreadyInProgress': return 'In progress'
    case 'PaymentRisk':       return 'Verify payment'
    case 'CardDeclined':      return 'Card declined'
    case 'BankCodeMissing':   return 'Bank code not received'
    case 'Terminal':          return 'Bad data'
    default:                  return category
  }
}

const TALLY = { tried: 12, renewed: 9, going: 1, stuck: 0, willRetry: 1, failed: 1 }
export const SKELETON_SUMMARY: Summary = { lastAttemptAt: sample.daysAgo(0), lastRenewedAt: sample.daysAgo(0), today: TALLY, week: TALLY }

export const SOURCE_WORDS: Record<string, string> = { Renewtron: 'Direct', Ontraport: 'Ontraport', BulkUpload: 'Bulk upload' }
