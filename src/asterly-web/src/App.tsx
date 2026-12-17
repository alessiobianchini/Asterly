import { BrowserRouter, Route, Routes } from 'react-router-dom'
import { AuthGate } from './components/AuthGate'
import { ErrorBoundary } from './components/ErrorBoundary'
import { ConfirmProvider } from './components/ui/ConfirmDialog/ConfirmDialog'
import { ChatPage } from './pages/ChatPage'
import { SettingsPage } from './pages/SettingsPage'
import { WikiPageView } from './pages/WikiPage'

function App() {
  return (
    <ErrorBoundary>
      <ConfirmProvider>
        <AuthGate>
          <BrowserRouter>
            <Routes>
              <Route path="/" element={<ChatPage />} />
              <Route path="/settings" element={<SettingsPage />} />
              <Route path="/wiki" element={<WikiPageView />} />
            </Routes>
          </BrowserRouter>
        </AuthGate>
      </ConfirmProvider>
    </ErrorBoundary>
  )
}

export default App
