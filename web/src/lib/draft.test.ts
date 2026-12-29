import { beforeEach, describe, expect, test, vi } from 'vitest'
import type { ReviewPart } from '../api/types'
import {
  answerText, changeDraft, draftName, draftText, drafted, emptyDraft, faults, isKept, isStored, linesOf, newer, olderDrafts, onDrafts, rawDraft, readDraft, removeComment, setComment, settleDraft, stateIn,
  toggleOk, toggleRest, toggleUnread,
} from './draft'
import type { ReviewDoc } from './answer'
import type { Draft } from './draft'

const part = (number: number, path: string, over: Partial<ReviewPart> = {}): ReviewPart => ({ number, path, repo: null, state: 'open', approved_in: null, note: null, marks: [], loss: [], ...over })
const parts = [part(1, 'src/a.txt'), part(2, 'src/two words.txt'), part(3, 'src/"q".txt'), part(4, 'src/kept.txt', { state: 'approved', approved_in: 1 })]
const start = emptyDraft('s1')

describe('a draft becomes the answer of a terminal', () => {
  const draft = [
    (d: Draft) => setComment(d, { id: 'x', kind: 'change', path: 'src/two words.txt', lines: '12-18', text: ' an empty\ncart  throws ' }),
    (d: Draft) => setComment(d, { id: 'y', kind: 'remark', path: 'src/a.txt', lines: '', text: 'fine' }),
    (d: Draft) => toggleOk(d, 'src/a.txt'),
  ].reduce((d, f) => f(d), start)

  test('files by their number, a comment on one line, the rest last', () => {
    expect(answerText(parts, { ...draft, rest: true })).toBe('review\nok 1\nchange 2:12-18 an empty cart throws\nremark 1 fine\nrest ok')
    expect(answerText(parts, start)).toBe('review')
  })

  test('a file without an answer is named, and so is what the tool would refuse', () => {
    expect(faults(parts, start)).toEqual(['3 files have no answer: 1, 2, 3'])
    expect(faults(parts, draft)).toEqual(['1 file has no answer: 3'])
    expect(faults(parts, { ...draft, rest: true })).toEqual([])
    const change = (n: number) => ({ id: `c${n}`, kind: 'change' as const, path: 'src/a.txt', lines: '', text: 'x' })
    expect(faults(parts, { ...start, rest: true, comments: Array.from({ length: 21 }, (_, n) => change(n)) })).toEqual(['21 changes in the workspace itself; 20 are the limit for one round'])
    expect(faults(parts, { ...start, rest: true, comments: [{ ...change(1), text: 'x'.repeat(1001) }] })).toEqual(['A comment on src/a.txt has 1001 characters; 1000 are the limit'])
    expect(faults(parts, { ...start, rest: true, comments: [{ ...change(1), path: 'gone.txt' }] })).toEqual(['There is a comment on gone.txt, which is not in this review any more; delete it'])
    expect(faults(parts, { ...start, rest: true, comments: Array.from({ length: 19 }, (_, n) => ({ ...change(n), kind: 'remark' as const, text: 'x'.repeat(990) })).concat([{ ...change(20), kind: 'remark', text: 'x'.repeat(1000) }, { ...change(21), kind: 'remark', text: 'x'.repeat(990) }]) })[0]).toContain('20000 are the limit')
    // all was approved before: there is still an answer to give
    expect(faults([parts[3]!], start)).toEqual(['Nothing is said yet: approve a file, or approve the rest'])
  })

  test('a file is ok or it has a change, never both', () => {
    const changed = setComment(toggleOk(start, 'src/a.txt'), { id: 'z', kind: 'change', path: 'src/a.txt', lines: '', text: 'no' })
    expect(changed.ok).toEqual([])
    expect(toggleOk(changed, 'src/a.txt').ok).toEqual([])
    expect(toggleOk(removeComment(changed, 'z'), 'src/a.txt').ok).toEqual(['src/a.txt'])
    expect(toggleOk(toggleOk(start, 'src/a.txt'), 'src/a.txt').ok).toEqual([])
    // a remark goes with an ok
    expect(draft.ok).toEqual(['src/a.txt'])
  })

  test('the state of a file in the draft', () => {
    expect(parts.map((p) => stateIn(draft, p))).toEqual(['ok', 'change', 'open', 'kept'])
    expect(parts.map((p) => stateIn({ ...draft, rest: true }, p))).toEqual(['ok', 'change', 'rest', 'kept'])
  })

  test('a comment is changed in its place', () => {
    const edited = setComment(draft, { id: 'x', kind: 'remark', path: 'src/two words.txt', lines: '3', text: 'hm' })
    expect(edited.comments.map((c) => `${c.id} ${c.kind} ${c.lines}`)).toEqual(['x remark 3', 'y remark '])
  })

  test('lines are one number or a range', () => {
    expect(['', ' 7 ', '3-9', '4 - 4', '9-3', '0', 'x', '3-', '12345678901'].map(linesOf)).toEqual(['', '7', '3-9', '4', null, null, null, null, null])
  })
})

