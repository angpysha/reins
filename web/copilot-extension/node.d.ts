// The little these tests take from Node; its types are no dependency of this page.
declare module 'node:http' {
  type Answer = { statusCode?: number; headers: Record<string, unknown>; on: (event: 'data' | 'end', then: (part: string) => void) => void }
  type Options = { host: string; port: string; path: string; method: string; headers: Record<string, string> }
  export function request(options: Options, then: (answer: Answer) => void): { on: (event: 'error', then: (e: unknown) => void) => void; end: (body: string) => void }
}
