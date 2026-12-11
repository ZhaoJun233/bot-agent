import { defineConfig } from 'vitest/config'
import vue from '@vitejs/plugin-vue'
import { availableParallelism } from 'node:os'

export default defineConfig({
  plugins: [vue()],
  resolve: { dedupe: ['vue'] },
  test: {
    environment: 'happy-dom',
    // Keep full-app mounts within the CI CPU budget on high-core developer machines.
    maxWorkers: Math.min(4, availableParallelism()),
    include: ['tests/unit/**/*.test.ts', 'tests/component/**/*.test.ts', 'tests/contract/**/*.test.ts'],
    restoreMocks: true,
    clearMocks: true
  }
})
