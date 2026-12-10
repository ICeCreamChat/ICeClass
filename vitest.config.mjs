import { configDefaults, defineConfig } from 'vitest/config';

export default defineConfig({
  test: {
    include: ['cloud/test/**/*.test.ts'],
    exclude: [...configDefaults.exclude, 'output/**', '.tools/**', 'dist/**'],
  },
});
