'use strict';

const fs = require('node:fs');
const path = require('node:path');
const root = path.resolve(__dirname, '..');
const teacher = path.join(root, 'miniprogram', 'teacher');
const overlay = path.join(root, 'miniprogram', 'banban-candidate');
const personal = require(path.join(teacher, 'project.config.json'));
const personalEdition = require(path.join(teacher, 'lib', 'edition.js'));

function buildWechatBanban(appid, schoolOrigin) {
  if (!/^wx[0-9a-f]{16}$/.test(appid || '') || appid === personal.appid) {
    throw new Error('请提供独立测试小程序的 AppID。');
  }
  let origin;
  try { origin = new URL(schoolOrigin); } catch (_) { throw new Error('请提供隔离学校服务的 HTTPS 域名。'); }
  if (origin.protocol !== 'https:' || origin.username || origin.password || origin.pathname !== '/' || origin.search || origin.hash ||
      origin.hostname === new URL(personalEdition.origin).hostname) {
    throw new Error('请提供隔离学校服务的 HTTPS 域名。');
  }
  const parent = path.join(root, 'output');
  fs.mkdirSync(parent, { recursive: true });
  const output = fs.mkdtempSync(path.join(parent, 'wechat-banban-'));
  for (const entry of ['assets', 'lib', 'pages', 'templates', 'app.js', 'app.json', 'app.wxss']) {
    fs.cpSync(path.join(teacher, entry), path.join(output, entry), { recursive: true });
  }
  for (const entry of ['lib', 'pages']) {
    fs.cpSync(path.join(overlay, entry), path.join(output, entry), { recursive: true });
  }
  const manifest = JSON.parse(fs.readFileSync(path.join(output, 'app.json'), 'utf8'));
  manifest.pages.push('pages/banban/index');
  const writeJson = (filename, value) => fs.writeFileSync(path.join(output, filename), JSON.stringify(value, null, 2) + '\n');
  writeJson('app.json', manifest);
  writeJson('project.config.json', { ...personal, appid, projectname: 'ICeClass 班班验收' });
  const edition = {
    origin: origin.origin, agreementsVersion: 2, selectSchool: true,
    quick: [{ page: 'banban', name: '班班', detail: '查询或处理班级事务', image: '/assets/banban/portrait.png' }]
  };
  fs.writeFileSync(path.join(output, 'lib', 'edition.js'),
    "'use strict';\nmodule.exports = " + JSON.stringify(edition, null, 2) + ";\nmodule.exports.stream = require('./banban-stream').stream;\n");
  return output;
}

if (require.main === module) {
  try { console.log(buildWechatBanban(process.argv[2], process.argv[3])); }
  catch (error) { console.error(error.message); process.exitCode = 1; }
}
module.exports = { buildWechatBanban };
