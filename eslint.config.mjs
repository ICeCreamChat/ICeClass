export default [
  {
    ignores: [
      'web_controller/assets/vendor/**',
      'web_controller/card-quiz/vendor/**',
      'web_controller/**/*.min.js',
      'plugins/VideoBooth/Site/fflate.js',
      'miniprogram/teacher/lib/paper-vendor/**',
      'miniprogram/teacher/miniprogram_npm/**',
    ],
  },
  {
    rules: {
      'no-const-assign': 'error',
      'no-dupe-keys': 'error',
      'no-duplicate-case': 'error',
      'no-eval': 'error',
      'no-new-func': 'error',
      'no-unreachable': 'error',
    },
  },
];