describe('a comment on the whole change', () => {
  const all = { id: 'g', kind: 'change' as const, path: '', lines: '', text: 'one language\nin every message' }

  test('it is written with the word all, also next to a file with that name', () => {
    const d = setComment({ ...start, rest: true }, all)
    expect(answerText(parts, d)).toBe('review\nchange all one language in every message\nrest ok')
    expect(faults(parts, d)).toEqual([])
    const named = setComment(d, { ...all, id: 'f', kind: 'remark', path: 'all', text: 'odd name' })
    expect(answerText([...parts, part(5, 'all')], named)).toBe('review\nchange all one language in every message\nremark 5 odd name\nrest ok')
    expect(draftText(d)).toBe('change all one language in every message\nrest ok')
  })

  test('it answers for no file and changes the state of none', () => {
    const d = setComment(toggleOk(start, 'src/a.txt'), all)
    expect(parts.map((p) => stateIn(d, p))).toEqual(['ok', 'open', 'open', 'kept'])
    expect(faults(parts, d)).toEqual(['2 files have no answer: 2, 3'])
  })

  test('when no file is open a remark alone is no answer, and a change is one', () => {
    const kept = [parts[3]!]
    expect(faults(kept, setComment(start, { ...all, kind: 'remark' }))).toEqual(['A remark approves nothing: to approve the round, choose “The rest is ok”'])
    expect(faults(kept, setComment(start, all))).toEqual([])
    expect(faults(kept, { ...setComment(start, { ...all, kind: 'remark' }), rest: true })).toEqual([])
  })

  test('every repo with a file answers it, so it counts at each', () => {
    const own = Array.from({ length: 20 }, (_, n) => ({ ...all, id: `c${n}`, path: 'src/a.txt' }))
    expect(faults(parts, { ...start, rest: true, comments: [...own, all] })).toEqual(['21 changes in the workspace itself, with those for the whole change; 20 are the limit for one round'])
    expect(faults(parts, { ...start, rest: true, comments: [{ ...all, text: 'x'.repeat(1001) }] })).toEqual(['A comment on the whole change has 1001 characters; 1000 are the limit'])
  })
})

