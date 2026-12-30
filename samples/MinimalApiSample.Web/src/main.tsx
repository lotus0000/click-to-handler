import { StrictMode } from 'react'
import { createRoot } from 'react-dom/client'
import { App } from './App'
import './styles.css'

// click-to-handler runtime: development only. Production builds contain none of it (test/release.test.ts, verify-release.sh).
if (import.meta.env.DEV)
  void import('click-to-handler/runtime').then(m =>
    m.initClickToHandler({ collectorUrl: `${import.meta.env.BASE_URL}click-to-handler/v1/traces`, serviceName: 'MinimalApiSample.Web' }))

createRoot(document.getElementById('root')!).render(
  <StrictMode>
    <App />
  </StrictMode>,
)
