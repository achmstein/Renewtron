import { lazy, Suspense, useEffect } from 'react'
import { Route, Routes, useLocation } from 'react-router-dom'
import SiteHeader from './components/SiteHeader'
import SiteFooter from './components/SiteFooter'
import LoginPage from './pages/LoginPage'
import UpdateAsicKeyPage from './pages/UpdateAsicKeyPage'
import WelcomePage from './pages/WelcomePage'
import SignLinkPage from './pages/SignLinkPage'
import StartPage from './wizard/StartPage'
import DetailsPage from './wizard/DetailsPage'
import CheckingPage from './wizard/CheckingPage'
import SelectNamesPage from './wizard/SelectNamesPage'
import PaymentPage from './wizard/PaymentPage'
import ConfirmationPage from './wizard/ConfirmationPage'
import NotAvailablePage from './wizard/NotAvailablePage'
import RegisterPage from './register/RegisterPage'
import RegisterPayPage from './register/RegisterPayPage'
import RegisterDonePage from './register/RegisterDonePage'
import RequireAuth from './auth/RequireAuth'
import { AppLoading } from './components/AppLoading'
import { isPrivatePath, syncClarityWithPath } from './lib/siteConfig'

const loadAdmin = () => import('./admin/AdminRoutes')
const AdminRoutes = lazy(loadAdmin)
// Opening the admin directly: fetch its code alongside the sign-in check, not after it.
if (window.location.pathname.startsWith('/admin')) void loadAdmin()

export default function App() {
  const { pathname } = useLocation()
  // The original Blazor /Account/Login used EmptyLayout — no header, no footer.
  // Admin uses its own AdminLayout (gray-800 nav), so no public chrome there either.
  const chromeless = isPrivatePath(pathname)

  useEffect(() => syncClarityWithPath(pathname), [pathname])

  return (
    <div className="min-h-screen flex flex-col bg-[#F7F9FC]">
      {chromeless ? null : <SiteHeader />}

      <main className="flex-1 flex flex-col">
        <Routes>
          <Route path="/" element={<StartPage />} />
          <Route path="/start" element={<StartPage />} />
          <Route path="/details" element={<DetailsPage />} />
          <Route path="/checking/:leadId" element={<CheckingPage />} />
          <Route path="/select-names/:leadId" element={<SelectNamesPage />} />
          <Route path="/payment/:leadId" element={<PaymentPage />} />
          <Route path="/confirmation/:leadId" element={<ConfirmationPage />} />
          <Route path="/not-available/:leadId" element={<NotAvailablePage />} />

          {/* Registering a new business name (applyforanabn.au/register links here). */}
          <Route path="/register" element={<RegisterPage />} />
          <Route path="/register/:id/pay" element={<RegisterPayPage />} />
          <Route path="/register/:id/done" element={<RegisterDonePage />} />

          {/* Same path as the old Ontraport page (idealbusiness.au/updateasickey) so links carry over. */}
          <Route path="/updateasickey" element={<UpdateAsicKeyPage />} />
          <Route path="/update-asic-key" element={<UpdateAsicKeyPage />} />

          {/* After paying on an Ontraport order form: straight into the Business Portal. */}
          <Route path="/welcome" element={<WelcomePage />} />

          {/* The signing link emailed to a client who hasn't signed the declaration ASIC needs. */}
          <Route path="/sign" element={<SignLinkPage />} />

          <Route path="/login" element={<LoginPage />} />

          <Route
            path="/admin/*"
            element={
              <RequireAuth>
                <Suspense fallback={<AppLoading />}>
                  <AdminRoutes />
                </Suspense>
              </RequireAuth>
            }
          />
        </Routes>
      </main>

      {chromeless ? null : <SiteFooter />}
    </div>
  )
}
