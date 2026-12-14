import { useMemo, useState } from 'react'
import { Link, useSearchParams } from 'react-router-dom'
import { keepPreviousData, useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { Ellipsis, Wrench, X } from 'lucide-react'
import { sileo } from 'sileo'
import { api } from '../../api/client'
import { ErrorModal, Pagination, useDebouncedValue } from '../_components'
import { RenewalSentence } from '../_sentences'
import { EmptyState, pageClass, PageHeader, RefreshButton, Stat, StatStrip, ViewToggle } from '../_ui'
import { statusLabel } from '../_status'
import { fmtDateTime, fmtMoney2, relativeTime } from '../_utils'
import { DataTable, type DataTableColumn } from '@/components/data-table'
import { Skeletonizer } from '@/components/skeletonizer'
import { FacetedFilter, type FacetOption } from '@/components/faceted-filter'
import { Badge } from '@/components/ui/badge'
import { Button } from '@/components/ui/button'
import { Card } from '@/components/ui/card'
import { DropdownMenu, DropdownMenuContent, DropdownMenuItem, DropdownMenuTrigger } from '@/components/ui/dropdown-menu'
import { Input } from '@/components/ui/input'
import { BpayPill, PaymentPill, SourcePill, StatusCell } from './cells'
import { canRetry, PAGE_SIZE, SKELETON_ROWS, SKELETON_SUMMARY, SOURCE_WORDS, type Renewal, type Summary, type ViewMode } from './model'
import { ReconcileDialog } from './ReconcileDialog'

/** When a try last touched ASIC: the list is sorted by it, and grouped by its day. */
const triedAt = (r: Renewal) => r.lastAttemptAt ?? r.initiatedAt

/** "Today", "Yesterday", or "Wed 3 Dec" (with the year once it isn't this year). */
function dayLabel(iso: string): string {
  const d = new Date(iso)
  const today = new Date()
  const yesterday = new Date(today); yesterday.setDate(today.getDate() - 1)
  if (d.toDateString() === today.toDateString()) return 'Today'
  if (d.toDateString() === yesterday.toDateString()) return 'Yesterday'
  return d.toLocaleDateString('en-AU', { weekday: 'short', day: 'numeric', month: 'short', ...(d.getFullYear() === today.getFullYear() ? {} : { year: 'numeric' }) })
}

/**
 * ASIC runs: every time Renewtron tried a name at ASIC, the latest try first, and at the top when
 * the last one was and how today's went. Each paid name's own story is on the Renewals page; this
 * is the log across all of them.
 */
export default function Renewals() {
  const [viewMode, setViewMode] = useState<ViewMode>('Sentences')
  const [page, setPage] = useState(1)

  // The status filter lives in the address, so the counts at the top can link to it.
  const [searchParams, setSearchParams] = useSearchParams()
  const statuses = useMemo(() => (searchParams.get('status') ?? '').split(',').filter(Boolean), [searchParams])
  const setStatuses = (v: string[]) => {
    setPage(1)
    const next = new URLSearchParams(searchParams)
    if (v.length > 0) next.set('status', v.join(',')); else next.delete('status')
    setSearchParams(next, { replace: true })
  }

  const [abnInput, setAbnInput] = useState('')
  const abn = useDebouncedValue(abnInput, 300)
  const [sources, setSources] = useState<string[]>([])
  const [reconcileOpen, setReconcileOpen] = useState(false)
  const [errorModal, setErrorModal] = useState<string | null>(null)

  const queryClient = useQueryClient()
  const { data, isFetching, isPending, isPlaceholderData, refetch } = useQuery({
    queryKey: ['admin-renewals', { abn, statuses, sources, page }],
    queryFn: () => api.admin.renewals({
      abn: abn || undefined,
      status: statuses.join(',') || undefined,
      source: sources.join(',') || undefined,
      page,
      pageSize: PAGE_SIZE,
    }),
    placeholderData: keepPreviousData,
    // While a try is under way, keep the page current.
    refetchInterval: (query) => (query.state.data?.summary.today.going ?? 0) > 0
      || query.state.data?.items.some((r) => r.status === 'Processing' || r.status === 'Pending') ? 5000 : false,
  })
  const invalidate = () => queryClient.invalidateQueries({ queryKey: ['admin-renewals'] })

  const retryOneMutation = useMutation({
    mutationFn: (id: string) => api.admin.retryRenewal(id),
    onSettled: () => void invalidate(),
  })
  const retryOne = (id: string) => {
    void sileo.promise(retryOneMutation.mutateAsync(id), {
      loading: { title: 'Retrying renewal…' },
      success: (r) => ({ title: r.message ?? 'Renewal queued for retry.' }),
      error: (e) => ({ title: 'Retry failed', description: e instanceof Error ? e.message : undefined }),
    }).catch(() => {})
  }
  const retrying = (id: string) => retryOneMutation.isPending && retryOneMutation.variables === id

  const totalCount = data?.totalCount ?? 0
  const renewals = data?.items ?? []
  const shown = isPending ? SKELETON_ROWS : renewals
  const summary: Summary = data?.summary ?? SKELETON_SUMMARY
  const facets = data?.facets ?? { status: [], source: [], initiatedBy: [], errorCategory: [] }

  // The page's tries, a block per day.
  const days = useMemo(() => {
    const out: Array<{ label: string; items: Renewal[] }> = []
    for (const r of shown) {
      const label = dayLabel(triedAt(r))
      const last = out[out.length - 1]
      if (last?.label === label) last.items.push(r)
      else out.push({ label, items: [r] })
    }
    return out
  }, [shown])

  const hasActiveFilters = !!abnInput || statuses.length > 0 || sources.length > 0
  const resetFilters = () => { setAbnInput(''); setSources([]); setStatuses([]) }

  const statusOptions: FacetOption[] = facets.status.map((f) => ({ value: f.value, label: statusLabel('renewal', f.value), count: f.count }))
  const sourceOptions: FacetOption[] = facets.source.map((f) => ({ value: f.value, label: SOURCE_WORDS[f.value] ?? f.value, count: f.count }))

  const columns = useMemo<DataTableColumn<Renewal>[]>(() => [
    {
      id: 'business',
      accessorKey: 'businessName',
      header: 'Business',
      meta: { sticky: true, className: 'min-w-28 max-w-[38vw] sm:min-w-60 sm:max-w-76' },
      cell: ({ row }) => {
        const r = row.original
        return (
          <div>
            <Link to={`/admin/asic-runs/${r.id}`} className="block truncate font-medium hover:underline">{r.businessName}</Link>
            <div className="hidden truncate text-caption text-muted-foreground sm:block">
              <span className="font-mono tabular-nums">{r.abn}</span>
              {' · '}
              {r.lead ? (
                <Link to={`/admin/leads/${r.lead.id}`} className="hover:underline" title={r.lead.email}>{r.lead.fullName}</Link>
              ) : (r.email ?? 'no lead')}
            </div>
          </div>
        )
      },
    },
    {
      id: 'tried',
      header: 'Last tried',
      meta: { className: 'whitespace-nowrap tabular-nums' },
      cell: ({ row }) => {
        const r = row.original
        return (
          <div>
            <div title={fmtDateTime(triedAt(r))}>{relativeTime(triedAt(r))}</div>
            {r.attemptCount > 1 ? <div className="text-caption text-muted-foreground">{r.attemptCount} tries</div> : null}
          </div>
        )
      },
    },
    {
      accessorKey: 'status',
      header: 'Status',
      cell: ({ row }) => <StatusCell r={row.original} onError={setErrorModal} />,
    },
    {
      accessorKey: 'amount',
      header: 'Amount',
      meta: { className: 'text-right font-mono tabular-nums', headerClassName: 'text-right', hideBelow: 'sm' },
      cell: ({ row }) => fmtMoney2(row.original.amount),
    },
    {
      id: 'sourcePayment',
      header: 'Source and payment',
      enableSorting: false,
      meta: { hideBelow: 'md' },
      cell: ({ row }) => (
        <div>
          <div className="flex flex-wrap items-center gap-1">
            <SourcePill source={row.original.source} />
            {row.original.isTest ? <Badge variant="outline">Test</Badge> : null}
            <BpayPill r={row.original} />
          </div>
          <div className="mt-1"><PaymentPill r={row.original} /></div>
        </div>
      ),
    },
    {
      id: 'actions',
      header: () => <span className="sr-only">Actions</span>,
      enableSorting: false,
      meta: { className: 'text-right' },
      cell: ({ row }) => {
        const r = row.original
        return canRetry(r) ? (
          <Button size="sm" variant="outline" onClick={() => retryOne(r.id)} disabled={retrying(r.id)}>
            {retrying(r.id) ? 'Retrying…' : 'Retry'}
          </Button>
        ) : null
      },
    },
    // eslint-disable-next-line react-hooks/exhaustive-deps
  ], [retryOneMutation.isPending, retryOneMutation.variables])

  const t = summary.today
  return (
    <div className={pageClass()}>
      <PageHeader
        title="ASIC runs"
        subtitle="Every time Renewtron tried a name at ASIC, the latest first."
        right={
          <DropdownMenu>
            <DropdownMenuTrigger asChild>
              <Button variant="outline" size="sm" aria-label="More actions"><Ellipsis /> More</Button>
            </DropdownMenuTrigger>
            <DropdownMenuContent align="end">
              <DropdownMenuItem onSelect={() => setReconcileOpen(true)}><Wrench /> Repair stuck runs…</DropdownMenuItem>
            </DropdownMenuContent>
          </DropdownMenu>
        }
      />

      <Skeletonizer loading={isPending}>
        <LastRun summary={summary} />
        <StatStrip className="mt-3" cols="grid-cols-2 sm:grid-cols-4">
          <Stat label="Tried today" period={summary.week.tried > 0 ? `${summary.week.tried} in 7 days` : undefined} value={String(t.tried)}
            sub={t.tried === 1 ? 'name' : 'names'} hint="Names Renewtron tried at ASIC today (Sydney time), counted once however many times it tried." />
          <Stat label="Renewed" value={String(t.renewed)} sub={`${summary.week.renewed} in 7 days`} to="?status=Completed" />
          <Stat label="Still going" value={String(t.going + t.stuck)} dot={t.stuck > 0 ? 'waiting' : null}
            sub={t.stuck > 0 ? `${t.stuck} stuck` : t.going > 0 ? 'checking every 5s' : 'none'} to="?status=Pending,Processing"
            hint="Under way at ASIC. Stuck means no word for two hours: the 5:30 am repair starts them again." />
          <Stat label="Didn’t renew" value={String(t.failed + t.willRetry)} dot={t.failed > 0 ? 'action' : null}
            sub={t.willRetry > 0 ? `${t.willRetry} will retry on their own` : `${summary.week.failed} in 7 days`} to="?status=Failed"
            hint="Tries that failed today. Some retry on their own (ASIC busy, not due yet); the rest are on Renewals to fix." />
        </StatStrip>
      </Skeletonizer>

      <div className="mt-6 flex flex-wrap items-center gap-2">
        <Input
          value={abnInput}
          onChange={(e) => { setPage(1); setAbnInput(e.target.value) }}
          placeholder="Filter ABN…"
          inputMode="numeric"
          className="h-8 w-full font-mono tabular-nums placeholder:font-sans sm:w-40"
        />
        <FacetedFilter title="Status" options={statusOptions} selected={statuses} onChange={setStatuses} />
        <FacetedFilter title="Source" options={sourceOptions} selected={sources} onChange={(v) => { setPage(1); setSources(v) }} />
        {hasActiveFilters ? (
          <Button variant="ghost" size="sm" onClick={resetFilters}>Reset <X /></Button>
        ) : null}
        <div className="ml-auto flex items-center gap-2">
          <ViewToggle<ViewMode> value={viewMode} options={[{ value: 'Sentences', label: 'Sentence view' }, { value: 'Table', label: 'Table view' }]} onChange={setViewMode} />
          <RefreshButton onClick={() => void refetch()} busy={isFetching} />
        </div>
      </div>

      <div className="mt-4">
        {viewMode === 'Sentences' ? (
          shown.length === 0 ? (
            <EmptyState title={hasActiveFilters ? 'Nothing matches these filters' : 'No runs yet'} />
          ) : (
            <Skeletonizer loading={isPending}>
              <div className="space-y-5">
                {days.map((d) => (
                  <section key={d.label}>
                    <h2 className="mb-2 text-sm font-medium text-muted-foreground">{d.label}</h2>
                    <Card className="gap-0 overflow-hidden py-0">
                      {d.items.map((r) => (
                        <RenewalSentence key={r.id} r={r} actions={canRetry(r) ? (
                          <Button size="sm" variant="outline" disabled={retrying(r.id)} onClick={() => retryOne(r.id)}>Retry</Button>
                        ) : null} />
                      ))}
                    </Card>
                  </section>
                ))}
              </div>
            </Skeletonizer>
          )
        ) : (
          <DataTable columns={columns} data={renewals} loading={isPending || (isFetching && isPlaceholderData)} skeleton={SKELETON_ROWS} empty={<EmptyState title="Nothing matches these filters" />} />
        )}

        <Pagination page={page} pageSize={PAGE_SIZE} total={totalCount} onPage={setPage} />
      </div>

      <ReconcileDialog open={reconcileOpen} onClose={() => setReconcileOpen(false)} onDone={() => void invalidate()} />
      <ErrorModal open={errorModal !== null} message={errorModal ?? ''} onClose={() => setErrorModal(null)} title="Renewal error details" />
    </div>
  )
}

/** One line: when Renewtron last tried ASIC, and when a name last renewed. */
function LastRun({ summary }: { summary: Summary }) {
  const when = (iso: string) => <time dateTime={iso} title={fmtDateTime(iso)} className="font-medium text-foreground">{relativeTime(iso)}</time>
  return (
    <p className="text-sm text-muted-foreground">
      {summary.lastAttemptAt
        ? <>Last tried ASIC {when(summary.lastAttemptAt)}<span className="hidden tabular-nums sm:inline"> ({fmtDateTime(summary.lastAttemptAt)})</span>.</>
        : 'Renewtron hasn’t tried ASIC yet.'}
      {summary.lastRenewedAt ? <> Last renewal went through {when(summary.lastRenewedAt)}.</> : null}
    </p>
  )
}
