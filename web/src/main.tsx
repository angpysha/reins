import { StrictMode } from 'react'
import { createRoot } from 'react-dom/client'
import './index.css'
import { browserSource } from './state/browser'
import { App } from './ui/App'
import { SignPage } from './ui/SignPage'

createRoot(document.getElementById('root')!).render(
  <StrictMode>
    {/* The window that signs has a server of its own, which knows no workspaces. */}
    {location.hash === '#/sign' ? <SignPage /> : <App source={browserSource()} />}
  </StrictMode>,
)
