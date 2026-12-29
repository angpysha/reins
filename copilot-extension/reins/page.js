// The page of the canvas. Everything reins says comes in as text, never as markup.

const MINUTE = 60_000
const words = {
  outside: 'There is no workspace of reins here.',
  newer: 'This reins is newer than this canvas. After reins setup plugin --host copilot in a terminal: a new session.',
  silent: 'reins did not answer. Copilot may not find it, it may be older than this canvas, or it took too long; reins version in a terminal tells.',
}

const main = document.querySelector('main')
const footer = document.querySelector('footer')

const make = (tag, text, name = '') => {
  const node = document.createElement(tag)
  node.textContent = text
  node.className = name
  return node
}
const group = nodes => {
  const node = document.createElement('div')
  node.append(...nodes)
  return node
}
const button = (label, press) => {
  const node = make('button', label)
  node.addEventListener('click', press)
  return node
}

let now
let trouble = ''
let isAsking = false
let failures = 0
let resting = 0

const itemOf = item => {
  const row = make('div', '', 'item')
  row.append(make('span', item.text))
  if (item.id !== '') row.append(button('Open', () => dashboard(item.id)))
  return row
}

const draw = () => {
  const parts = trouble === '' ? [] : [make('p', trouble)]
  if (now.kind !== 'panel') {
    parts.push(make('p', words[now.kind]))
    if (now.kind === 'silent' && now.said !== '') parts.push(make('p', now.said, 'dim'))
  } else {
    const { title, session, waiting, items, more, notes, isPartly } = now.panel
    const none = isPartly ? 'Nothing waits for you, but something could not be read.' : 'Nothing waits for you.'
    parts.push(make('p', title, 'dim'))
    parts.push(group([make('h2', session === null ? 'This chat has no session.' : `This chat: ${session.title}`), ...(session?.lines ?? []).map(line => make('p', line))]))
    parts.push(group([make('h2', waiting === 0 ? none : `Waiting for you: ${waiting}`), ...items.map(itemOf), ...(more > 0 ? [make('p', `and ${more} more`, 'dim')] : [])]))
    if (notes.length > 0) parts.push(group(notes.map(note => make('p', note))))
  }
  main.replaceChildren(...parts)
  footer.replaceChildren(...(now.kind === 'silent' ? [] : [button('Dashboard', () => dashboard())]), button('Read again', ask))
}

async function ask() {
  if (isAsking) return
  isAsking = true
  try {
    now = await (await fetch('panel')).json()
  } catch {
    // the canvas is closed, or Copilot has ended
    now = { kind: 'silent', said: '' }
  } finally {
    isAsking = false
  }
  failures = now.kind === 'silent' ? failures + 1 : 0
  resting = Math.min(failures, 10)
  draw()
}

async function dashboard(id) {
  try {
    const answer = await (await fetch('open', { method: 'POST', body: JSON.stringify({ id }) })).json()
    trouble = answer.trouble === '' ? '' : `The dashboard did not open: ${answer.trouble}`
  } catch {
    trouble = 'The dashboard did not open: this canvas is closed'
  }
  draw()
}

// each minute while it is seen, and after failures only every second, third, ... and at last every eleventh
setInterval(() => {
  if (document.hidden) return
  if (resting > 0) resting -= 1
  else void ask()
}, MINUTE)
document.addEventListener('visibilitychange', () => {
  if (!document.hidden) void ask()
})
void ask()