describe('a draft in the browser', () => {
  test('comments stay when the files changed, approvals do not', () => {
    const d: Draft = { seen: 's1', ok: ['src/a.txt'], unread: [], rest: true, restUnread: false, comments: [{ id: 'x', kind: 'remark', path: 'src/a.txt', lines: '', text: 'fine' }], at: 5 }
    expect(newer(d, 's1', true)).toEqual({ draft: d, dropped: false })
    expect(newer(d, 's2', true)).toEqual({ draft: { ...d, seen: 's2', ok: [], rest: false }, dropped: true })
    expect(newer({ ...d, ok: [], rest: false }, 's2', true).dropped).toBe(false)
    expect(newer(null, 's2', true)).toEqual({ draft: emptyDraft('s2'), dropped: false })
  })

  test('a round that takes no answer any more changes no draft: its own answer changed what is shown', () => {
    const d: Draft = { ...emptyDraft('s1'), rest: true }
    expect(newer(d, 's2', false)).toEqual({ draft: d, dropped: false })
  })

  test('anything odd in the storage is no draft', () => {
    const d = { seen: 's1', ok: ['a'], unread: [], rest: false, restUnread: false, comments: [{ id: 'x', kind: 'change', path: 'a', lines: '', text: 't' }], at: 1 }
    expect(readDraft(JSON.stringify(d))).toEqual(d)
    for (const odd of [null, 3, {}, { ...d, ok: 'a' }, { ...d, comments: [{ id: 1 }] }, { ...d, comments: [{ ...d.comments[0], kind: 'other' }] }]) expect(readDraft(JSON.stringify(odd))).toBeNull()
    expect(readDraft('{')).toBeNull()
    expect(readDraft(null)).toBeNull()
  })

  test('an empty draft is not worth keeping', () => {
    expect(drafted(start)).toBe(false)
    expect(drafted({ ...start, rest: true })).toBe(true)
  })
})

describe('a marked file', () => {
  const access = { kind: 'access', text: 'access: its name says auth', by: 'reins' }
  const parts = [part(3, 'src/auth.cs', { marks: [access] }), part(5, 'src/pay.cs', { marks: [access] }), part(1, 'a')]

  test('is not covered by “the rest is ok”, and what is missing names it', () => {
    const d = { ...emptyDraft('s'), rest: true }
    expect(parts.map((p) => stateIn(d, p))).toEqual(['open', 'open', 'rest'])
    expect(faults(parts, d)).toEqual(['2 marked files need an answer of their own, “The rest is ok” does not cover them: 3, 5'])
    expect(faults(parts, { ...d, ok: ['src/pay.cs'] })).toEqual(['1 marked file needs an answer of its own, “The rest is ok” does not cover it: 3'])
    expect(faults(parts, emptyDraft('s'))).toEqual(['2 marked files need an answer of their own: 3, 5', '1 file has no answer: 1'])
  })

  test('is approved by its own ok, answered by a change, and kept when it was approved before', () => {
    const d = toggleOk({ ...emptyDraft('s'), rest: true }, 'src/auth.cs')
    expect(faults(parts, setComment(d, { id: 'x', kind: 'change', path: 'src/pay.cs', lines: '', text: 'no' }))).toEqual([])
    expect(answerText(parts, toggleOk(d, 'src/pay.cs'))).toBe('review\nok 3 5\nrest ok')
    expect(stateIn(emptyDraft('s'), part(3, 'x', { marks: [access], state: 'approved', approved_in: 1 }))).toBe('kept')
  })
})

