// smoke_mepage_287.js —— Me 页「API 密钥」卡片 UI 冒烟（2026-11-27）
// 流程：登录 → /Me 看卡片 → 生成 Key（明文一次性展示）→ 吊销（data-confirm 两击）→ 收尾清测试 Key
// 断言只读 body.innerText（.msg 会被 modal.js 转 Toast 删掉），不落截图（铁律 0.3）
const { chromium } = require('playwright');

const BASE = 'http://localhost:5188';
let pass = 0, fail = 0;
const ok = (name, cond, extra = '') => {
  if (cond) { pass++; console.log('  ✓ ' + name); }
  else { fail++; console.log('  ✗ ' + name + (extra ? '  ← ' + extra : '')); }
};

(async () => {
  const browser = await chromium.launch({ channel: 'msedge', headless: true });
  const page = await browser.newPage();

  // 单机模式免登录（CHECKIN_LOCAL=1）直达 Me 页 —— 登录表单是未改动的老代码，不在本专项范围
  await page.goto(BASE + '/Me', { waitUntil: 'domcontentloaded' });
  const meText = await page.innerText('body');
  ok('Me 页出现 API 密钥卡', meText.includes('API 密钥'), meText.slice(0, 120));
  ok('管理员账号可见「管理员全数据」勾选', meText.includes('管理员全数据'));
  ok('范围分组含敏感数据', meText.includes('敏感数据'));

  // 生成 Key
  await page.fill('input[name="KeyName"]', '【测试】smoke');
  await page.check('input[name="KeyModules"][value="memo.use"]');
  await page.check('input[name="KeyModules"][value="schedule.use"]');
  await page.click('form:has(input[name="KeyName"]) button[type="submit"]');
  await page.waitForLoadState('domcontentloaded');

  const afterCreate = await page.innerText('body');
  ok('生成后出现明文一次性展示框', afterCreate.includes('仅显示一次'), afterCreate.slice(0, 200));
  const keyVal = await page.locator('input[readonly]').evaluateAll(
    els => (els.map(e => e.value).find(v => v && v.startsWith('cka1_')) || ''));
  ok('明文 Key 带 cka1_ 前缀', /^cka1_[A-Za-z0-9_-]{20,}$/.test(keyVal), keyVal.slice(0, 14) || '(空)');
  ok('列表出现【测试】smoke', afterCreate.includes('【测试】smoke'));

  // 吊销（form[data-confirm] 需点两下；列表按 Id 倒序，刚建的在第一行）
  const row = page.locator('form[data-confirm]', { hasText: '吊销' }).first();
  await row.locator('button').click();
  await row.locator('button').click();
  await page.waitForLoadState('domcontentloaded');
  const afterRevoke = await page.innerText('body');
  ok('吊销后出现已吊销标记', afterRevoke.includes('已吊销'), afterRevoke.slice(0, 200));

  await browser.close();
  console.log('\n== 汇总 ==  通过 ' + pass + ' / 失败 ' + fail);
  process.exit(fail ? 1 : 0);
})().catch(e => { console.error('脚本异常：', e); process.exit(2); });
