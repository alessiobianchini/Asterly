import { BrowserRouter, Link, Route, Routes } from 'react-router-dom'
import { ChatPage } from './pages/ChatPage'

function SettingsPlaceholder() {
  return (
    <div className="flex min-h-screen flex-col items-center justify-center gap-4 bg-slate-50 p-6 text-slate-800">
      <h1 className="text-xl font-semibold">Settings</h1>
      <p className="text-sm text-slate-500">
        Bot, LLM Endpoint, and Plugin management will be available here.
      </p>
      <Link
        to="/"
        className="rounded-lg bg-indigo-600 px-4 py-2 text-sm font-medium text-white hover:bg-indigo-700"
      >
        Back to Chat
      </Link>
    </div>
  )
}

function App() {
  return (
    <BrowserRouter>
      <Routes>
        <Route path="/" element={<ChatPage />} />
        <Route path="/settings" element={<SettingsPlaceholder />} />
      </Routes>
    </BrowserRouter>
  )
}

export default App
