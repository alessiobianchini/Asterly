import { BrowserRouter, Route, Routes } from 'react-router-dom'
import { AuthGate } from './components/AuthGate'
import { ErrorBoundary } from './components/ErrorBoundary'
import { ChatPage } from './pages/ChatPage'
import { SettingsPage } from './pages/SettingsPage'
import { WikiPageView } from './pages/WikiPage'

function App() {
  return (
    <ErrorBoundary>
      <AuthGate>
        <BrowserRouter>
          <Routes>
            <Route path="/" element={<ChatPage />} />
            <Route path="/settings" element={<SettingsPage />} />
            <Route path="/wiki" element={<WikiPageView />} />
          </Routes>
        </BrowserRouter>
      </AuthGate>
    </ErrorBoundary>
  )
}

export default App
