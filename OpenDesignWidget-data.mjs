import { readFile } from 'node:fs/promises';
import { dirname, join } from 'node:path';
import { pathToFileURL } from 'node:url';

const keyNames = ['OPENDESIGN_CONTROL_KEY', 'VELA_CONTROL_KEY', 'OPENDESIGN_COOKIE'];
const failures = {
  dependencies: '需要 DeepSeek Harness 和 dsh-cost-meter 插件',
  settings: '请在 DSH 的费用设置中启用 OpenDesign',
  credential: '请在 DSH 的 OpenDesign 卡片中完成授权',
  workspace: '请在 DSH 的 OpenDesign 卡片中确认工作区',
  unauthorized: '授权已失效或权限不足，请在 DSH 检查',
  no_subscription: '当前工作区没有生效的套餐',
  identity_mismatch: '工作区信息不一致，请在 DSH 检查',
  unavailable: '刷新失败，请检查网络后重试',
};

function fail(code) { return { ok: false, code, message: failures[code] }; }
function loadModule(path) { return import(pathToFileURL(path).href); }

// Restrict authenticated requests to the OpenDesign billing endpoints used by the installed plugin.
function billingFetch(input, options) {
  const url = new URL(input);
  const route = /^\/api\/v1\/workspaces\/(?:current|[\w-]+\/(?:wallet\/balance|billing\/(?:coding-plan-usage|preflight)))$/;
  if (url.origin !== 'https://amr-api.open-design.ai' || !route.test(url.pathname) || url.search || url.hash || url.username || url.password || options?.method !== 'GET') {
    throw new Error('Unexpected billing request');
  }
  return fetch(url, { ...options, redirect: 'error' });
}

function windowOf(value) {
  if (!Number.isFinite(value?.percent) || value.percent < 0 || value.percent > 100) return null;
  return { percent: value.percent, resetsAt: Number.isFinite(Date.parse(value.resetsAt)) ? value.resetsAt : null };
}

async function readQuota() {
  const sdk = join(dirname(process.execPath), 'resources', 'app.asar', 'dsh', 'node_modules', '@deepseek-ai');
  let home, parseCredentialsDocument, queryOpenDesignQuota, queryAccountTarget;
  try {
    const paths = await loadModule(join(sdk, 'dsh-home-paths', 'lib', 'index.js'));
    home = paths.resolveDshHome();
    ({ parseCredentialsDocument } = await loadModule(join(sdk, 'dsh-credentials-local', 'lib', 'index.js')));
    const plugin = join(home, 'profiles', 'desktop', 'node_modules', 'dsh-cost-meter', 'lib');
    ({ queryOpenDesignQuota } = await loadModule(join(plugin, 'opendesign.js')));
    ({ queryAccountTarget } = await loadModule(join(plugin, 'query-accounts.js')));
  } catch { return fail('dependencies'); }

  let config;
  try {
    const ledger = await readFile(join(home, 'storages', 'cost-meter', 'ledger.json'), 'utf8');
    config = JSON.parse(ledger).config;
  } catch (error) { return fail(error.code === 'ENOENT' ? 'settings' : 'unavailable'); }
  const plan = config?.codingPlans?.opendesign;
  if (plan?.enabled !== true) return fail('settings');

  const target = queryAccountTarget(config, 'codingPlans.opendesign', () => keyNames[0]);
  if (!target) return fail('settings');
  const names = target.id === 'default' ? keyNames : [target.ref];
  let refs;
  try {
    const file = join(home, '.credentials.yaml');
    refs = parseCredentialsDocument(await readFile(file, 'utf8'), file).refs;
  } catch (error) { if (error.code !== 'ENOENT') return fail('credential'); }
  const key = names.map(name => refs?.get(name)).find(value => typeof value === 'string' && value.trim())
    ?? (target.id === 'default' ? names.map(name => process.env[name]).find(value => value?.trim()) : null);
  if (!key) return fail('credential');

  try {
    const result = await queryOpenDesignQuota(key, 'zh', (_, code) => code, {
      workspaceId: plan.workspaceId ?? '', signal: AbortSignal.timeout(18000), fetchImpl: billingFetch,
    });
    const windows = result.windows;
    const balance = /^\$-?\d{1,12}(?:\.\d{1,12})?$/.test(windows.balance?.text) ? windows.balance.text : null;
    const fiveHour = windowOf(windows.fiveHour), weekly = windowOf(windows.weekly);
    const note = result.partial?.usage === 'no_subscription' ? '无生效套餐'
      : result.partial?.wallet && balance ? '钱包金额来自套餐预检'
      : result.partial?.wallet ? '钱包暂不可用'
      : result.partial ? '套餐额度暂不可用' : '';
    if (!balance && !fiveHour && !weekly) return fail('unavailable');
    const interval = Number(plan.refreshMinutes);
    return { ok: true, balance, fiveHour, weekly, note, fetchedAt: Date.now(),
      refreshMinutes: Number.isFinite(interval) ? Math.max(1, Math.min(60, interval)) : 15 };
  } catch (error) {
    const code = error?.code;
    if (code === 'invalid_request') return fail(/^vela_ctrl_|^Bearer /i.test(key.trim()) && !plan.workspaceId ? 'workspace' : 'credential');
    return fail(Object.hasOwn(failures, code) ? code : 'unavailable');
  }
}

// Only display fields leave this process. Upstream errors and credentials remain local.
try { process.stdout.write(JSON.stringify(await readQuota())); }
catch { process.stdout.write(JSON.stringify(fail('unavailable'))); }