describe('a file that is not read', () => {
  const marked = [{ kind: 'money', text: 'money: x', by: 'rule' }]
  const two = [part(1, 'a.txt'), part(2, 'b.sql', { marks: marked }), part(3, 'kept', { state: 'approved', approved_in: 1 }), part(4, 'c', { state: 'unread' })]

  test('is said by its number, and the rest in two words that also cover a marked file', () => {
    const d = toggleUnread(toggleOk(start, 'a.txt'), 'b.sql')
    expect(answerText(two, { ...d, rest: true })).toBe('review\nok 1\nunread 2\nrest ok')
    expect(two.map((p) => stateIn(d, p))).toEqual(['ok', 'unread', 'kept', 'open'])
    const rest = toggleRest(toggleOk(start, 'a.txt'), 'unread')
    expect(answerText(two, rest)).toBe('review\nok 1\nrest unread')
    expect(two.map((p) => stateIn(rest, p))).toEqual(['ok', 'unread', 'kept', 'unread'])
    expect(faults(two, rest)).toEqual([])
    expect(faults(two, toggleRest(start, 'unread'))).toEqual([])
    // one that was unread in the last answer waits again
    expect(faults(two, d)).toEqual(['1 file has no answer: 4'])
    expect(draftText(rest)).toBe('ok a.txt\nrest unread')
  })

  test('is never ok, changed and unread at once, and the rest is one of both', () => {
    const d = toggleUnread(start, 'a.txt')
    expect(toggleOk(d, 'a.txt')).toMatchObject({ ok: ['a.txt'], unread: [] })
    expect(toggleUnread(toggleOk(start, 'a.txt'), 'a.txt')).toMatchObject({ ok: [], unread: ['a.txt'] })
    const comment = { id: 'x', kind: 'change' as const, path: 'a.txt', lines: '', text: 'no' }
    expect(setComment(d, comment).unread).toEqual([])
    expect(toggleUnread(setComment(start, comment), 'a.txt').unread).toEqual([])
    expect(setComment(d, { ...comment, kind: 'remark' }).unread).toEqual(['a.txt'])
    expect(toggleRest(toggleRest(start, 'ok'), 'unread')).toMatchObject({ rest: false, restUnread: true })
    expect(toggleRest(toggleRest(start, 'unread'), 'ok')).toMatchObject({ rest: true, restUnread: false })
    expect(toggleRest(toggleRest(start, 'unread'), 'unread')).toMatchObject({ rest: false, restUnread: false })
  })

  test('stays unread when the files change, and an old draft is still read', () => {
    expect(newer({ ...toggleUnread(start, 'a.txt'), restUnread: true }, 's2', true)).toMatchObject({ dropped: false, draft: { unread: ['a.txt'], restUnread: true } })
    expect(readDraft(JSON.stringify({ seen: 's1', ok: ['a'], rest: true, comments: [], at: 1 }))).toEqual({ seen: 's1', ok: ['a'], unread: [], rest: true, restUnread: false, comments: [], at: 1 })
    expect(readDraft(JSON.stringify({ ...start, unread: [1] }))).toBeNull()
  })

  test('the draft goes when its answer was recorded, also when that one goes on from another', () => {
    const doc = (over: Partial<ReviewDoc> = {}) => ({
      round: 2, verdict: 'unread', by_rest: [], went_on: false, comments: [],
      parts: [part(1, 'a.txt', { state: 'approved', approved_in: 2 }), part(2, 'b.sql', { state: 'unread' })], ...over,
    })
    const first = toggleRest(toggleOk(start, 'a.txt'), 'unread')
    expect(isStored(doc(), first)).toBe(true)
    expect(isStored(doc(), toggleUnread(toggleOk(start, 'a.txt'), 'b.sql'))).toBe(true)
    // the next answer in the making is not the one that is stored
    const next = toggleOk(start, 'b.sql')
    expect(isStored(doc(), next)).toBe(false)
    const done = doc({ verdict: 'approved', went_on: true, parts: [part(1, 'a.txt', { state: 'approved', approved_in: 2 }), part(2, 'b.sql', { state: 'approved', approved_in: 2 })], comments: [{ id: 'R1', kind: 'remark', path: '', repo: null, lines: null, text: 'from the first answer', reply: null }] })
    expect(isStored(done, next)).toBe(true)
    // something in it was not recorded
    expect(isStored(done, setComment(next, { id: 'x', kind: 'remark', path: '', lines: '', text: 'new' }))).toBe(false)
    expect(isStored(done, toggleUnread(start, 'b.sql'))).toBe(false)
  })

  test('with “the rest is unread” it goes only when the answer says that of every other file', () => {
    const at = (state: string, approved_in: number | null) => ({ state, approved_in })
    const doc = (b: Partial<ReviewPart>, by_rest: number[] = [], went_on = true) => ({
      round: 2, verdict: 'unread', by_rest, went_on, comments: [],
      parts: [part(1, 'a.txt', at('approved', 2)), part(2, 'b.txt', b), part(3, 'c.txt', at('unread', null)), part(4, 'old.txt', at('approved', 1))],
    })
    const draft = (kept?: string[]): Draft => ({ ...toggleRest(toggleOk(start, 'a.txt'), 'unread'), ...(kept && { kept }) })
    expect(isStored(doc(at('unread', null)), draft([]))).toBe(true)
    // somebody approved b.txt in this round, and the draft says it is unread
    expect(isStored(doc(at('approved', 2)), draft([]))).toBe(false)
    expect(isStored(doc(at('approved', 2), [2]), draft([]))).toBe(false)
    expect(isStored(doc(at('approved', 2), [2], false), draft([]))).toBe(false)
    // it was approved in the answer before, and the draft was made with that on screen
    expect(isStored(doc(at('approved', 2)), draft(['b.txt']))).toBe(true)
    expect(isStored(doc(at('approved', 2), [2]), draft(['b.txt']))).toBe(true)
    // a draft that does not say what was on screen
    expect(isStored(doc(at('approved', 2)), draft())).toBe(false)
  })
})

