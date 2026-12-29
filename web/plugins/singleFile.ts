import type { Plugin } from 'vite'

// Turns the Vite build into one self-contained index.html (specs/020-project-dashboard/contracts/hub-json.md,
// "Page data"): script and style are inlined, nothing else is written, and the build fails when the page breaks
// a rule the tool relies on.

/** The block `reins` finds and replaces. It must appear exactly once in the built page. */
export const DATA_BLOCK = '<script id="reins-data" type="application/json">null</script>'

// Enforces FR-024 in the browser too: only the page's own server can be reached, and no form can be sent.
export const CSP =
  "default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; img-src data:; connect-src 'self'; base-uri 'none'; form-action 'none'"

/** Makes JS safe inside a script element: no text may close it or open an HTML comment. */
export function escapeScript(code: string): string {
  return code.replace(/<(?=\/script|!--)/gi, () => '\\x3C')
}

/** Makes CSS safe inside a style element. */
export function escapeStyle(css: string): string {
  return css.replace(/<(?=\/style)/gi, () => '\\3C ')
}

/** Replaces the script and stylesheet links of `html` with the content `read` returns for each file. */
export function inlineAssets(html: string, read: (file: string) => string): string {
  const name = (url: string) => url.replace(/^\.?\//, '')
  // Replacer functions, not strings: minified code holds `$&` and `$1`.
  return html
    .replace(/<link\b[^>]*\brel="stylesheet"[^>]*>/g, (tag) => {
      const href = /\bhref="([^"]+)"/.exec(tag)?.[1]
      return href ? `<style>${escapeStyle(read(name(href)))}</style>` : tag
    })
    .replace(/<script\b[^>]*\bsrc="([^"]+)"[^>]*><\/script>/g, (_tag, src: string) => `<script type="module">${escapeScript(read(name(src)))}</script>`)
    .replace(/<meta charset="[^"]*"\s*\/?>/i, (tag) => `${tag}\n    <meta http-equiv="Content-Security-Policy" content="${CSP}" />`)
}

/** The folder of the package that holds a module, or null for our own code. */
const packageOf = (module: string) => /^\0?(.*\/node_modules\/(?:@[^/]+\/)?[^/]+)\//.exec(module)?.[1] ?? null

/** The licences of the packages in the page, as a comment: the page is the copy people get, also when they save it. */
export function licenceNote(texts: Map<string, string>): string {
  const names = new Map<string, string[]>()
  for (const [folder, text] of texts) names.set(text, [...(names.get(text) ?? []), folder.replace(/^.*\/node_modules\//, '')])
  // two hyphens could end the comment
  const parts = [...names].map(([text, packages]) => `${packages.sort().join(', ')}:\n\n${text.trim()}`.replace(/-(?=-)/g, '- '))
  return `<!-- Licences of what is in this page.\n\n${parts.join('\n\n')}\n-->\n`
}

/** What is wrong with a built page; empty when it can ship. */
export function pageProblems(html: string): string[] {
  const problems: string[] = []
  const blocks = html.split(DATA_BLOCK).length - 1
  if (blocks !== 1) problems.push(`the data block appears ${blocks} times, expected 1`)
  // Outside script and style bodies, only `data:` addresses may be loaded.
  const markup = html
    .replace(/(<script\b[^>]*>)[\s\S]*?<\/script>/gi, (_m, open: string) => `${open}</script>`)
    .replace(/(<style\b[^>]*>)[\s\S]*?<\/style>/gi, (_m, open: string) => `${open}</style>`)
  for (const m of markup.matchAll(/\b(?:src|href|srcset|poster)\s*=\s*"([^"]*)"/gi)) {
    if (!m[1]?.startsWith('data:')) problems.push(`the page loads ${m[1]}`)
  }
  for (const style of html.matchAll(/<style\b[^>]*>([\s\S]*?)<\/style>/gi)) {
    const css = style[1] ?? ''
    if (/@import\b/i.test(css)) problems.push('the style has an @import')
    for (const m of css.matchAll(/url\(\s*["']?([^"')]*)/gi)) {
      if (!m[1]?.startsWith('data:')) problems.push(`the style loads ${m[1]}`)
    }
  }
  const scripts = html.match(/<script\b/gi)?.length ?? 0
  const closed = html.match(/<\/script>/gi)?.length ?? 0
  if (closed !== 2) problems.push(`expected 2 closed scripts, found ${closed} (${scripts} opened)`)
  return problems
}

export function singleFile(): Plugin {
  return {
    name: 'reins-single-file',
    apply: 'build',
    enforce: 'post',
    generateBundle: {
      order: 'post',
      async handler(_options, bundle) {
        const page = bundle['index.html']
        if (!page || page.type !== 'asset') return this.error('index.html is not in the bundle')
        const used = new Set<string>()
        const modules = Object.values(bundle).flatMap((o) => (o.type === 'chunk' ? Object.keys(o.modules) : []))
        const html = inlineAssets(String(page.source), (file) => {
          const item = bundle[file]
          if (!item) return this.error(`${file} is not in the bundle`)
          used.add(file)
          return item.type === 'chunk' ? item.code : typeof item.source === 'string' ? item.source : new TextDecoder().decode(item.source)
        })
        for (const file of used) delete bundle[file]
        const left = Object.keys(bundle).filter((f) => f !== 'index.html')
        const texts = new Map<string, string>()
        for (const folder of new Set(modules.map(packageOf))) {
          if (folder === null) continue
          const text = await this.fs.readFile(`${folder}/LICENSE`, { encoding: 'utf8' }).catch(() => null)
          if (text === null) return this.error(`${folder} has no LICENSE to ship with the page`)
          texts.set(folder, text)
        }
        const problems = pageProblems(html)
        if (left.length > 0) problems.push(`files left outside the page: ${left.join(', ')}`)
        if (problems.length > 0) this.error(problems.join('; '))
        page.source = html + licenceNote(texts)
      },
    },
  }
}
