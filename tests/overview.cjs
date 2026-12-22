// Exercise the production Angular bundle with disposable data. No login or VK access.
const assert = require('node:assert/strict');
const { chromium } = require('playwright-core');

const now = new Date().toISOString();
const plannedAt = new Date(Date.now() + 3600000).toISOString();
const vkDate = offset=>new Date(Date.now()+10800000-offset*86400000).toISOString().slice(0,10);
const vk = {
  group: {id: 12345, name: 'Demo', members: 500}, managed: false, groupKey: true,
  wallUpdated: now, statsUpdated: now, updated: now,
  posts: [
    {id: 1, date: now, views: 38, likes: 2, comments: 0, shares: null},
    {id: 2, date: now, views: null, likes: 7, comments: 0, shares: null}
  ],
  days: [
    {date: vkDate(1)+'T00:00:00Z', subscribers:501, views:122, reach: 246, visitors: 90, subscribed: 0, unsubscribed: null},
    {date: vkDate(2)+'T00:00:00Z', subscribers:499, views:93, reach: 187, visitors: 74, subscribed: 3, unsubscribed: 1}
  ]
};
const community = {id: 'group', name: 'Demo', vkId: 12345, vk, goal: 10000, intervalHours: 0, vkMode: 'auto'};
const plan = {community, history:[{date:vkDate(85)+'T00:00:00Z',reach:876,visitors:12,subscribed:null,unsubscribed:null}], checks: [], posts: ['queued', 'published', 'unknown', 'sending'].map(delivery=>({
  id: delivery, body: 'Post ' + delivery, plannedAt, delivery, state: 'approved', wallId: delivery === 'published' ? 321 : null
}))};
let deletes = 0, queuedTime = '';

