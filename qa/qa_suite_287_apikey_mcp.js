// qa_suite_287_apikey_mcp.js —— API Key + MCP 越权矩阵专项（2026-11-27）
// 前置：本地站已跑在 127.0.0.1:5188，且已 python seed_apikey_test.py seed
// 收尾：python seed_apikey_test.py clean（明文不落日志，文件即删）
// 断言矩阵：读写级别 × 数据范围 × 吊销 × 管理员模拟 × MCP 工具门控
const fs = require('fs');
const path = require('path');

const BASE = process.env.QA_BASE || 'http://127.0.0.1:5188';
const K = JSON.parse(fs.readFileSync(path.join(__dirname, '_apikey_test.json'), 'utf8'));

let pass = 0, fail = 0;
function ok(name, cond, extra = '') {
  if (cond) { pass++; console.log('  ✓ ' + name); }
  else { fail++; console.log('  ✗ ' + name + (extra ? '  ← ' + extra : '')); }
}

async function req(key, method, url, body, headers = {}) {
  const res = await fetch(BASE + url, {
    method,
    headers: {
      'Content-Type': 'application/json',
      ...(key ? { Authorization: 'Bearer ' + key } : {}),
      ...headers,
    },
    body: body ? JSON.stringify(body) : undefined,
  });
  let json = null;
  try { json = await res.json(); } catch { /* 非 JSON 回包 */ }
  return { status: res.status, json };
}

async function mcp(key, payload, headers = {}) {
  return req(key, 'POST', '/api/mcp', payload, headers);
}

