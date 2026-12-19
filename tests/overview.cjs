// Exercise the production Angular bundle with disposable data. No login or VK access.
const assert = require('node:assert/strict');
const { chromium } = require('playwright-core');

const now = new Date().toISOString();
const plannedAt = new Date(Date.now() + 3600000).toISOString();
const vk = {
  group: {id: 12345, name: 'Demo', members: 500}, managed: false, groupKey: true,
  wallUpdated: now, statsUpdated: now, updated: now,
  posts: [
    {id: 1, date: now, views: 38, likes: 2, comments: 0, shares: null},
    {id: 2, date: now, views: null, likes: 7, comments: 0, shares: null}
  ],
  days: [
    {date: '2026-01-12T00:00:00Z', reach: 246, visitors: 90, subscribed: 0, unsubscribed: null},
    {date: '2026-01-11T00:00:00Z', reach: 187, visitors: 74, subscribed: 3, unsubscribed: 1}
  ]
};
const community = {id: 'group', name: 'Demo', vkId: 12345, vk, goal: 10000, intervalHours: 0, vkMode: 'auto'};
const plan = {community, checks: [], posts: ['queued', 'published', 'unknown', 'sending'].map(delivery=>({
  id: delivery, body: 'Post ' + delivery, plannedAt, delivery, state: 'approved', wallId: delivery === 'published' ? 321 : null
}))};
let deletes = 0;

async function verify(browser) {
  const page = await browser.newPage();
  page.setDefaultTimeout(8000);
  const errors = [];
  page.on('pageerror', e=>errors.push(e.message));
  await page.route('**/api/**', route=>{
    const req = route.request();
    const url = new URL(req.url());
    const path = url.pathname;
    if (path === '/api/communities') return route.fulfill({json: [community]});
    if (path === '/api/communities/group') return route.fulfill({json: plan});
    if (path === '/api/vk/status') return route.fulfill({json: {connected: true, kind: 'user'}});
    if (path === '/api/vk/group/sync' && req.method() === 'POST') {
      vk.posts[0].likes++;
      vk.statsError = 'stats.get · ВК 1051';
      return route.fulfill({status: 204});
    }
    if (path === '/api/communities/group/posts/queued' && req.method() === 'DELETE' &&
        req.headers()['x-socialforge'] === '1' && url.searchParams.get('state') === 'approved' &&
        url.searchParams.get('delivery') === 'queued') {
      deletes++;
      plan.posts = plan.posts.filter(p=>p.id !== 'queued');
      return route.fulfill({status: 204});
    }
    errors.push(req.method() + ' ' + path);
    return route.fulfill({status: 400});
  });
  await page.goto('http://127.0.0.1:8787/');
  const summary = page.locator('.vk-overview');
  const metric = value=>summary.getByText(value, {exact: true}).waitFor();
  await metric('по 1 из 2');
  await metric('9');
  await metric('246');
  assert.equal(await summary.getByText('—', {exact: true}).count(), 2);
  await page.getByLabel('День отчёта ВК').selectOption({index: 1});
  await metric('187');
  await page.getByRole('button', {name:'Обновить статистику ВК'}).click();
  await metric('10');
  await metric('187');
  await summary.getByText('Посмотреть причину').waitFor();
  for (const width of [1440, 1011, 790, 390, 320]) {
    await page.setViewportSize({width, height: 880});
    assert(await summary.evaluate(el=>el.scrollWidth <= el.clientWidth && el.getBoundingClientRect().right <= innerWidth), width);
  }
  await page.getByRole('button', {name: 'Сменить тему'}).click();
  const dialog = page.getByRole('dialog');
  await page.getByRole('button', {name: 'Удалить публикацию'}).click();
  await dialog.getByText('Post queued').waitFor();
  await dialog.getByText(/Отправка в ВК будет отменена/).waitFor();
  await dialog.getByRole('button', {name: 'Отмена'}).click();
  await dialog.waitFor({state: 'hidden'});
  assert.equal(deletes, 0);
  await page.getByRole('button', {name: 'Весь план'}).click();
  const remove = page.locator('article').getByRole('button', {name: 'Удалить', exact: true});
  await remove.click(); // Strict match: published, unknown and sending have no delete button.
  await dialog.getByRole('button', {name: 'Удалить', exact: true}).click();
  await page.locator('article').getByText('Post queued').waitFor({state:'detached'});
  assert.equal(deletes, 1);
  assert.equal(await page.locator('article').count(), 3);
  assert.deepEqual(errors, []);
  console.log('PASS: overview metrics, selected date, sync, mobile layout, deletion guards, cancel and confirm');
}
(async()=>{
  const browser = await chromium.launch({channel:'chrome', headless:true});
  try { await verify(browser); } finally { await browser.close(); }
})().catch(error=>{ console.error(error); process.exitCode=1; });
