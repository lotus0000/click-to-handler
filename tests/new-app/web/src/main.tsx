import { useState } from 'react'
import { createRoot } from 'react-dom/client'

function App() {
  const [reply, setReply] = useState('')

  async function sayHello() {
    const response = await fetch('/api/greet', { method: 'POST' })
    const data = (await response.json()) as { message: string }
    setReply(data.message)
  }

  return (
    <main>
      <button type="button" onClick={sayHello}>Say Hello</button>
      <p role="status">{reply}</p>
    </main>
  )
}

createRoot(document.getElementById('root')!).render(<App />)