async function main() {
  console.log('== REST 鉴权矩阵 ==');

  const r1 = await req(K.read, 'GET', '/api/v1/schedules');
  ok('读 Key + GET schedules → 200', r1.status === 200, 'got ' + r1.status);

  const r2 = await req(K.read, 'POST', '/api/v1/schedules', { title: 'x', startAt: '2026-12-01' });
  ok('读 Key + POST schedules → 403', r2.status === 403, 'got ' + r2.status);

  const r3 = await req(K.read, 'GET', '/api/v1/memos');
  ok('读 Key + GET memos（范围内）→ 200', r3.status === 200, 'got ' + r3.status);

  const r4 = await req(K.read, 'GET', '/api/v1/expenses');
  ok('读 Key + GET expenses（范围外）→ 403', r4.status === 403, 'got ' + r4.status);

  const r5 = await req(K.scoped, 'GET', '/api/v1/schedules');
  ok('窄范围 Key + GET schedules → 403', r5.status === 403, 'got ' + r5.status);

  const r6 = await req(K.rw, 'POST', '/api/v1/schedules', { title: '【测试】qa-key', startAt: '2026-12-01T10:00' });
  ok('写 Key + POST schedules → 200', r6.status === 200 && r6.json?.ok === true, 'got ' + r6.status);
  const newId = r6.json?.data?.id;
  if (newId) {
    const r6b = await req(K.rw, 'DELETE', '/api/v1/schedules/' + newId);
    ok('写 Key + DELETE 自建 schedules → 200', r6b.status === 200, 'got ' + r6b.status);
  } else ok('写 Key 创建后可删除', false, 'no id');

  const r7 = await req(K.revoked, 'GET', '/api/v1/schedules');
  ok('吊销 Key → 401', r7.status === 401, 'got ' + r7.status);

  const r8 = await req(K.read, 'GET', '/api/v1/admin/data/users');
  ok('普通 Key + GET admin/data/users → 403', r8.status === 403, 'got ' + r8.status);

  const r9 = await req(K.admin, 'GET', '/api/v1/admin/data/users');
  ok('管理员 Key + GET admin/data/users → 200', r9.status === 200, 'got ' + r9.status);

  const r10 = await req(K.admin, 'GET', '/api/v1/schedules', null, { 'X-User-Id': '42' });
  ok('管理员 Key + X-User-Id:42 → 200（跨用户）', r10.status === 200, 'got ' + r10.status);

  const r11 = await req(K.rw, 'GET', '/api/v1/schedules', null, { 'X-User-Id': '42' });
  ok('普通 Key + X-User-Id → 403', r11.status === 403, 'got ' + r11.status);

  const r12 = await req(null, 'GET', '/api/v1/schedules');
  ok('无凭证 → 401', r12.status === 401, 'got ' + r12.status);

  const r13 = await req(K.admin, 'GET', '/api/v1/schedules', null, { 'X-User-Id': '99999' });
  ok('管理员 Key + 无效 X-User-Id → 400', r13.status === 400, 'got ' + r13.status);

  console.log('== MCP 协议与门控 ==');

  const m1 = await mcp(K.read, { jsonrpc: '2.0', id: 1, method: 'initialize', params: { protocolVersion: '2025-06-18' } });
  ok('initialize → 200 + protocolVersion', m1.status === 200 && m1.json?.result?.protocolVersion === '2025-06-18',
    JSON.stringify(m1.json).slice(0, 80));

  const m1b = await mcp(K.read, { jsonrpc: '2.0', method: 'notifications/initialized' });
  ok('notifications/initialized → 202', m1b.status === 202, 'got ' + m1b.status);

  const m2 = await mcp(K.read, { jsonrpc: '2.0', id: 2, method: 'tools/list' });
  const names = (m2.json?.result?.tools || []).map(t => t.name);
  ok('tools/list 读 Key：含 get_schedules', names.includes('get_schedules'), names.join(','));
  ok('tools/list 读 Key：不含写工具 add_schedule', !names.includes('add_schedule'), names.join(','));
  ok('tools/list 读 Key：不含范围外 get_expenses', !names.includes('get_expenses'), names.join(','));
  ok('tools/list 读 Key：不含 admin_list_users', !names.includes('admin_list_users'), names.join(','));

  const m3 = await mcp(K.read, { jsonrpc: '2.0', id: 3, method: 'tools/call', params: { name: 'get_schedules', arguments: {} } });
  ok('tools/call get_schedules 读 Key → 非错误', m3.json?.result?.isError === false, JSON.stringify(m3.json).slice(0, 100));

  const m4 = await mcp(K.read, { jsonrpc: '2.0', id: 4, method: 'tools/call', params: { name: 'add_schedule', arguments: { title: 'x', startAt: '2026-12-01' } } });
  ok('tools/call add_schedule 读 Key → isError', m4.json?.result?.isError === true, JSON.stringify(m4.json).slice(0, 100));

  const m5 = await mcp(K.scoped, { jsonrpc: '2.0', id: 5, method: 'tools/call', params: { name: 'get_expenses', arguments: {} } });
  ok('tools/call get_expenses 范围外 → isError', m5.json?.result?.isError === true, JSON.stringify(m5.json).slice(0, 100));

  const m6 = await mcp(K.read, { jsonrpc: '2.0', id: 6, method: 'tools/call', params: { name: 'admin_list_users', arguments: {} } });
  ok('tools/call admin_list_users 普通 Key → isError', m6.json?.result?.isError === true, JSON.stringify(m6.json).slice(0, 100));

  const m7 = await mcp(K.admin, { jsonrpc: '2.0', id: 7, method: 'tools/list' });
  const anames = (m7.json?.result?.tools || []).map(t => t.name);
  ok('tools/list 管理员 Key：含 admin_list_users', anames.includes('admin_list_users'), anames.join(','));

  const m8 = await mcp(K.admin, { jsonrpc: '2.0', id: 8, method: 'tools/call', params: { name: 'admin_list_users', arguments: {} } });
  ok('tools/call admin_list_users 管理员 Key → 非错误', m8.json?.result?.isError === false, JSON.stringify(m8.json).slice(0, 100));

  const m9 = await mcp(K.admin, { jsonrpc: '2.0', id: 9, method: 'tools/call', params: { name: 'get_schedules', arguments: { user_id: 42 } } });
  ok('tools/call get_schedules 管理员 + user_id:42 → 非错误', m9.json?.result?.isError === false, JSON.stringify(m9.json).slice(0, 100));

  const m10 = await mcp(K.rw, { jsonrpc: '2.0', id: 10, method: 'tools/call', params: { name: 'get_schedules', arguments: { user_id: 42 } } });
  ok('tools/call user_id 普通 Key → isError', m10.json?.result?.isError === true, JSON.stringify(m10.json).slice(0, 100));

  const m11 = await mcp(null, { jsonrpc: '2.0', id: 11, method: 'tools/list' });
  ok('MCP 无凭证 → 401', m11.status === 401, 'got ' + m11.status);

  const m12 = await mcp(K.revoked, { jsonrpc: '2.0', id: 12, method: 'tools/list' });
  ok('MCP 吊销 Key → 401', m12.status === 401, 'got ' + m12.status);

  console.log('\n== 汇总 ==');
  console.log('通过 ' + pass + ' / 失败 ' + fail);
  process.exit(fail ? 1 : 0);
}

main().catch(e => { console.error('脚本异常：', e); process.exit(2); });