describe('one draft for all tabs', () => {
  const name = draftName('w', 's', 2)
  const comment = { id: 'x', kind: 'change' as const, path: 'src/a.txt', lines: '3', text: 'written for an hour' }
  const doc = (over: Partial<ReviewDoc> = {}): ReviewDoc => ({
    round: 2, open: false, closed: 'answered', seen: 's9', changes: 'c1', verdict: 'changes_requested', verdict_from: null, verdict_problem: null, verdict_back: null, verdict_new_round: null, repos: [], notes: [], earlier: null, since: null, by_rest: [2], went_on: false, marks: { looked: true, notes: [] },
    parts: [part(1, 'src/a.txt', { state: 'changes' }), part(2, 'b', { state: 'approved', approved_in: 2 }), part(3, 'c', { state: 'approved', approved_in: 2 }), part(4, 'd', { state: 'approved', approved_in: 1 })],
    comments: [{ id: 'C1', kind: 'change', path: 'src/a.txt', repo: null, lines: '3', text: 'written for an hour', reply: null }], ...over,
  })
  const sent: Draft = { seen: 's1', ok: ['c'], unread: [], rest: true, restUnread: false, comments: [comment], at: Date.now() }
  let full = false
  beforeEach(() => {
    full = false
    const items = Object.defineProperties({} as Record<string, string>, {
      getItem: { value: (k: string) => items[k] ?? null },
      setItem: { value: (k: string, v: string) => { if (full) throw new Error('full'); items[k] = v } },
      removeItem: { value: (k: string) => { delete items[k] } },
    })
    vi.stubGlobal('localStorage', items)
    vi.stubGlobal('window', new EventTarget())
  })

  test('a change is made to what another tab wrote meanwhile', () => {
    changeDraft(name, 's1', true, (d) => setComment(d, comment))
    changeDraft(name, 's1', true, (d) => toggleOk(d, 'b'))
    expect(readDraft(rawDraft(name))).toMatchObject({ ok: ['b'], comments: [comment] })
  })

  test('it knows what was approved on screen when it was changed last', () => {
    changeDraft(name, 's1', true, (d) => toggleOk(d, 'b'), ['a'])
    expect(readDraft(rawDraft(name))).toMatchObject({ ok: ['b'], kept: ['a'] })
    changeDraft(name, 's1', true, (d) => toggleRest(d, 'unread'), ['a', 'c'])
    expect(readDraft(rawDraft(name))).toMatchObject({ ok: ['b'], kept: ['a', 'c'] })
    expect(readDraft(JSON.stringify({ ...sent, kept: [1] }))).toBeNull()
  })

  test('a comment on the whole change stays when another tab writes, and goes when it was recorded', () => {
    const all = { id: 'g', kind: 'change' as const, path: '', lines: '', text: 'one language' }
    changeDraft(name, 's1', true, (d) => setComment(d, all))
    changeDraft(name, 's1', true, (d) => ({ ...d, rest: true }))
    const d = readDraft(rawDraft(name))!
    expect(d).toMatchObject({ rest: true, comments: [all] })
    const stored = doc({ by_rest: [1], parts: [part(1, 'a', { state: 'approved', approved_in: 2 })], comments: [{ id: 'C1', kind: 'change', path: '', repo: null, lines: null, text: 'one language', reply: null }] })
    expect(isStored(stored, d)).toBe(true)
    expect(isStored({ ...stored, comments: [{ ...stored.comments[0]!, path: 'all' }] }, d)).toBe(false)
  })

  test('a page is told of a change here and in another tab', () => {
    let told = 0
    const stop = onDrafts(() => told++)
    changeDraft(name, 's1', true, (d) => toggleOk(d, 'b'))
    expect(told).toBe(1)
    const from = (key: string | null) => window.dispatchEvent(Object.assign(new Event('storage'), { key }))
    from(name)
    from(null)
    from('other')
    expect(told).toBe(3)
    stop()
    from(name)
    expect(told).toBe(3)
  })

  test('only the draft that is the stored answer goes', () => {
    expect(isStored(doc(), sent)).toBe(true)
    const others: Draft[] = [{ ...sent, rest: false }, { ...sent, ok: [] }, { ...sent, ok: ['c', 'b'] }, { ...sent, ok: ['c', 'gone'] }, { ...sent, comments: [] }, { ...sent, comments: [{ ...comment, text: 'other' }] }, { ...sent, comments: [{ ...comment, kind: 'remark' }] }]
    for (const other of others) {
      expect(isStored(doc(), other)).toBe(false)
      localStorage.setItem(name, JSON.stringify(other))
      settleDraft(name, doc())
      expect(readDraft(rawDraft(name))).toEqual(other)
    }
    // no answer, or a verdict for the whole round
    expect(isStored(doc({ verdict: null }), sent)).toBe(false)
    expect(isStored(doc({ comments: [], by_rest: [], parts: [part(1, 'c')] }), { ...sent, comments: [] })).toBe(false)
    // the file was changed after the answer
    expect(isStored(doc({ parts: doc().parts.map((p) => (p.path === 'c' ? { ...p, state: 'changed' } : p)) }), sent)).toBe(true)
    localStorage.setItem(name, JSON.stringify(sent))
    settleDraft(name, doc())
    expect(rawDraft(name)).toBeNull()
  })

  test('a draft of a round before is found, of this session only', () => {
    for (const [w, s, r] of [['w', 's', 1], ['w', 's', 2], ['w', 's', 3], ['w', 'other', 1], ['other', 's', 1]] as const) localStorage.setItem(draftName(w, s, r), JSON.stringify(sent))
    expect(olderDrafts('w', 's', 3)).toBe('2 1')
    expect(olderDrafts('w', 's', 1)).toBe('')
    expect(draftText(sent)).toBe('ok c\nchange src/a.txt:3 written for an hour\nrest ok')
  })

  test('a broken entry and one that is too old go, and neither is an alarm', () => {
    localStorage.setItem('reins-draft:broken', '{')
    localStorage.setItem(draftName('w', 's', 1), JSON.stringify({ ...sent, at: Date.now() - 31 * 86_400_000 }))
    localStorage.setItem(draftName('w', 'other', 1), JSON.stringify(sent))
    localStorage.setItem('other', '{')
    changeDraft(name, 's1', true, (d) => toggleOk(d, 'b'))
    expect(isKept(name)).toBe(true)
    expect(Object.keys(localStorage).sort()).toEqual(['other', draftName('w', 'other', 1), name].sort())
  })

  test('what the browser does not take lives as long as the page, and the page says so', () => {
    full = true
    changeDraft(name, 's1', true, (d) => setComment(d, comment))
    changeDraft(name, 's1', true, (d) => toggleOk(d, 'b'))
    expect(isKept(name)).toBe(false)
    expect(readDraft(rawDraft(name))).toMatchObject({ ok: ['b'], comments: [comment] })
    full = false
    changeDraft(name, 's1', true, (d) => ({ ...d, rest: true }))
    expect(isKept(name)).toBe(true)
    changeDraft(name, 's1', true, () => emptyDraft('s1'))
    expect(rawDraft(name)).toBeNull()
  })
})
