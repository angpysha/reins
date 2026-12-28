import { transformWithOxc, type Plugin } from 'vite'
import { defineConfig } from 'vitest/config'
import react from '@vitejs/plugin-react'
import tailwindcss from '@tailwindcss/vite'
import { fixtureApi } from './plugins/fixtureApi.ts'
import { singleFile } from './plugins/singleFile.ts'

/** For the tests of the plugin for Claude Code: its JSX makes calls of `h`, as Claude Code compiles it, and is no React. */
const claudePlugin: Plugin = {
  name: 'claude-plugin',
  enforce: 'pre',
  transform: (code, id) => (/\/claude-plugin\/reins\/.*\.tsx$/.test(id) ? transformWithOxc(code, id, { jsx: { runtime: 'classic', pragma: 'h' } }) : undefined),
}

export default defineConfig({
  plugins: [claudePlugin, react(), tailwindcss(), fixtureApi(), singleFile()],
  build: {
    outDir: 'dist',
    emptyOutDir: true,
    cssCodeSplit: false,
    modulePreload: { polyfill: false },
  },
  server: { host: '127.0.0.1' },
  test: {
    environment: 'node',
    // a busy computer is no failure
    testTimeout: 60_000,
    include: ['src/**/*.test.{ts,tsx}', 'plugins/**/*.test.ts', 'claude-plugin/**/*.test.ts', 'copilot-extension/**/*.test.ts'],
    alias: { 'claude-code': '/claude-plugin/host.ts' },
  },
})