async function verify(browser) {
  const page = await browser.newPage();
  page.setDefaultTimeout(8000);
  const errors = [];
  let active = false;
  const generated = [];
  const insights=[];
  const tasks=[];
  const rivals=[];
  let removed=false,purged=false;
  let writing = {settings:{revision:'v0',topic:'',audience:'',tone:'',style:'',restrictions:'',examples:'',
    defaultModel:'',useHistory:false},excerpts:[]};
  const profiles = [{id:'profile',label:'№1 · owner@example.org',active:true,enabled:true}];
  page.on('pageerror', e=>errors.push(e.message));
  await page.route('**/api/**', async route=>{
    const req = route.request();
    const url = new URL(req.url());
    const path = url.pathname;
    if (path.startsWith('/api/generators/chatgpt/')) {
      const name = path.split('/').at(-1);
      if(path.endsWith('/research/group')&&req.method()==='GET')return route.fulfill({json:[]});
      if(name==='knowledge')return route.fulfill({json:{goal:10000,profile:{name:'Demo',wall:[],planned:[]},items:[
        {id:'note',revision:'rev',start:vkDate(3),end:vkDate(2),created:now,evidence:'Цифры за два дня',hypothesis:'Тестовая гипотеза'}
      ],more:false}});
      if(name==='analytics'&&path.includes('/assistant/group/'))return route.fulfill({json:{memory:'',items:[
        {id:'card',insightId:'saved',model:'two',label:'Анализ недели',answer:'{}',created:now,instructions:'Правила',payload:'{}'}
      ],more:false,reports:insights}});
      if(path.includes('/assistant/group/')&&req.method()==='GET')
        return route.fulfill({json:{memory:'',items:[],more:false}});
      if(name==='status')return route.fulfill({json:{profiles:active?profiles:[]}});
      if(path.endsWith('/insights/group') && req.method()==='GET')return route.fulfill({json:insights});
      const headers=await req.allHeaders();
      if(headers['x-socialforge']!=='1'||headers.origin!=='http://127.0.0.1:8787')
        errors.push('Missing session headers '+name);
      const payload=req.postDataJSON();
      if(path.includes('/research/group/')){
        if(name==='save'){
          assert.equal(payload.posts.length,1);
          assert.equal(payload.posts[0].body,'Изменённый пост');
          plan.posts.push({...payload.posts[0],id:'generated',state:'draft',delivery:'none',wallId:null});
          return route.fulfill({json:{saved:1}});
        }
        assert.equal(payload.includeRivals,true);
        if(name==='calendar'){assert.match(payload.brief,/Идея ниши/);assert.equal(payload.count,2)}
        const r={id:'batch',kind:name,created:now,model:'two',brief:payload.brief,start:payload.start,niches:[],posts:[]};
        if(name==='niches')r.niches=[{topic:'Идея ниши',audience:'Аудитория',evidence:'Гипотеза',test:'Тест'}];
        else r.posts=[{topic:'Первый день',body:'Результат'},{topic:'Второй день',body:'Другой текст'}];
        return route.fulfill({json:r});
      }
      if(name==='memory')return route.fulfill({json:{memory:payload.value}});
      if(name==='edit')return route.fulfill({json:{revision:'rev2'}});
      if(name==='send'&&(payload.report!=='saved'||!payload.useGroup||payload.includePlan))errors.push('Wrong report or privacy flags');
      if(name==='send')return route.fulfill({json:{id:'turn',model:payload.model,label:payload.message,answer:'## Совет для группы\n\n| Показатель | Значение |\n| --- | --- |\n| Охват | **7** |\n\n<img src=x onerror=alert(1)>',created:now,instructions:'Правила',payload:'{"goal":10000}'}});
      if(path.endsWith('/insights/group')){
        if(!payload.learn||!payload.useGroup||payload.includePlan||payload.compare||payload.start!==vkDate(3)||payload.end!==vkDate(2)||payload.model!=='two')errors.push('Wrong analysis options');
        insights.unshift({...payload,id:'saved',created:now,findings:'Готовый отчёт',actions:['Снять клип'],ideas:['Кухня'],forecast:'Нет данных',done:0});
        return route.fulfill({json:insights[0]});
      }
      if(path.endsWith('/insights/group/saved')){
        insights[0].done=payload.completed?1:0;
        return route.fulfill({json:insights[0]});
      }
      if(name==='start')return route.fulfill({status:400,json:{message:'Test cancelled'}});
      if(name==='callback' && payload.state==='demo' && payload.code==='reply' && payload.clientId==='client'){
        active=true;
        return route.fulfill({json:{profiles,welcome:true}});
      }
      if(name==='models' && active && payload.profile==='profile')
        return route.fulfill({json:[{slug:'one',name:'First'},{slug:'two',name:'Second'}]});
      if(name==='generate' && active){
        generated.push(payload);
        if(generated.length===2)return route.fulfill({status:400,json:{
          message:'Достигнут лимит приложения.',diagnostic:'HTTP 200 · response.failed · subscription_sharing_usage_limit_exceeded · request_id=req_example'
        }});
        return route.fulfill({json:{text:'Подготовленный текст'}});
      }
    }
    if(path==='/api/vk/group/rivals/search')return route.fulfill({json:[{id:777,name:'Конкурент'}]});
    if(path==='/api/vk/group/rivals'){
      if(req.method()==='GET')return route.fulfill({json:rivals});
      const payload=req.postDataJSON();
      if(payload.action==='add')rivals.push({vkId:777,name:'Конкурент',updated:now,members:15,previousMembers:null,hours:0,posts:[]});
      if(payload.action==='schedule')rivals[0].hours=payload.hours;
      return route.fulfill({json:{ok:true}});
    }
    if(path==='/api/communities/group/growth'){
      if(req.method()==='GET')return route.fulfill({json:tasks});
      const data=req.postDataJSON();
      if(data.reportId!=='saved'||data.position!==0||data.kind!=='idea'||data.target!==20)errors.push('Incorrect source');
      tasks.push({...data,id:'growth1',communityId:'group',title:'Кухня',state:'planned',revision:'r1'});
      return route.fulfill({json:tasks[0]});
    }
    if(path==='/api/communities/group/growth/growth1'){
      Object.assign(tasks[0],{state:req.postDataJSON().state,completed:vkDate(0),before:null,after:null,beforeCount:0,afterCount:0});
      return route.fulfill({json:tasks[0]});
    }
    if(path==='/api/communities/group/posts' && req.method()==='POST'){
      const data=req.postDataJSON();
      if(data.growthId!=='growth1'||data.body!=='Тестовый черновик')errors.push('Draft link');
      plan.posts.push({...data,id:'linked',state:'draft',delivery:'none',wallId:null});
      return route.fulfill({json:plan.posts.at(-1)});
    }
    if (path === '/api/communities/group/writing') {
      if(req.method()==='PUT'){
        const data=req.postDataJSON();
        if((await req.allHeaders())['x-socialforge']!=='1'||data.revision!==writing.settings.revision)
          errors.push('Invalid writing settings request');
        writing={settings:{...data,revision:'v1'},excerpts:data.useHistory?['Со стены']:[]};
      }
      return route.fulfill({json:writing});
    }
    if(path==='/api/communities/group/analytics'){
      const from=url.searchParams.get('from'),to=url.searchParams.get('to');
      const count=(Date.parse(to)-Date.parse(from))/86400000+1;
      const rows=Array.from({length:count*2},(_,i)=>({
        date:new Date(Date.parse(to)-i*86400000).toISOString(),views:i<count?12:10,
        reach:7,visitors:4,subscribers:111,subscribed:1,unsubscribed:null,
        content:{posts:{views:{all:12},reach:{all:10},likes:2,comments:1,shares:0,hides:0},clips:{likes:0}}
      }));
      return route.fulfill({json:rows});
    }
    if(path==='/api/communities/trash')return route.fulfill({json:removed?[{id:'group',trashId:'token',name:'Demo',vkId:12345,removedAt:now,purgeAt:plannedAt}]:[]});
    if(path==='/api/communities/group/trash'||path==='/api/communities/group/restore'||path==='/api/communities/group/purge'){
      const input=req.postDataJSON();
      if(path.endsWith('/trash')){assert.equal(input.days,7);removed=true}
      else{
        assert.equal(input.trashId,'token');removed=false;
        if(path.endsWith('/purge')){assert.equal(input.name,'Demo');purged=true}
      }
      return route.fulfill({status:204});
    }
    if (path === '/api/communities') return route.fulfill({json: removed||purged?[]:[community]});
    if (path === '/api/communities/group') return route.fulfill({json: plan});
    if (path === '/api/vk/status') return route.fulfill({json: {connected: true, kind: 'oauth', appId:'789', userId:321, scope:'groups'}});
    if (path === '/api/vk/group/sync' && req.method() === 'POST') {
      vk.posts[0].likes++;
      vk.statsError = 'partnerStats.getGeneralStatsByPeriod · ВК 1051';
      return route.fulfill({status: 204});
    }
    if (path === '/api/vk/group/days' && req.method() === 'POST') {
      const day=req.postDataJSON();
      if (day.vkId!==community.vkId || day.reach!==157 || day.subscribed!==0 || day.visitors!==null)
        errors.push('Unexpected manual report');
      vk.enteredDays=[{...day,date:day.date+'T00:00:00Z'}];
      return route.fulfill({status:204});
    }
    if (path === '/api/vk/group/posts/missed' && req.method() === 'POST') {
      const body=req.postDataJSON();
      if (body.vkId!==community.vkId || body.action!=='queue' || body.expectedDelivery!=='failed')
        errors.push('Expected explicit scheduling only');
      queuedTime=body.plannedAt;
      Object.assign(plan.posts.find(p=>p.id==='missed'),{plannedAt:queuedTime,delivery:'queued',deliveryError:null});
      return route.fulfill({status:204});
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
  await summary.locator('.day-values').getByText('246',{exact:true}).waitFor();
  await metric('501');
  await metric('122');
  const daily=summary.locator('.day-values dd');
  assert.deepEqual(await daily.allTextContents(),['501','122','246','90','0','—']);
  await summary.getByRole('button',{name:'90 дней'}).click();
  await summary.locator('.series button').nth(89).waitFor();
  assert.equal(await summary.locator('.series button').count(),90);
  await summary.locator('.series button[title$="· 876"]').click();
  await summary.locator('.day-values').getByText('876',{exact:true}).waitFor();
  await page.getByLabel('Показатель графика').selectOption('views');
  await summary.locator('.series button[title$="· 122"]').click();
  await summary.locator('.day-values').getByText('122',{exact:true}).waitFor();
  await page.waitForFunction(day=>document.querySelector('select[aria-label="День отчёта ВК"]').value===day,vkDate(1));
  assert.equal(await page.getByLabel('День отчёта ВК').inputValue(),vkDate(1));
  await page.getByLabel('День отчёта ВК').selectOption(vkDate(2));
  await summary.getByText('+2',{exact:true}).waitFor();
  console.log('PASS: daily VK totals, missing counters vs zero, historic dates, selectable trend');
  await metric('187');
  await page.getByRole('button', {name:'Обновить статистику ВК'}).click();
  await metric('10');
  await metric('187');
  await summary.getByText('partnerStats.getGeneralStatsByPeriod · ВК 1051').waitFor();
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
  // Simulate a group with no accessible reports and a failed, overdue publication.
  vk.days=[];plan.history=[];
  plan.posts=[{id:'missed',body:'Unsent',state:'approved',delivery:'failed',deliveryError:'groups.getById · HTTP 503.',
    plannedAt:new Date(Date.now()-60000).toISOString(),wallId:null}];
  await page.reload();
  await summary.getByText('partnerStats.getGeneralStatsByPeriod · ВК 1051').waitFor();
  for (const label of ['Охват','Посетители','Подписки','Отписки']) await summary.locator('.day-values').getByText(label,{exact:true}).waitFor();
  assert.equal(await page.getByLabel('День отчёта ВК').locator('option').count(),7);
  await page.getByLabel('День отчёта ВК').selectOption({index:1});
  await summary.getByText('Внести вручную').click();
  await dialog.getByLabel('Охват').fill('157');
  await dialog.getByLabel('Подписки',{exact:true}).fill('0');
  await dialog.getByText('Сохранить').click();
  await metric('157');
  await metric('Внесено вручную');
  const row=page.locator('article').filter({hasText:'Unsent'});
  await row.getByText('Ошибка отправки').waitFor();
  await row.getByText('groups.getById · HTTP 503.').waitFor();
  await row.getByText('Запланировать в ВК').click();
  const submit=dialog.getByRole('button',{name:'Запланировать',exact:true});
  await dialog.getByText('Укажите новое время в будущем.').waitFor();
  assert(await submit.isDisabled());
  const future=new Date(Date.now()+3600000);
  const stamp=new Date(future.getTime()-future.getTimezoneOffset()*60000).toISOString().slice(0,16);
  await dialog.locator('input[type=datetime-local]').fill(stamp);
  await submit.click();
  await row.getByText('В очереди ВК').waitFor();
  assert.equal(queuedTime,new Date(stamp).toISOString());
  assert.equal(await row.locator('[role=alert]').count(),0);
  console.log('PASS: 1051 empty report, seven dates, manual report, visible failed post and rescheduling');
  await page.setViewportSize({width:1200,height:860});
  await page.getByRole('button',{name:'Настройки',exact:true}).click();
  await page.getByText('Continue with ChatGPT').click();
  await page.getByText('Test cancelled').waitFor();
  await page.goto('http://127.0.0.1:8787/auth/callback?code=reply&state=demo&client_id=client');
  await page.getByText('Понятно',{exact:true}).click();
  assert.equal(page.url(),'http://127.0.0.1:8787/');
  await page.getByRole('button',{name:'Отключить ChatGPT'}).waitFor();
  await page.getByRole('button',{name:'Обзор',exact:true}).click();
  await page.getByText('Создать пост',{exact:true}).click();
  const field=page.getByLabel('Текст публикации',{exact:true});
  await field.fill('Мой текст');
  await page.getByRole('button',{name:'Помощник ChatGPT'}).click();
  await page.getByRole('combobox',{name:'Модель',exact:true}).selectOption('two');
  await page.getByLabel('Задание для ChatGPT').fill('Задание');
  await page.getByRole('button',{name:'Создать текст'}).click();
  await page.getByText('Подготовленный текст',{exact:true}).waitFor();
  assert.equal(await field.inputValue(),'Мой текст');
  assert.deepEqual(generated,[{profile:'profile',model:'two',prompt:'Задание',draft:null}]);
  for(const width of [1440,390,320]){
    await page.setViewportSize({width,height:860});
    assert(await page.locator('.composer').evaluate(el=>el.scrollWidth<=el.clientWidth && el.getBoundingClientRect().right<=innerWidth),width);
  }
  await page.getByLabel('Передать текст из редактора').check();
  await page.getByText('Ещё вариант').click();
  const failed=page.locator('.composer [role=alert]');
  await failed.getByText('Достигнут лимит приложения.').waitFor();
  await failed.getByText(/subscription_sharing_usage_limit_exceeded/).waitFor();
  assert.equal(await field.inputValue(),'Мой текст');
  assert.equal(await page.getByLabel('Задание для ChatGPT').inputValue(),'Задание');
  assert.equal(await page.locator('.composer .preview p').innerText(),'Подготовленный текст');
  assert(await failed.evaluate(el=>el.scrollWidth<=el.clientWidth));
  assert.equal(generated.length,2);
  await page.getByText('Ещё вариант').click();
  await failed.waitFor({state:'hidden'});
  const apply=page.getByText('Вставить в редактор');
  page.once('dialog',d=>d.dismiss());
  await apply.click();
  assert.equal(generated[1].draft,'Мой текст');
  assert.equal(await field.inputValue(),'Мой текст');
  page.once('dialog',d=>d.accept());
  await apply.click();
  await apply.waitFor({state:'hidden'});
  await page.waitForFunction(()=>document.querySelector('textarea[name=body]')?.value==='Подготовленный текст');
  assert.equal(await field.inputValue(),'Подготовленный текст');
  assert.equal(generated.length,3);
  console.log('PASS: ChatGPT stream error, draft and previous result preserved, manual retry');
  console.log('PASS: ChatGPT sign-in return, model choice, mobile preview, explicit draft sharing and replacement');
  await page.setViewportSize({width:1200,height:860});
  await page.locator('nav').getByText('Сообщества',{exact:true}).click();
  await page.getByRole('button',{name:'Настройки ИИ'}).click();
  const settings=page.getByRole('dialog',{name:'Настройки ИИ'});
  await settings.getByLabel('Тематика и описание').fill('Дом');
  await settings.getByLabel('Примеры удачных публикаций').fill('Пример поста');
  await settings.getByLabel('Модель по умолчанию').selectOption('two');
  await page.setViewportSize({width:320,height:680});
  await settings.getByRole('checkbox').check();
  assert(await settings.evaluate(el=>el.scrollWidth<=el.clientWidth && el.getBoundingClientRect().right<=innerWidth));
  await settings.getByRole('button',{name:'Сохранить настройки'}).click();
  await settings.waitFor({state:'hidden'});
  assert.equal(writing.settings.topic,'Дом');
  await page.setViewportSize({width:1200,height:860});
  await page.getByRole('button',{name:'Открыть сообщество'}).click();
  await page.getByText('Создать пост',{exact:true}).click();
  await page.getByRole('button',{name:'Помощник ChatGPT'}).click();
  await page.locator('.composer summary').click();
  await page.getByText('Со стены',{exact:true}).waitFor();
  assert.equal(await page.getByRole('combobox',{name:'Модель',exact:true}).inputValue(),'two');
  await page.getByRole('button',{name:'Настройки ИИ'}).click();
  await settings.getByLabel('Тематика и описание').waitFor();
  assert.equal(await settings.getByLabel('Тематика и описание').inputValue(),'Дом');
  await settings.getByRole('button',{name:'Отмена'}).click();
  await page.getByLabel('Задание для ChatGPT').fill('Идея');
  await page.getByRole('button',{name:'Создать текст'}).click();
  await page.locator('.composer .preview').waitFor();
  assert.deepEqual(generated[3].writing,{communityId:'group',revision:'v1',useProfile:true,useHistory:true,excerpts:['Со стены']});
  await page.getByRole('checkbox',{name:'Применить правила и примеры сообщества'}).uncheck();
  await page.getByRole('checkbox',{name:'Учитывать последние публикации',exact:true}).uncheck();
  await page.getByText('Ещё вариант').click();
  await page.getByText('Ещё вариант').waitFor();
  assert.deepEqual(generated[4],{profile:'profile',model:'two',draft:null,prompt:'Идея'});
  console.log('PASS: community AI dialog, mobile layout, default model and per-request history opt-out');
  await page.locator('nav').getByText('ВКонтакте',{exact:true}).click();
  await page.getByText('Как получить отчёты').click();
  const message=await page.getByLabel('Текст обращения в поддержку ВК').inputValue();
  assert(message.includes('№789') && message.includes('№12345') && message.includes('1051') && !message.includes('321'));
  await page.locator('nav').getByText('Аналитика',{exact:true}).click();
  const analytics=page.locator('sf-analytics');
  const cards=analytics.locator('.metrics');
  await cards.getByText('84',{exact:true}).waitFor();
  await cards.getByText('+14',{exact:true}).waitFor();
  await cards.getByText('7',{exact:true}).waitFor();
  await analytics.getByRole('button',{name:'Вовлечённость'}).click();
  await cards.getByText('30%',{exact:true}).waitFor();
  await analytics.getByRole('button',{name:'Клипы'}).click();
  await analytics.getByText(/По этому показателю нет данных/).waitFor();
  await analytics.getByRole('button',{name:'Посты',exact:true}).click();
  await analytics.getByLabel('Период аналитики').selectOption({label:'Свой период'});
  await analytics.locator('[name=from]').fill(vkDate(3));
  await analytics.locator('[name=to]').fill(vkDate(2));
  await analytics.getByRole('button',{name:'Применить'}).click();
  await cards.getByText('4',{exact:true}).waitFor();
  await analytics.getByRole('checkbox').uncheck();
  await analytics.locator('.prior').first().waitFor({state:'detached'});
  for(const width of [1200,390,320]){
    await page.setViewportSize({width,height:800});
    assert(await analytics.evaluate(el=>el.scrollWidth<=el.clientWidth && el.getBoundingClientRect().right<=innerWidth),width);
  }
  console.log('PASS: analytics comparison, averages, daily ER, missing data, custom dates and narrow screens');
  await analytics.getByText('Анализ и история').click();
  await analytics.getByText('Проанализировать с ChatGPT').click();
  await analytics.getByText('Готовый отчёт').waitFor();
  await analytics.getByLabel('Снять клип').check();
  await analytics.locator('.action .done').waitFor();
  await analytics.getByText('Свернуть',{exact:true}).click();
  await analytics.getByText('Анализ и история').click();
  await analytics.locator('.action .done').waitFor();
  assert.equal(insights.length,1);
  assert(await analytics.evaluate(el=>el.scrollWidth<=el.clientWidth));
  await page.setViewportSize({width:1200,height:860});
  await page.locator('nav').getByText('ИИ-ассистент',{exact:true}).click();
  const assistant=page.locator('sf-assistant');
  const assistantMessage=assistant.getByLabel('Сообщение ассистенту');
  await assistantMessage.fill('Запомни, кошка Сима');
  await assistant.getByText('Добавить в память',{exact:true}).click();
  await assistant.getByText('Память группы обновлена.').waitFor();
  await assistant.locator('summary').filter({hasText:'Долгосрочная память'}).click();
  await assistant.getByText('Изменить заметку').click();
  await assistant.getByLabel('Текст наблюдения').fill('Новая гипотеза');
  await assistant.getByText('Сохранить заметку').click();
  await assistant.getByText('Заметка владельца').waitFor();
  await assistant.locator('.report .completed').waitFor();
  await assistant.getByText('Обсудить отчёт').click();
  await assistantMessage.fill('Что дальше?');
  await assistant.getByText('Отправить',{exact:true}).click();
  await assistant.getByRole('heading',{name:'Совет для группы',exact:true}).waitFor();
  assert.equal(await assistant.locator('table strong').textContent(),'7');
  assert.equal(await assistant.locator('sf-markdown img').count(),0);
  await assistant.getByText('Что отправили в OpenAI').last().click();
  await assistant.getByText(/"goal"/).waitFor();
  await page.setViewportSize({width:320,height:800});
  assert(await assistant.evaluate(el=>el.scrollWidth<=el.clientWidth));
  await assistant.locator('.report li').getByText('В развитие').click();
  const growth=page.locator('sf-growth');
  await growth.getByLabel('Цель за период').fill('20');
  assert(await growth.evaluate(el=>el.scrollWidth<=el.clientWidth));
  page.once('dialog',d=>d.accept());
  await growth.getByText('Создать и открыть редактор').click();
  assert((await page.getByLabel('Задание для ChatGPT').inputValue()).includes('Кухня'));
  assert.equal(generated.length,5);
  await field.fill('Тестовый черновик');
  await page.locator('input[name=when]').fill(stamp);
  await page.getByText('Сохранить черновик',{exact:true}).click();
  await page.getByText('К задаче развития',{exact:true}).click();
  await growth.getByText(/Черновик · Тестовый черновик/).waitFor();
  await growth.getByText('Выполнено',{exact:true}).click();
  await growth.getByText('Ожидает автоматической проверки').waitFor();
  assert.equal(tasks.length,1);
  console.log('PASS: assistant idea, growth task, manual draft approval boundary and tracking');
  const research=page.locator('sf-research');
  await research.getByText('Конкуренты',{exact:true}).click();
  await research.getByLabel('Поиск по теме').fill('Тест');
  await research.getByText('Найти в ВК').click();
  await research.getByText('Наблюдать',{exact:true}).click();
  await research.getByText('Раз в 6 ч').click();
  await research.getByText('Поиск ниш',{exact:true}).click();
  assert.equal(rivals[0].hours,6);
  await research.getByLabel('Тема, аудитория и пожелания').fill('Проверка');
  await research.getByLabel(/Передать данные конкурентов/).check();
  await research.getByText('Предложить ниши').click();
  await research.getByText('Составить план по нише').click();
  await research.getByRole('heading',{name:'Контент-план с ChatGPT'}).waitFor();
  await page.waitForFunction(()=>document.querySelector('sf-research textarea')?.value.includes('Идея ниши'));
  await research.getByRole('combobox',{name:'Количество дней в плане'}).selectOption({label:'2'});
  await research.getByText('Сформировать план').click();
  await research.getByLabel('Текст поста').first().fill('Изменённый пост');
  await research.getByLabel('Второй день').uncheck();
  assert(await research.evaluate(el=>el.scrollWidth<=el.clientWidth));
  page.once('dialog',d=>d.accept());
  await research.getByText('Сохранить выбранные черновики').click();
  await page.getByText('Изменённый пост',{exact:true}).waitFor();
  console.log('PASS: competitor tracking, niche selection, mobile calendar and draft approval');
  await page.setViewportSize({width:1200,height:840});
  await page.locator('nav').getByText('Сообщества',{exact:true}).click();
  const archive=async()=>{
    await page.getByText('Удалить из приложения',{exact:true}).click();
    const days=dialog.getByLabel('Срок хранения в днях');
    assert.equal(await days.inputValue(),'30');
    await days.fill('7');
    await dialog.getByText('В корзину',{exact:true}).click();
    await page.getByText('Нет активных сообществ.').waitFor();
    await page.locator('.trash').getByText('Восстановить').waitFor();
  };
  await archive();
  await page.locator('.trash').getByText('Восстановить').click();
  await archive();
  await page.setViewportSize({width:320,height:800});
  await page.locator('.trash').getByText('Удалить навсегда').click();
  const purge=dialog.getByRole('button',{name:'Удалить навсегда'});
  assert(await purge.isDisabled());
  await dialog.getByLabel('Введите название сообщества').fill('Demo');
  await purge.click();
  await page.getByText('Удалённых сообществ нет.').waitFor();
  assert(purged);
  console.log('PASS: trash, last group restore and manual purge at 320px');
  console.log('PASS: assistant memory, dialogue and archive at 320px');
  console.log('PASS: analysis request, model, period and saved recommendations at 320px');
  assert.deepEqual(errors, []);
  console.log('PASS: overview metrics, selected date, sync, mobile layout, deletion guards, cancel and confirm');
}
(async()=>{
  const browser = await chromium.launch({channel:'chrome', headless:true});
  try { await verify(browser); } finally { await browser.close(); }
})().catch(error=>{ console.error(error); process.exitCode=1; });
