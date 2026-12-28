import { renderToStaticMarkup } from 'react-dom/server'
import type { ReactNode } from 'react'
import { describe, expect, test } from 'vitest'
import { hub, workspaceNamed } from '../fixtures'
import type { GateDoc, ReviewDoc, SigningWindow, SinceFile } from '../lib/answer'
import { emptyDraft, setComment } from '../lib/draft'
import type { Draft } from '../lib/draft'
import { view } from '../lib/rendered'
import { NowContext, ServerContext } from '../state/browser'
import { ChangeView, CommentForm, CommentItem, FileText, GateText, GateView, NotMarked, RenderedChange, ReviewView } from './AnswerPage'
import { SignView } from './SignPage'
import { GateHelp } from './shared'

const now = Date.parse('2026-12-22T14:00:00Z')
const html = (node: ReactNode, live = true) =>
  renderToStaticMarkup(
    <NowContext value={now}>
      <ServerContext value={{ live, refresh: () => {} }}>{node}</ServerContext>
    </NowContext>,
  )
const text = (markup: string) => markup.replace(/<[^>]*>/g, ' ').replace(/&#x27;/g, "'").replace(/&quot;/g, '"').replace(/&gt;/g, '>').replace(/&lt;/g, '<').replace(/&amp;/g, '&').replace(/\s+/g, ' ')
const evil = '<img src=x onerror=alert(1)>'

const review: ReviewDoc = {
  round: 2, open: true, closed: '', seen: 's1', changes: 'c1', verdict: null, verdict_from: null, verdict_problem: null, verdict_back: null, verdict_new_round: null,
  repos: [{ id: 'shop-api', path: 'shop-api' }, { id: '', path: '' }],
  parts: [
    { number: 1, path: 'shop-api/src/Cart.cs', repo: 'shop-api', state: 'changed', approved_in: 1, note: 'it changed since round 1', marks: [], loss: [] },
    { number: 2, path: 'shop-api/src/Kept.cs', repo: 'shop-api', state: 'approved', approved_in: 1, note: null, marks: [], loss: [] },
    { number: 3, path: `docs/${evil}.md`, repo: null, state: 'open', approved_in: null, note: null, marks: [], loss: [] },
  ],
  marks: { looked: true, notes: [] }, comments: [], by_rest: [], went_on: false, notes: ['1 file is not in the package'], since: null,
  earlier: { round: 1, comments: [{ id: 'C1', kind: 'change', path: 'shop-api/src/Cart.cs', repo: 'shop-api', lines: '3', text: 'an empty cart throws', reply: { done: true, missing: [], text: 'Cart.cs:3' } }] },
}
const nothing = () => {}
const reviewProps = {
  doc: review, draft: emptyDraft('s1'), dropped: false, commands: false, opened: null, problem: null, busy: false, pane: false, session: '20261222-x', folder: '/ws',
  load: () => new Promise<never>(() => {}), loadFile: () => new Promise<never>(() => {}), onDraft: nothing, onDelete: nothing, onSign: nothing,
}

const file = (number: number, path: string, state: SinceFile['state'], more: Partial<SinceFile> = {}): SinceFile =>
  ({ number, path, repo: 'shop-api', state, shown: true, note: '', other: '', whole: false, said: '', ...more })
const said = (id: string, path: string, lines: string | null, text: string, reply: string | null = 'done so') =>
  ({ id, kind: 'change' as const, path, repo: path === '' ? null : 'shop-api', lines, text, reply: reply === null ? null : { done: true, missing: [], text: reply } })

describe('what changed since the last answer', () => {
  const cart = 'shop-api/src/Cart.cs'
  const since = (files: SinceFile[], problems: string[] = []): ReviewDoc => ({ ...review, since: { round: 1, answered: 'the answer to round 1 was given file by file and is not signed', problems, files } })
  const page = (doc: ReviewDoc) => html(<ReviewView {...reviewProps} doc={doc} />)
  /** The panel of one file. */
  const panel = (doc: ReviewDoc, title: string) => page(doc).split('<li class="min-w-0').find((x) => text(x).includes(title)) ?? ''
  const changed = file(1, cart, 'changed')

  test('a file that changed has a switch, with the difference first', () => {
    const p = panel(since([changed]), '1. shop-api')
    expect(text(p)).toContain('Changed since your answer to round 1.')
    expect(p).toMatch(/role="group" aria-label="What is shown of shop-api\/src\/Cart\.cs"/)
    expect(p).toMatch(/aria-pressed="true"[^>]*>(<[^>]*>)*Since your last answer/)
    expect(p).toMatch(/aria-pressed="false"[^>]*>(<[^>]*>)*The whole change/)
  })

  test('a file nobody approved by itself opens with the whole change, and it says so', () => {
    const p = panel(since([{ ...changed, whole: true, said: 'This file was approved only by “rest ok”, in round 1' }]), '1. shop-api')
    expect(text(p)).toContain('Changed since your answer to round 1. This file was approved only by “rest ok”, in round 1. OK is for the whole file')
    expect(p).toMatch(/aria-pressed="false"[^>]*>(<[^>]*>)*Since your last answer/)
    expect(p).toMatch(/aria-pressed="true"[^>]*>(<[^>]*>)*The whole change/)
  })

  test('a file with a comment of the human opens with the difference, and says what is true of the rest', () => {
    const p = panel(since([{ ...changed, said: 'You asked for a change here in round 1; the rest of this file is not approved yet' }]), '1. shop-api')
    expect(text(p)).toContain('Changed since your answer to round 1. You asked for a change here in round 1; the rest of this file is not approved yet. OK is for the whole file')
    expect(p).toMatch(/aria-pressed="true"[^>]*>(<[^>]*>)*Since your last answer/)
  })

  test('how the last answer was given is said', () => {
    expect(text(page(since([changed])))).toContain('The answer to round 1 was given file by file and is not signed.')
    expect(text(page(review))).not.toContain('was given')
  })

  test('a file that did not change has none, and what else happened is said', () => {
    const words = (f: Partial<SinceFile> & Pick<SinceFile, 'state'>) => {
      const p = panel(since([{ ...changed, ...f }]), '1. shop-api')
      return [text(p), p.includes('Since your last answer')] as const
    }
    expect(words({ state: 'same', shown: false })[1]).toBe(false)
    expect(words({ state: 'same', shown: false })[0]).toContain('Not changed since your answer to round 1.')
    expect(words({ state: 'new' })[0]).toContain('New in this round: it was not in round 1.')
    expect(words({ state: 'new' })[1]).toBe(false)
    expect(words({ state: 'new', other: 'old.cs' })[0]).toContain('New in this round: it looks like old.cs under a new name.')
    expect(words({ state: 'deleted' })).toEqual([expect.stringContaining('Deleted since your answer to round 1.'), true])
    expect(words({ state: 'deleted', other: 'n.cs' })[0]).toContain('Deleted since your answer to round 1, or renamed to n.cs.')
    expect(words({ state: 'restored' })[0]).toContain('It was deleted in round 1 and is there again.')
    expect(words({ state: 'unknown', shown: false, note: '' })).toEqual([expect.stringContaining('Not compared with round 1.'), false])
    const inside = words({ state: 'not_shown', shown: false, note: 'only its commit is in the diff, and files in it changed' })
    expect(inside).toEqual([expect.stringContaining('Changed since your answer to round 1, but the difference does not show it: only its commit is in the diff, and files in it changed.'), false])
    expect(inside[0]).not.toContain('Not changed')
    // the difference has no lines to show: the whole change is what there is
    expect(words({ state: 'changed', shown: false, note: 'it is no text' })).toEqual([expect.stringContaining('Changed since your answer to round 1: it is no text.'), false])
    // the first round, and a file nothing is known of
    expect(page(review)).not.toContain('your answer to round')
    expect(page(since([]))).not.toContain('your answer to round')
  })

  test('a file that is not in the round any more is not left out', () => {
    const doc = since([changed, file(4, 'shop-api/src/Taken.cs', 'back'), file(5, `shop-api/${evil}`, 'back', { other: 'shop-api/New.cs' }), file(6, 'shop-api/x.cs', 'back', { shown: false })])
    const p = page({ ...doc, earlier: { round: 1, comments: [said('C2', 'shop-api/src/Taken.cs', null, 'take it back')] } })
    expect(p).not.toContain('<img')
    const words = text(p)
    expect(words).toContain('In round 1 and not in this one (3)')
    expect(words).toContain('shop-api/src/Taken.cs Back as it was before the change.')
    expect(words).toContain('Back as it was before the change, or renamed to shop-api/New.cs.')
    expect(words).toContain('take it back')
    expect(p).toContain('aria-label="Show what was taken back: shop-api/src/Taken.cs"')
    expect(p).not.toContain('taken back: shop-api/x.cs')
    // it has no number to answer
    expect(words).not.toContain('4. shop-api/src/Taken.cs')
    expect(words).toContain('They need no answer.')
  })

  test('a file that is only not listed is never called back', () => {
    const words = text(page(since([changed, file(4, 'shop-api/.env', 'unlisted', { shown: false, note: 'it still lies on disk; git ignores it now' })])))
    expect(words).toContain('shop-api/.env Not in this round, and not as before the change: it still lies on disk; git ignores it now.')
    expect(words).not.toContain('Back as it was')
    expect(words).not.toContain('They need no answer.')
    expect(words).toContain('Look first at those that are not, or not surely, as before the change.')
  })

  test('what was asked for stands next to its file with what the fix says, and the rest at the top', () => {
    const doc = { ...since([changed]), earlier: { round: 1, comments: [said('C1', cart, '5', 'say why'), said('C2', cart, null, evil, null), said('C3', '', null, 'one language'), said('C4', 'shop-api/lost.cs', null, 'lost')] } }
    const p = text(panel(doc, '1. shop-api'))
    expect(p).toContain('Asked for in round 1')
    expect(p).toContain('C1, line 5: say why The fix says done: done so')
    expect(p).toContain(`C2, the whole file: ${evil} The fix has not answered it yet.`)
    const words = text(page(doc))
    const top = words.slice(0, words.indexOf('1. shop-api'))
    expect(top).toContain('one language')
    // a file that is listed nowhere keeps its comment
    expect(top).toContain('lost')
    expect(top).not.toContain('say why')
  })

  test('why nothing is compared stands at the top', () => {
    expect(text(page(since([], ['the diff of round 1 is not the one you answered'])))).toContain('No comparison with round 1: the diff of round 1 is not the one you answered')
  })
})

describe('a review is answered next to its changes', () => {
  test('files by repo with their state, what was asked before, and what is not in the package', () => {
    const page = text(html(<ReviewView {...reviewProps} />))
    expect(page).toContain('Review, round 2')
    expect(page.indexOf('shop-api (2)')).toBeLessThan(page.indexOf('1. shop-api/src/Cart.cs'))
    expect(page).toMatch(/1\. shop-api\/src\/Cart\.cs Changed since/)
    expect(page).toContain('it changed since round 1')
    expect(page).toMatch(/2\. shop-api\/src\/Kept\.cs Approved in round 1/)
    expect(page).toContain('Workspace folder (1)')
    expect(page).toContain('Asked for in round 1')
    expect(page).toContain('C1, line 3: an empty cart throws The fix says done: Cart.cs:3')
    expect(page).toContain('1 file is not in the package')
    expect(page).toContain('2 files have no answer: 1, 3')
  })

  test('nothing is signed before the answer is whole, and its text is shown before that', () => {
    const button = (draft: Draft) => /<button[^>]*>Sign…<\/button>/.exec(html(<ReviewView {...reviewProps} draft={draft} />))?.[0] ?? ''
    expect(button(emptyDraft('s1'))).toContain(' disabled=""')
    const draft = setComment({ ...emptyDraft('s1'), rest: true }, { id: 'x', kind: 'change', path: 'shop-api/src/Cart.cs', lines: '12-18', text: evil })
    expect(button(draft)).not.toContain(' disabled=""')
    const page = html(<ReviewView {...reviewProps} draft={draft} />)
    expect(page).not.toContain('<img')
    expect(text(page)).toContain(`review change 1:12-18 ${evil} rest ok`)
    expect(text(page)).toMatch(/1 file with changes.*1 only by “rest ok”.*1 approved before/)
  })

  test('a verdict file that does not agree with its record is told without a word of who did it, with the way to put the answer back', () => {
    const page = (o: Partial<ReviewDoc>) => html(<ReviewView {...reviewProps} doc={{ ...review, ...o }} />)
    const differs = { verdict_from: 'not_as_recorded', verdict_problem: 'only in the file: file 1' }
    expect(text(page(differs))).toMatch(/do not agree, so the verdict does not count.*a write that failed or an edit.*must be given again: only in the file: file 1/)
    const back = page({ ...differs, verdict_back: 'reins review answer 20261222-x --from-record' })
    expect(back).toContain('Copy command: reins review answer 20261222-x --from-record')
    expect(text(back)).not.toContain('must be given again')
  })

  test('in the pane of the app it says why the window opens elsewhere, and never offers it there', () => {
    const page = (more: object) => html(<ReviewView {...reviewProps} {...more} />)
    const why = 'It opens in your own browser: Claude can change what this pane shows, and your passkey is probably not found here.'
    const opened = { port: 23456, expires: '2026-12-22T14:10:00Z' }
    expect(text(page({}))).not.toContain(why)
    expect(text(page({ pane: true }))).toContain(why)
    const there = page({ pane: true, opened: { ...opened, in_browser: true } })
    expect(text(there)).toContain('The window is open in your browser')
    expect(there).not.toContain('23456')
    const failed = page({ pane: true, opened: { ...opened, in_browser: false } })
    expect(text(failed)).toMatch(/Your browser did not open.*http:\/\/localhost:23456\/#\/sign/)
    expect(failed).not.toContain('href="http://localhost:23456')
  })

  test('without a passkey there is the command, and no button that signs', () => {
    const markup = html(<ReviewView {...reviewProps} commands draft={{ ...emptyDraft('s1'), rest: true }} />)
    expect(markup).not.toContain('Sign…')
    expect(markup).toContain('Copy command: reins review answer 20261222-x --round 2 - --sign')
    expect(html(<ReviewView {...reviewProps} commands session="a; b" draft={{ ...emptyDraft('s1'), rest: true }} />)).not.toContain('reins review answer a; b')
  })

  test('a round that takes no answer says why and offers none', () => {
    const page = html(<ReviewView {...reviewProps} doc={{ ...review, open: false, closed: 'round 2 is answered already: approved', verdict: 'approved' }} />)
    expect(text(page)).toContain('answered already')
    expect(page).not.toContain('Sign…')
    expect(page).not.toContain('Comment on the whole file')
  })

  test('a draft that was not sent before another round came is still there to read', () => {
    const draft = setComment(emptyDraft('s1'), { id: 'x', kind: 'change', path: 'shop-api/src/Cart.cs', lines: '12', text: 'throws' })
    const closed = { ...review, open: false, closed: 'round 3 is open now' }
    expect(text(html(<ReviewView {...reviewProps} doc={closed} draft={draft} />))).toMatch(/Your draft, not sent.*change shop-api\/src\/Cart\.cs:12 throws/)
    // another answer was given meanwhile
    expect(text(html(<ReviewView {...reviewProps} doc={{ ...closed, verdict: 'approved' }} draft={draft} />))).toMatch(/Your draft, not sent.*throws/)
    expect(html(<ReviewView {...reviewProps} doc={closed} draft={draft} />)).toContain('Copy draft: change shop-api/src/Cart.cs:12 throws')
    const own = { ...closed, verdict: 'changes_requested', parts: review.parts.slice(0, 2).map((p) => (p.number === 1 ? { ...p, state: 'changes', approved_in: null } : p)), comments: [{ id: 'C1', kind: 'change', path: 'shop-api/src/Cart.cs', repo: 'shop-api', lines: '12', text: 'throws', reply: null }] }
    expect(text(html(<ReviewView {...reviewProps} doc={own} draft={draft} />))).not.toContain('Your draft, not sent')
  })

  test('dropped approvals and an open window are told', () => {
    expect(text(html(<ReviewView {...reviewProps} dropped />))).toContain('approvals in your draft were taken out')
    const page = html(<ReviewView {...reviewProps} opened={{ port: 23456, expires: '2026-12-22T14:10:00Z' }} />)
    expect(page).toContain('href="http://localhost:23456/#/sign"')
    expect(text(html(<ReviewView {...reviewProps} problem="the files changed" />))).toContain('the files changed')
  })
})

describe('a comment on the whole change', () => {
  const all = { id: 'g', kind: 'change' as const, path: '', lines: '', text: evil }

  test('it is offered above the files, and what is written stands there', () => {
    const page = html(<ReviewView {...reviewProps} />)
    expect(page.indexOf('Comment on the whole change</button>')).toBeGreaterThan(0)
    expect(page.indexOf('Comment on the whole change</button>')).toBeLessThan(page.indexOf('Comment on the whole file</button>'))
    const written = html(<ReviewView {...reviewProps} draft={setComment({ ...emptyDraft('s1'), rest: true }, all)} />)
    expect(written).not.toContain('<img')
    expect(text(written)).toContain(`Change: ${evil} Edit Delete`)
    expect(text(written).split(`Change: ${evil}`).length).toBe(2)
    expect(text(written)).toContain(`review change all ${evil} rest ok`)
    expect(text(written)).toContain('The answer asks for changes, whatever the files say')
  })

  test('a round that takes no answer offers none', () => {
    expect(html(<ReviewView {...reviewProps} doc={{ ...review, open: false, closed: 'x' }} />)).not.toContain('Comment on the whole change')
  })

  test('its form says what it is about and has no lines', () => {
    const form = html(<CommentForm comment={{ ...all, text: '' }} line={null} removed={false} onChange={nothing} onDone={nothing} />)
    expect(form).toContain('aria-label="Comment on the whole change"')
    expect(form).toMatch(/<strong[^>]*>The whole change<\/strong>/)
    expect(text(form)).toContain('Change Remark')
    expect(form).not.toContain('Lines')
  })

  test('the next round shows it with what became of it', () => {
    const earlier = { round: 1, comments: [{ id: 'C1', kind: 'change', path: '', repo: null, lines: null, text: 'one language', reply: { done: false, missing: [] as string[], text: 'the texts are a contract' } }] }
    const show = (reply = earlier.comments[0]!.reply) => html(<ReviewView {...reviewProps} doc={{ ...review, earlier: { ...earlier, comments: [{ ...earlier.comments[0]!, reply }] } }} />)
    expect(text(show())).toContain('C1, change The whole change one language The fix says not done: the texts are a contract')
    // one repo did it and another gave no answer: not done, and in a color of its own
    const partly = show({ done: false, missing: ['shop-api'], text: 'web: done, a.txt:1' })
    expect(text(partly)).toContain('one language Not answered by shop-api ; web: done, a.txt:1')
    expect(partly).toMatch(/<strong class="[^"]*amber[^"]*">Not answered by shop-api</)
    expect(text(partly)).not.toContain('The fix says')
  })

  test('the words above it say that every file still needs an answer', () => {
    expect(text(html(<ReviewView {...reviewProps} />))).toContain('For what concerns the work as a whole. Every file still needs its own answer.')
  })

  test('what is written stands there as the answer will hold it, in one line', () => {
    const page = text(html(<ReviewView {...reviewProps} draft={setComment(emptyDraft('s1'), { ...all, text: 'one\n\n  two\u00a0three ' })} />))
    expect(page).toContain('Change: one two three Edit')
    expect(page).not.toMatch(/U\+000A|U\+00A0/)
  })
})

describe('a change', () => {
  const patch = `diff --git a/x b/x\n@@ -1,2 +1,2 @@ f\n one\n-two\n+${evil}\u202E\n`
  const gone = 'diff --git a/x b/x\ndeleted file mode 100644\n@@ -1 +0,0 @@\n-one\n'
  const change = { number: 1, path: 'x', kind: 'text' as const, why: '', patch }
  const view = (over = {}) => html(<ChangeView change={change} marked={new Set()} onPick={nothing} {...over} />)

  test('it is text, with numbers, words for what color shows, and no hidden sign', () => {
    const page = view()
    expect(page).not.toContain('<img')
    expect(text(page)).toContain(evil)
    expect(text(page)).toContain('U+202E')
    expect(page).toMatch(/sr-only">removed/)
    expect(page).toMatch(/sr-only">added/)
    expect(page).toContain('aria-label="Comment on line 2"')
  })

  test('one stop of the tab key for all lines, and none where nothing is answered', () => {
    expect(view().match(/tabindex="0"/gi)!.length).toBe(1)
    expect(view({ onPick: undefined })).not.toContain('<button')
    expect(text(view({ onPick: undefined }))).not.toContain('Click a line')
  })

  test('how to comment is said above the lines, and every line shows the sign for it, a removed one too', () => {
    const page = view()
    expect(page.indexOf('Click a line to comment on it. Shift and click for a range.')).toBeGreaterThan(-1)
    expect(page.indexOf('Click a line to comment on it.')).toBeLessThan(page.indexOf('<table'))
    expect(page.match(/data-plus/g)).toHaveLength(3)
    expect(view({ onPick: undefined })).not.toContain('data-plus')
  })

  test('what belongs to a line stands below it', () => {
    const page = text(view({ below: new Map([[1, 'my words']]) }))
    expect(page.indexOf('one')).toBeLessThan(page.indexOf('my words'))
    expect(page.indexOf('my words')).toBeLessThan(page.indexOf('two'))
  })

  test('a deleted file has no line, and the page says what a comment is for', () => {
    const page = text(view({ change: { ...change, patch: gone } }))
    expect(page).toContain('The file was deleted.')
    expect(page).toContain('A comment is for the whole file: click a line to write one.')
    expect(page).not.toContain('Shift and click')
  })

  test('what is not text says so', () => {
    expect(text(view({ change: { number: 1, path: 'x', kind: 'binary', why: 'it is no text', patch: null } }))).toContain('it is no text')
  })
})

describe('a comment on a line', () => {
  const c = { id: 'a', kind: 'change' as const, path: 'x.js', lines: '5', text: `must multiply ${evil}` }

  test('the form says what it is about, and hides no sign of the line', () => {
    const page = html(<CommentForm comment={c} line={'  sum += price,\u3164 + count'} removed={false} onChange={nothing} onDone={nothing} />)
    expect(text(page)).toMatch(/Line 5 sum \+= price, U\+3164 \+ count/)
    expect(page).toContain('aria-label="Comment on x.js, line 5"')
    expect(text(html(<CommentForm comment={{ ...c, lines: '6' }} line="}" removed onChange={nothing} onDone={nothing} />))).toContain('Line 6, next to the removed line')
    expect(text(html(<CommentForm comment={{ ...c, lines: '' }} line={null} removed={false} onChange={nothing} onDone={nothing} />))).toContain('The whole file')
  })

  test('a written one can be edited and deleted where it stands', () => {
    const page = html(<CommentItem comment={c} onEdit={nothing} onDelete={nothing} />)
    expect(page).not.toContain('<img')
    expect(text(page)).toMatch(/Change, line 5: must multiply .* Edit Delete/)
    // in one line, as the answer will hold it
    expect(text(html(<CommentItem comment={{ ...c, text: 'four\n\tfive ' }} onEdit={nothing} onDelete={nothing} />))).toContain('Change, line 5: four five Edit')
  })

  test('to show the change is the first thing to do, and the comment on the whole file is the second choice', () => {
    const page = html(<ReviewView {...reviewProps} />)
    expect(page).not.toContain('Comment on this file')
    expect(page).toContain('aria-label="Comment on the whole file: shop-api/src/Cart.cs"')
    expect(/<button[^>]*aria-label="Show the change: shop-api\/src\/Cart\.cs"[^>]*>/.exec(page)![0]).toContain('bg-indigo-600')
    expect(/<button[^>]*aria-label="Comment on the whole file: shop-api\/src\/Cart\.cs"[^>]*>/.exec(page)![0]).not.toMatch(/ring-1|bg-indigo/)
  })

  test('for a file that waits for no answer it is a quiet button', () => {
    const shows = (page: string, path: string) => new RegExp(`<button[^>]*aria-label="Show the change: ${path}"[^>]*>`).exec(page)![0]
    const kept = review.parts.find((p) => p.state === 'approved')!.path
    const page = html(<ReviewView {...reviewProps} />)
    expect(shows(page, kept)).not.toContain('bg-indigo-600')
    expect(shows(page, kept)).toContain('ring-1')
    expect(shows(html(<ReviewView {...reviewProps} doc={{ ...review, open: false, closed: 'x' }} />), 'shop-api/src/Cart.cs')).not.toContain('bg-indigo-600')
  })
})

describe('Markdown at a review', () => {
  const at = (path: string, over: Partial<ReviewDoc> = {}) => html(<ReviewView {...reviewProps} doc={{ ...review, ...over, parts: [{ ...review.parts[0]!, path, state: 'open' }] }} />)

  test('has a switch, and the change stays first', () => {
    expect(at('docs/plan.md')).toMatch(/role="group" aria-label="How docs\/plan\.md is shown".*aria-pressed="true"[^>]*>Change<.*aria-pressed="false"[^>]*>Rendered</)
    expect(at('src/plan.ts')).not.toContain('Rendered')
  })

  test('the rendered file of a review says when what changed is not marked in it', () => {
    const page = (got: Parameters<typeof NotMarked>[0]['got']) =>
      text(html(<RenderedChange got={got} of={view('# A plan\n')} path="a.md" marks={null} marked={new Set()} below={new Map()} onPick={undefined} onSee={nothing} />))
    expect(page({ ok: false, why: 'it changed since', status: 409 })).toMatch(/What changed is not marked: it changed since.*A plan/)
    expect(page({ ok: true, value: { number: 1, path: 'a.md', kind: 'text', patch: '@@ -1 +1 @@\n-a\n+# A plan\n', why: '' } })).not.toContain('not marked')
  })

  test('when the change is not there, it says that nothing is marked and why', () => {
    expect(text(html(<NotMarked got={{ ok: false, why: 'it changed since', status: 409 }} />))).toContain('What changed is not marked: it changed since')
    expect(text(html(<NotMarked got={{ ok: true, value: { number: 1, path: 'a.md', kind: 'too_large', patch: null, why: 'its change has 900 KB' } }} />))).toContain('What changed is not marked: its change has 900 KB')
    for (const got of [null, { ok: true as const, value: { number: 1, path: 'a.md', kind: 'text' as const, patch: '@@ -1 +1 @@\n-a\n+b\n', why: '' } }]) expect(html(<NotMarked got={got} />)).toBe('')
  })
})

describe('a gate is answered next to its files', () => {
  const doc: GateDoc = { gate: 'review-plan', question: `Is it right? ${evil}`, options: ['approve', 'reject'], answered: null, seen: 's', files: [{ number: 1, path: 'docs/plan.md' }], not_listed: [], not_read: [] }
  const props = { doc, choice: null, commands: false, opened: null, problem: null, busy: false, pane: false, session: '20261222-x', folder: '/ws', load: () => new Promise<never>(() => {}), onChoice: nothing, onSign: nothing }

  test('the question, the files and the options, and nothing is chosen for the human', () => {
    const page = html(<GateView {...props} />)
    expect(page).not.toContain('<img')
    expect(text(page)).toContain('1. docs/plan.md')
    expect(page.match(/type="radio"/g)).toHaveLength(2)
    expect(page).not.toContain('checked=""')
    expect(/<button[^>]*>Sign…<\/button>/.exec(page)![0]).toContain(' disabled=""')
    expect(/<button[^>]*>Sign…<\/button>/.exec(html(<GateView {...props} choice="reject" />))![0]).not.toContain(' disabled=""')
  })

  test('it names the files that were handed over and that it does not list', () => {
    const page = html(<GateView {...props} doc={{ ...doc, not_listed: [{ step: 'plan', path: 'docs/data.md' }, { step: 'checklist', path: `docs/${evil}\u200b.md` }] }} />)
    expect(text(page)).toContain('The steps before this gate handed over 2 files that are not in this list. Your signature does not name them. docs/data.md from plan docs/<img src=x onerror=alert(1)> U+200B .md from checklist')
    expect(page).not.toContain('<img')
    expect(text(html(<GateView {...props} doc={{ ...doc, files: [], not_listed: [{ step: 'plan', path: 'docs/data.md' }] }} />))).toMatch(/names no files.*handed over 1 file that is not in this list. Your signature does not name it. docs\/data.md/)
    expect(text(html(<GateView {...props} />))).not.toContain('handed over')
  })

  test('it draws no more than 50 of them and says how many there are', () => {
    const page = (n: number) => text(html(<GateView {...props} doc={{ ...doc, not_listed: Array.from({ length: n }, (_, i) => ({ step: 'plan', path: `docs/${i}.md` })) }} />))
    expect(page(50)).toContain('docs/49.md')
    expect(page(50)).not.toContain('more')
    expect(page(3000)).toMatch(/handed over 3000 files.*docs\/49\.md from plan and 2950 more/)
    expect(page(3000)).not.toContain('docs/50.md')
  })

  test('it says when the record of a step could not be read', () => {
    const page = (not_read: string[]) => text(html(<GateView {...props} doc={{ ...doc, not_read }} />))
    expect(page(['plan'])).toContain('The record of the step plan could not be read. Files it handed over may be missing here.')
    expect(page(['plan', 'a\u200bb'])).toContain('The records of the steps plan, a U+200B b could not be read. Files they handed over may be missing here.')
    expect(page([])).not.toContain('could not be read')
  })

  test('a file of a gate hides no sign either', () => {
    expect(text(html(<FileText content={'const { timeout,\u3164} = req\u2800'} label="x" />))).toContain('timeout, U+3164 } = req U+2800')
  })

  test('Markdown is shown rendered first, and its text is one button away', () => {
    const md = (path: string, content = '# A plan\n', first?: boolean) => html(<GateText path={path} content={content} {...(first !== undefined && { first })} />)
    expect(md('docs/plan.md')).toMatch(/aria-pressed="false"[^>]*>Text<.*aria-pressed="true"[^>]*>Rendered<.*role="heading"/)
    expect(text(md('docs/plan.md'))).toContain('You approve the file, not this view of it.')
    expect(md('docs/plan.md', undefined, false)).toMatch(/aria-pressed="true"[^>]*>Text<.*aria-pressed="false"[^>]*>Rendered</)
    expect(text(md('docs/plan.md', undefined, false))).toContain('# A plan')
    expect(text(md('docs/plan.md', undefined, false))).not.toContain('not this view of it')
    // no Markdown, no switch
    expect(md('src/plan.ts')).not.toContain('Rendered')
    expect(text(md('src/plan.ts'))).toContain('# A plan')
  })

  test('where it cannot be rendered, the reason and the text stand there', () => {
    expect(text(html(<GateText path="a.md" content={'a\rb\n# c\n'} />))).toMatch(/It cannot be shown rendered: .*U\+000D.*a U\+000D b .*# c/)
    // one that would keep the browser busy for a minute; its text is there
    expect(text(html(<GateText path="a.md" content={`# T\n\n${'a_*b'.repeat(25_000)}\n`} />))).toMatch(/It cannot be shown rendered: it has more emphasis.*# T .*a_\*ba_\*b/)
  })

  test('without a passkey there is the command of the choice', () => {
    expect(html(<GateView {...props} commands choice="approve" />)).toContain('Copy command: reins step done 20261222-x review-plan --verdict approve --sign')
    expect(text(html(<GateView {...props} commands />))).toContain('Choose an answer')
  })

  test('an answered gate and one without files say so', () => {
    expect(text(html(<GateView {...props} doc={{ ...doc, answered: 'approve', files: [] }} />))).toMatch(/names no files.*answered already: approve/)
  })
})

describe('marked files', () => {
  const drop = {
    number: 3, path: 'db/drop.sql', repo: null, state: 'open', approved_in: null, note: null,
    marks: [{ kind: 'destructive', text: "destructive: the table 'orders' and its rows (line 1)", by: 'reins' }, { kind: 'money', text: `money: says the agent of card T1: ${evil}`, by: 'agent' }],
    loss: [{ name: 'what is lost', text: "the table 'orders' and its rows" }, { name: 'the way back', text: 'no way back found' }, { name: 'a copy', text: 'not known' }],
  }
  const doc: ReviewDoc = { ...review, parts: [drop, ...review.parts], marks: { looked: true, notes: ['your rule 3 took away 1 mark(s)'] } }

  test('come first with their reason, and a destructive one says what is lost above its change', () => {
    const page = html(<ReviewView {...reviewProps} doc={doc} />)
    const words = text(page)
    expect(words).toMatch(/Marked files \(1\).*db\/drop\.sql.*shop-api \(2\)/)
    expect(words).toContain("What is lost: the table 'orders' and its rows The way back: no way back found A copy: not known")
    // beside the badge only where it is: what is lost stands right above
    expect(words).toMatch(/Destructive Line 1 (?!.*the table 'orders')/)
    const more = (text: string, loss = drop.loss) => { const w = html(<ReviewView {...reviewProps} doc={{ ...doc, parts: [{ ...drop, loss, marks: [{ kind: 'destructive', text, by: 'reins' }] }] }} />); return /<ul aria-label="Why .*?<\/ul>/s.exec(w)![0] }
    expect(text(more("destructive: the table 'orders' and its rows (line 1, 3 places)"))).toMatch(/Destructive Line 1, 3 places $/)
    expect(text(more("destructive: the table 'orders' and its rows"))).toMatch(/Destructive $/)
    // another reason than the loss stays
    expect(text(more('destructive: your rule 2: never without me (your rule 2)'))).toContain('never without me')
    expect(words).toContain('Money says the agent of card T1')
    expect(words).toContain('Not marked: no rule found anything. That does not say it is safe.')
    expect(words).toContain('your rule 3 took away 1 mark(s)')
    expect(page).not.toContain('<img')
    // each has its own button, and there is none for all of them
    expect(page.match(/aria-label="OK: db\/drop\.sql"/g)).toHaveLength(1)
    expect(words).not.toMatch(/all marked/i)
  })

  test('stop “the rest is ok”, and the count of their own approvals stands before the signature', () => {
    const rest = { ...emptyDraft('s1'), rest: true }
    const without = html(<ReviewView {...reviewProps} doc={doc} draft={rest} />)
    expect(text(without)).toContain('1 marked file needs an answer of its own, “The rest is ok” does not cover it: 3')
    expect(without).toMatch(/<button[^>]*disabled=""[^>]*>Sign…/)
    const own = html(<ReviewView {...reviewProps} doc={doc} draft={{ ...rest, ok: ['db/drop.sql'] }} />)
    expect(text(own)).toContain('1 marked file, by its own ok, 2 only by “rest ok”, 1 approved before')
    expect(own).not.toMatch(/<button[^>]*disabled=""[^>]*>Sign…/)
  })

  test('a round nobody looked at says so and promises nothing', () => {
    const words = text(html(<ReviewView {...reviewProps} doc={{ ...review, marks: { looked: false, notes: ['no marks: an older reins opened this round'] } }} />))
    expect(words).toContain('no marks: an older reins opened this round')
    expect(words).not.toContain('Not marked:')
    expect(words).not.toContain('Marked files')
  })
})

describe('files that are not read', () => {
  const doc: ReviewDoc = {
    ...review, verdict: 'unread', comments: [{ id: 'R1', kind: 'remark', path: '', repo: null, lines: null, text: `first ${evil}`, reply: null }],
    parts: [{ ...review.parts[0]!, state: 'unread', approved_in: null, note: null }, { ...review.parts[1]!, approved_in: 2 }, { ...review.parts[2]!, note: 'you have not read this file; you said so in round 1' }],
  }

  test('can be said for one and for the rest, with what it means', () => {
    const page = html(<ReviewView {...reviewProps} />)
    expect(page).toMatch(/<button[^>]*aria-pressed="false"[^>]*aria-label="Unread: shop-api\/src\/Cart\.cs"/)
    expect(text(page)).toContain('The rest is unread To stop here. No agent changes anything for it, the gate stays closed')
    const said = html(<ReviewView {...reviewProps} draft={{ ...emptyDraft('s1'), restUnread: true }} />)
    expect(text(said)).toContain('1 approved before and not changed since, 2 unread.')
    expect(text(said)).toContain('Unread, in your draft')
    expect(text(said)).toContain('review rest unread')
    expect(said).not.toMatch(/<button[^>]*disabled=""[^>]*>Sign…/)
  })

  test('leave the round open, and what was written stays in sight', () => {
    const page = html(<ReviewView {...reviewProps} doc={doc} />)
    const words = text(page)
    expect(words).toContain('Files unread You said that you have not read 1 file. You go on here, in this same round.')
    expect(words).toContain('Unread')
    expect(words).toContain('Approved in round 2')
    expect(words).toContain('What you wrote in this round')
    expect(words).toContain(`first ${evil}`)
    expect(words).toContain('you have not read this file; you said so in round 1')
    expect(words).not.toContain('It takes no answer')
    expect(words).toContain('2 files have no answer: 1, 3')
    expect(page).not.toContain('<img')
  })
})

describe('the window that signs', () => {
  const w: SigningWindow = {
    state: 'waiting', problem: '', lines: [], chat: null, text: `reins answer 1\nremark ${evil}`, known: ['AQ'], expires: '2026-12-22T14:09:00Z',
    kind: 'review', question: 'review round 2', workspace: 'shop', session: 's1', round: 2, verdict: 'changes_requested',
    files: { changes: 1, marked: 2, ok: 2, rest: 3, kept: 4, unread: 5 }, comments: [{ id: 'C1', kind: 'change', place: 'a.cs:3', text: evil }],
  }
  const view = (over: Partial<SigningWindow> = {}, more = {}) => html(<SignView desk={{ state: 'open', window: { ...w, ...over } }} why={null} busy={false} onSign={nothing} onClose={nothing} {...more} />)

  test('what no diff shows stands in the window too', () => {
    expect(text(view({ notes: ['not in this round, and not as before the change: .env'] }))).toContain('not in this round, and not as before the change: .env')
    expect(text(view())).not.toContain('What you should know')
  })

  test('a window asked for in the app says so above the answer, as long as it can be closed', () => {
    const words = 'Asked for from the Claude app. If it was not you, close it: nothing is stored.'
    const t = text(view({ from_app: true }))
    expect(t).toContain(words)
    expect(t.indexOf(words)).toBeLessThan(t.indexOf('What you sign'))
    expect(text(view())).not.toContain('Claude app')
    for (const state of ['storing', 'done', 'refused', 'closed'] as const) expect(text(view({ from_app: true, state }))).not.toContain('Claude app')
  })

  test('one that was closed without an answer just before is named above the answer', () => {
    const before = 'A window for shop / s1 (changes requested) was closed 5 seconds ago without an answer'
    const t = text(view({ from_app: true, closed_before: [before] }))
    expect(t).toContain(before)
    expect(t.indexOf(before)).toBeLessThan(t.indexOf('What you sign'))
  })

  test('the question, the answer in words, every comment and the text that is signed', () => {
    const page = view()
    expect(page).not.toContain('<img')
    const t = text(page)
    for (const part of ['review round 2', 'shop', 's1', 'Changes asked', '1 file with changes', '2 approved one by one', '3 only by “rest ok”', '4 approved before', '5 unread', 'C1, change a.cs:3', `reins answer 1 remark ${evil}`]) expect(t).toContain(part)
    expect(page.match(/<h1/g)).toHaveLength(1)
    // one button that signs
    expect(page.match(/>Sign with your passkey</g)).toHaveLength(1)
  })

  test('a gate shows the word', () => {
    expect(text(view({ kind: 'gate', gate: 'review-plan', verdict: 'reject', files: undefined, comments: undefined }))).toContain('Gate review-plan Your answer: reject')
  })

  test('an approval that looks hurried is told beside the button, with the ways to do it later, and the button stays', () => {
    const hurried = { why: '812 lines, 15 seconds', places: [{ path: 'db/drop.sql', why: 'destructive: the table orders' }, { path: `a${evil}`, why: '400 lines' }] }
    const from = { hurried, dashboard: 'http://localhost:8765', workspace_id: 'ab 1' }
    const page = view(from)
    expect(page).not.toContain('<img')
    const t = text(page)
    expect(t).toMatch(/This approval looks hurried: 812 lines, 15 seconds\. You can sign it all the same\..*Worth reading:.*Leaving files unread or putting it off is an honest answer too\./)
    // one place on a line, the path before the why
    const items = [...page.matchAll(/<li[^>]*>(.*?)<\/li>/g)].map((m) => text(m[1] ?? '').trim()).filter((l) => /drop\.sql|400 lines/.test(l))
    expect(items).toHaveLength(2)
    expect(items[0]).toMatch(/^db\/drop\.sql ?: destructive: the table orders$/)
    expect(items[1]).toMatch(/^a.* ?: 400 lines$/)
    expect(t.indexOf('looks hurried')).toBeLessThan(t.indexOf('Sign with your passkey'))
    expect(page).toMatch(/<button type="button"(?! disabled)[^>]*>Sign with your passkey</)
    // to what is there already
    expect(page).toContain('href="http://localhost:8765/#/w/ab%201/session/s1/review/2"')
    expect(page).toContain('href="http://localhost:8765/#/"')
    // a gate has no files to leave unread
    const gate = view({ ...from, kind: 'gate', gate: 'review-plan', verdict: 'approve', round: undefined, files: undefined, comments: undefined })
    expect(gate).not.toContain('/review/')
    expect(gate).toContain('href="http://localhost:8765/#/"')
    // without it, and after the answer, there is nothing of it
    expect(text(view())).not.toContain('hurried')
    expect(text(view({ ...from, state: 'done' }))).not.toContain('hurried')
    // no address: no link
    expect(view({ hurried })).not.toContain('<a ')
    expect(text(view({ hurried }))).toContain('looks hurried')
  })

  test('after it: what was recorded and the words for the chat', () => {
    const page = view({ state: 'done', lines: ['approve is recorded'], chat: 'Go on with: reins step next s1' })
    expect(page).not.toContain('Sign with your passkey')
    expect(text(page)).toMatch(/approve is recorded.*Send this in the chat.*Go on with: reins step next s1/)
    expect(text(view({ state: 'done', lines: ['ok'], chat: null }))).toContain('Nothing has to be sent')
  })

  test('a refusal has the reason and the way back', () => {
    expect(text(view({ state: 'refused', lines: ['the files changed'] }))).toMatch(/Nothing was stored.*the files changed.*dashboard.*draft is kept/)
    expect(text(view({ state: 'closed' }))).toContain('closed without an answer')
    expect(text(view({ problem: 'another command holds the session.' }))).toContain('another command holds the session.')
    expect(text(view({}, { why: 'The browser says no' }))).toContain('The browser says no')
    const lost = (state: 'none' | 'lost') => text(html(<SignView desk={{ state }} why={null} busy={false} onSign={nothing} onClose={nothing} />))
    expect(lost('none')).toContain('takes no signature')
    expect(lost('lost')).toContain('is gone')
  })
})

describe('the queue leads to the answer', () => {
  const shop = workspaceNamed('Shop')
  const gate = hub.attention.find((a) => a.kind === 'gate' && a.answer_recorded === null)!
  const help = (over = {}, live = true, workspace = shop) => html(<GateHelp workspace={workspace} session={gate.session} answered={null} item={{ ...gate, ...over }} />, live)
  const withReview = { ...shop, sessions: shop.sessions.map((s) => (s.session === gate.session ? { ...s, review: { ...shop.sessions.find((x) => x.review)!.review!, round: 3, verdict: null } } : s)) }

  test('a gate and a review open their page, with the words of the chat beside it', () => {
    expect(help()).toContain(`href="#/w/${shop.id}/session/${gate.session}/gate/review-tasks"`)
    expect(text(help())).toContain('Answer in the host chat')
    expect(help({ how: `in the chat of the session: ask for reins review parts ${gate.session}, then answer` }, true, withReview)).toContain(`href="#/w/${shop.id}/session/${gate.session}/review/3"`)
  })

  test('the page comes first, and a command only as the other way', () => {
    const how = `in a terminal: reins review parts ${gate.session}, then reins review answer ${gate.session} --round 3 --sign`
    expect(text(help({ how }, true, withReview))).toMatch(/^ ?Read and answer here Or in a terminal: reins review parts/)
    // in a page saved as a file there is no other way
    expect(text(help({ how }, false, withReview))).toMatch(/^ ?In a terminal: reins review parts/)
  })

  test('no page for a round that is not open, and none in a snapshot', () => {
    expect(help({ how: `let the agent run reins review open ${gate.session}` })).not.toContain('Read and answer')
    expect(help({}, false)).not.toContain('Read and answer')
  })
})
