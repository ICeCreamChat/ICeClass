(() => {
  'use strict';
  const options = [
    ['chinese', '语文'], ['math', '数学'], ['english', '外语'],
    ['physics', '物理'], ['chemistry', '化学'], ['biology', '生物'],
    ['politics', '道德与法治 / 思想政治'], ['history', '历史'], ['geography', '地理'],
    ['science', '科学'], ['information-technology', '信息科技'], ['technology-engineering', '技术与工程'],
    ['physical-education', '体育与健康'], ['art', '艺术'], ['labor', '劳动'],
    ['integrated-practice', '综合实践活动']
  ];

  window.CardQuizSubjects = {options, names: Object.fromEntries(options)};
})();
