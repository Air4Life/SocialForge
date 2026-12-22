import {Research} from './research';
import {Component, computed, signal} from '@angular/core';
import {bootstrapApplication} from '@angular/platform-browser';
import {FormsModule} from '@angular/forms';
import {DatePipe, NgTemplateOutlet} from '@angular/common';
import {IconComponent} from './icons';
import {ChatPanel, finishChat} from './chat';
import {ChatError} from './chat-api';
import {Assistant} from './assistant';
import {Growth,GrowthTask,Source} from './growth';
import {Insights} from './insights';
import {Analytics} from './analytics';
import {WritingDialog} from './writing';

class VkRequestError extends Error {
  readonly vkCode:number|null;
  constructor(message:string, vkCode:number|null) { super(message);this.vkCode=vkCode; }
}
interface VkStatus {
  kind:'oauth'|'user'|'service'; connected:boolean; stored:boolean; userId:number|null;
  scope:string; redirect:string|null; problem:string|null; appId:string|null;
}
interface VkGroup {id:number; name:string; members:number|null; photo:string|null; description:string|null}
interface VkDay {date:string; views?:number|null; subscribers?:number|null; reach:number|null; visitors:number|null; subscribed:number|null; unsubscribed:number|null}
interface VkSnapshot {
  group:VkGroup; managed:boolean; groupKey:boolean; updated:string; wallError:string|null; statsError:string|null;
  wallUpdated:string|null; statsUpdated:string|null;
  posts:{id:number; text:string; date:string; views:number|null; likes:number|null; comments:number|null; shares:number|null}[];
  days:VkDay[]; enteredDays:VkDay[]|null; statsKey:boolean; statsGroupKey:boolean;
}
type VkMode = 'manual'|'sync'|'auto';
interface RemovedCommunity {id:string; name:string; vkId:number|null; trashId:string; removedAt:string; purgeAt:string}
interface Community {
  needsReconnect?:boolean;
  vk:VkSnapshot|null; vkMode:VkMode; vkError:string|null; nextSync:string|null;
  id:string; name:string; vkId:number|null; goal:number;
  intervalHours:number; nextCheck:string|null;
}
interface Post {growthId?:string|null;id:string; body:string; plannedAt:string; state:'draft'|'review'|'approved';
  delivery:'none'|'queued'|'sending'|'published'|'failed'|'unknown'; deliveryError:string|null; wallId:number|null}
interface Check {
  id:string; createdAt:string; finishedAt:string|null; scheduled:boolean;
  approved:number|null; waiting:number|null;
}
interface Plan {history?:VkDay[]; community:Community; posts:Post[]; checks:Check[]}
type Filter = 'all' | Post['state'];
type Page = 'growth'|'assistant'|'analytics'|'home'|'groups'|'plan'|'checks'|'settings'|'editor'|'create'|'vk';

@Component({
  selector:'sf-root', imports:[FormsModule, DatePipe, NgTemplateOutlet, IconComponent, ChatPanel, WritingDialog, Analytics, Assistant, Insights, Growth, Research], templateUrl:'./main.html'
})
class Workspace {
  auth = signal(false);
  loading = signal(true);
  busy = signal(false);
  error = signal('');
  trash=signal<RemovedCommunity[]>([]);
  removal=signal<Community|null>(null);
  purgeTarget=signal<RemovedCommunity|null>(null);
  retention=30;
  confirmation='';
  validDays(){return Number.isInteger(this.retention)&&this.retention>=1&&this.retention<=365}
  groups = signal<Community[]>([]);
  plan = signal<Plan|null>(null);
  page = signal<Page>('home');
  menu = signal(false);
  dark = signal(false);
  chatWelcome = signal(false);
  showPassword = false;
  password = '';
  name = '';
  vkId:number|null = null;
  body = '';
  when = '';
  goal = 10000;
  hours = [0,1,6,12,24];
  states = {all:'Все записи', draft:'Черновики', review:'На согласовании', approved:'Одобрено'};
  filters:Filter[] = ['all','draft','review','approved'];
  filter = signal<Filter>('all');
  selectedDay = signal<number|null>(null);
  deleting = signal<Post|null>(null);
  scheduling = signal<Post|null>(null);
  scheduleWhen = '';
  scheduleZone = Intl.DateTimeFormat().resolvedOptions().timeZone;
  editingDay = signal<VkDay|null>(null);
  dailyFields = [
    {key:'reach',label:'Охват'}, {key:'visitors',label:'Посетители'},
    {key:'subscribed',label:'Подписки'}, {key:'unsubscribed',label:'Отписки'}
  ] as const;
  reportDate = signal<string|null>(null);
  // Report dates are Moscow calendar days, independent of the device's scheduling zone.
  moscowToday=computed(()=>new Date(this.now()+3*3600000).toISOString().slice(0,10));
  recentDates=computed(()=>Array.from({length:7},(_,i)=>
    new Date(Date.parse(this.moscowToday())-i*86400000).toISOString().slice(0,10)));
  reports=computed(()=>{
    const plan=this.plan(),vk=plan?.community.vk;
    const map=new Map<string,VkDay>();
    for(const day of [...(vk?.days??[]),...(plan?.history??[])])map.set(day.date.slice(0,10),day);
    return map;
  });
  reportDates=computed(()=>[...new Set([...this.recentDates(),...this.reports().keys()])].sort().reverse());
  report=computed(()=>{
    const dates=this.reportDates(),selected=this.reportDate();
    const manual=this.plan()?.community.vk?.enteredDays??[];
    const findManual=(key:string)=>manual.find(d=>d.date.startsWith(key));
    const date=selected&&dates.includes(selected)?selected:
      dates.find(key=>this.reports().has(key)||findManual(key))??dates[0];
    const official=this.reports().get(date);
    const entered=findManual(date);
    const values:VkDay=official??entered??{date,reach:null,visitors:null,subscribed:null,unsubscribed:null};
    const growth=values.subscribed!=null&&values.unsubscribed!=null?values.subscribed-values.unsubscribed:null;
    return {...values,date,growth,source:official?'vk':entered?'manual':'empty'};
  });
  readonly indicators=[
    {key:'subscribers',label:'Подписчики'}, {key:'views',label:'Просмотры'},
    ...this.dailyFields
  ] as const;
  trendMetric=signal<typeof this.indicators[number]['key']>('reach');
  trendPeriod=signal(7);
  trend=computed(()=>{
    const span=this.trendPeriod();
    const end=Date.parse(this.moscowToday());
    const key=this.trendMetric();
    const days=Array.from({length:span},(_,i)=>{
      const date=new Date(end-(span-1-i)*86400000).toISOString().slice(0,10);
      const value=this.reports().get(date)?.[key]??null;
      const label=date.slice(8)+'.'+date.slice(5,7);
      return {date,value,label,title:label+' · '+(value==null?'нет данных':this.number(value))};
    });
    const max=Math.max(0,...days.map(d=>d.value??0));
    return {days,max,hasValues:days.some(d=>d.value!=null)};
  });
  goalProgress=computed(()=>{
    const c=this.plan()?.community;
    const members=c?.vk?.group.members;
    return c&&members!=null?Math.min(100,members*100/c.goal):null;
  });
  vkStatus = signal<VkStatus|null>(null);
  managed = signal<VkGroup[]|null>(null);
  listRestricted = signal(false);
  linkTarget = '';
  publicId:number|null = null;
  modes:{key:VkMode;label:string}[] = [
    {key:'manual',label:'Вручную'}, {key:'sync',label:'Синхронизация'}, {key:'auto',label:'По расписанию'}
  ];
  source:Source|null=null;
  focusTask='';
  origin:GrowthTask|null=null;
  pageTitles = {growth:'Развитие',assistant:'ИИ-ассистент',analytics:'Аналитика',vk:'ВКонтакте',home:'Обзор',groups:'Сообщества',plan:'Контент-план',checks:'Автоматизация',settings:'Настройки',editor:'Новая публикация',create:'Добавить сообщество'};
  nav: {id:Page; icon:string}[] = [
    {id:'home',icon:'grid'}, {id:'groups',icon:'users'}, {id:'plan',icon:'cal'}, {id:'analytics',icon:'chart'}, {id:'growth',icon:'check'}, {id:'assistant',icon:'dialog'}, {id:'checks',icon:'sliders'}, {id:'vk',icon:'vk'}
  ];
  now = signal(Date.now());
  today = computed(()=>this.midnight(this.now()));
  private midnight(t:number){
    const d=new Date(t);
    return d.setHours(0,0,0,0);
  }
  totals = computed(()=>{
    const list=this.plan()?.posts ?? [];
    const counts={all:list.length,draft:0,review:0,approved:0};
    for(const p of list) counts[p.state]++;
    return counts;
  });
  wallSummary = computed(()=>{
    const posts=this.plan()?.community.vk?.posts ?? [];
    const labels={views:'Просмотры',likes:'Лайки',comments:'Комментарии',shares:'Репосты'};
    return (Object.keys(labels) as (keyof typeof labels)[]).map(key=>{
      let count=0, total=0;
      for(const post of posts){
        const value=post[key];
        if(value!=null){total+=value;count++}
      }
      return {key,label:labels[key],total:count ? total : null,count,size:posts.length};
    });
  });
  rows = computed(()=>{
    const list=this.plan()?.posts ?? [];
    if(this.page()==='home'){
      const pending=list.filter(p=>p.delivery!=='published');
      const issues=pending.filter(p=>this.needsAttention(p)).reverse().slice(0,3);
      const upcoming=pending.filter(p=>!this.needsAttention(p) &&
        (p.delivery==='queued'||p.delivery==='sending'||Date.parse(p.plannedAt)>this.now())).slice(0,4);
      return [...issues,...upcoming];
    }
    return list.filter(p=>(this.filter()==='all'||p.state===this.filter()) &&
      (this.selectedDay()===null||this.midnight(Date.parse(p.plannedAt))===this.selectedDay()));
  });
  chart = computed(()=>{
    const days=Array.from({length:7},(_,i)=>{
      const date=new Date(this.today());
      const t=date.setDate(date.getDate()+i);
      return {t, label:date.toLocaleDateString('ru-RU',{day:'numeric',month:'short'}).replace('.',''),
        draft:0,review:0,approved:0,count:0};
    });
    for(const p of this.plan()?.posts??[]){
      const day=days.find(d=>d.t===this.midnight(Date.parse(p.plannedAt)));
      if(day){day[p.state]++; day.count++;}
    }
    const max=Math.max(1,...days.map(d=>d.count));
    return {days,max,total:days.reduce((x,d)=>x+d.count,0)};
  });
  constructor(){
    try{this.dark.set(localStorage.getItem('sf-theme')==='dark')}catch{}
    const callback=window.location.pathname==='/vk/callback' ? new URLSearchParams(window.location.search) : null;
    const chat=window.location.pathname==='/auth/callback' ? new URLSearchParams(window.location.search) : null;
    if(callback||chat)window.history.replaceState(null,'','/');
    void this.run(async()=>{
      await this.load();
      if(chat){
        try{this.chatWelcome.set((await finishChat(chat)).welcome)}
        finally{this.go('settings')}
      }
      if(callback){
        this.go('vk');
        if(callback.has('error') || !callback.get('code')){
          this.error.set('Вход отменён или отклонён ВК. Проверьте права и адрес возврата.');return;
        }
        await this.request('vk/callback',{code:callback.get('code'),deviceId:callback.get('device_id'),state:callback.get('state')});
        await this.getStatus();
        await this.fetchGroups();
      }
    },!callback&&!chat);
    setInterval(()=>{
      const view=this.plan();
      if(this.auth() && view && !this.busy() && !this.deleting() && !this.scheduling() && !this.editingDay() && !document.hidden){
        this.now.set(Date.now());
        if(view.posts.some(p=>p.delivery==='sending'||(p.delivery==='queued' && Date.parse(p.plannedAt)<=Date.now())) ||
           (view.community.nextSync && Date.parse(view.community.nextSync)<=Date.now()) ||
           view.checks.some(c=>!c.finishedAt) || (view.community.nextCheck &&
          Date.parse(view.community.nextCheck)<=Date.now()))
          void this.run(()=>this.read(view.community.id));
      }
    },5000);
  }
  theme(){
    this.dark.update(x=>!x);
    try{localStorage.setItem('sf-theme',this.dark()?'dark':'light')}catch{}
  }
  savedPlan(){
    const id=this.plan()?.community.id;
    if(id)void this.run(async()=>{await this.read(id);this.showPlan('all')});
  }
  develop(source:Source){
    this.source=source;this.focusTask='';this.go('growth');
  }
  prepare(task:GrowthTask){
    if(task.communityId!==this.plan()?.community.id)return;
    if(this.body.trim()&&!confirm('Заменить несохранённый текст в редакторе?'))return;
    this.body='';this.when='';this.origin=task;
    this.go('editor');
  }
  showTask(id:string){this.focusTask=id;this.source=null;this.go('growth')}
  go(target:Page){
    if(target!=='growth'){this.source=null;this.focusTask=''}
    if(target!=='editor'&&!this.body.trim())this.origin=null;
    if(target!=='settings')this.chatWelcome.set(false);
    this.menu.set(false);this.page.set(target);this.error.set('');
    this.filter.set('all');this.selectedDay.set(null);window.scrollTo(0,0);
  }
  showPlan(filter:Filter, day:number|null=null){
    this.go('plan');this.filter.set(filter);this.selectedDay.set(day);
  }
  period(hours:number){return hours===0?'Только вручную':hours===1?'Каждый час':'Интервал, ч · '+hours}
  number(value:number|null|undefined){return value?.toLocaleString('ru-RU') ?? '—'}

  private async request<T>(path:string, data?:unknown, method:'GET'|'POST'|'DELETE'=data===undefined?'GET':'POST'):Promise<T> {
    const res=await fetch('/api/'+path,method==='GET'?{}:{
      method, headers:{'Content-Type':'application/json','X-SocialForge':'1'},
      body:JSON.stringify(data)
    });
    if(!res.ok){
      if((path.startsWith('vk/')||path==='communities'||path.endsWith('/posts')) && (res.status===400 || res.status===409)){
        const failure=await res.json().catch(()=>null);
        if(failure?.message)throw new VkRequestError(failure.message,failure.vkCode);
      }
      throw new Error(String(res.status));
    }
    return res.headers.get('content-type')?.includes('application/json') ? await res.json() as T : undefined as T;
  }
  private async run(task:()=>Promise<void>, initial=false){
    if(this.busy())return;
    this.busy.set(true); this.error.set('');
    try{ await task(); }
    catch(e){
      const code=e instanceof Error?e.message:'';
      if(code==='401'){
        this.clear();
        if(!initial)this.error.set('Проверьте пароль владельца или войдите заново.');
      } else this.error.set(e instanceof VkRequestError||e instanceof ChatError?e.message:code==='409'?'Конфликт данных. Проверьте VK ID, дату и статус записи.':
        code==='400'?'Проверьте заполнение полей и время публикации.':
        code==='429'?'Слишком много попыток входа. Повторите позже.':'Сервис недоступен. Повторите попытку.');
    } finally { this.busy.set(false); this.loading.set(false); }
  }
  chatExpired(){
    this.clear();this.error.set('Сеанс владельца завершён. Войдите заново.');
  }
  private clear(){
    this.chatWelcome.set(false);
    this.vkStatus.set(null);this.managed.set(null);this.listRestricted.set(false);this.linkTarget='';this.publicId=null;
    this.deleting.set(null);this.scheduling.set(null);this.editingDay.set(null);this.reportDate.set(null);
    this.trash.set([]);this.removal.set(null);this.purgeTarget.set(null);this.confirmation="";
    this.plan.set(null);this.groups.set([]);this.auth.set(false);
    this.body='';this.when='';this.name='';this.vkId=null;this.showPassword=false;this.go('home');
  }
  private async load(id?:string){
    const groups=await this.request<Community[]>('communities');
    this.auth.set(true); this.groups.set(groups);
    if(!groups.length)this.plan.set(null);
    this.trash.set(await this.request<RemovedCommunity[]>('communities/trash'));
    if(groups.length)await this.read(groups.find(g=>g.id===id)?.id??groups[0].id);
    else this.go(this.trash().length?'groups':'create');
    await this.getStatus();
  }
  private async read(id:string){
    const result=await this.request<Plan>('communities/'+id);
    if(this.plan()?.community.id!==id || !result.community.vk)this.reportDate.set(null);
    if(this.origin?.communityId!==id)this.origin=null;
    this.plan.set(result);
    this.groups.update(rows=>rows.map(g=>g.id===id?result.community:g));
    this.now.set(Date.now());
  }
  private async getStatus(){
    this.vkStatus.set(await this.request<VkStatus>('vk/status'));
  }
  statsQuestion(groupId:number){
    return 'Здравствуйте! В SocialForge использую веб-приложение VK ID №'+this.vkStatus()?.appId+
      ' и вход через OAuth с PKCE. При запросе статистики сообщества №'+groupId+
      ' метод partnerStats.getGeneralStatsByPeriod вернул ошибку 1051. Доступен ли этот метод для моего приложения? '+
      'Какие права, тип приложения и способ авторизации нужны для получения дневных отчётов?';
  }
  startVk(){
    if(this.body.trim()&&!confirm('При переходе в ВК несохранённый текст будет потерян. Продолжить?'))return;
    void this.run(async()=>{
      const redirect=this.vkStatus()?.redirect;
      if(!redirect || new URL(redirect).origin!==window.location.origin){
        this.error.set('Откройте SocialForge на том же домене и порту, что и адрес возврата.');return;
      }
      const {url}=await this.request<{url:string}>('vk/start',{});
      window.location.assign(url);
    });
  }
  private async fetchGroups(){
    this.managed.set(null);
    this.listRestricted.set(false);
    try{
      this.managed.set(await this.request<VkGroup[]>('vk/groups',{}));
    }catch(e){
      if(!(e instanceof VkRequestError) || e.vkCode!==1051)throw e;
      this.listRestricted.set(true);
    }
  }
  listVk(){
    void this.run(()=>this.fetchGroups());
  }
  setGroupKey(enabled:boolean){
    const c=this.plan()?.community;
    if(!c?.vk || !c.vkId)return;
    if(!confirm(enabled
      ? 'Проверить ключ группы №'+c.vkId+' и разрешить отправку с подтверждением? Публикаций сейчас не будет.'
      : 'Отключить отправку ключом группы и отменить её очередь? Файл останется на сервере.'))return;
    void this.run(async()=>{
      await this.request('vk/'+c.id+'/key',{vkId:c.vkId,enabled});
      await this.read(c.id);
    });
  }
  connectPage(target=''){
    this.linkTarget=target;
    this.publicId=this.groups().find(g=>g.id===target)?.vkId??null;
    this.go('vk');
  }
  link(vkId:number|null,managed:boolean){
    if(!vkId || this.body.trim()&&!confirm('При открытии группы несохранённый текст будет потерян. Продолжить?'))return;
    const target=this.groups().find(c=>this.linkTarget?c.id===this.linkTarget:c.vkId===vkId);
    if(!confirm('Подключить ВК №'+vkId+(target?' к карточке «'+target.name+'»':' как новое сообщество')+'? Публикации не запускаются.'))return;
    void this.run(async()=>{
      const item=await this.request<{id:string}>('vk/link',{vkId,managed,communityId:target?.id??null});
      this.linkTarget='';this.publicId=null;this.body='';this.when='';
      await this.load(item.id);this.go('vk');
    });
  }
  vkAction(action:'sync'|'mode'|'unlink'|'disconnect',mode?:VkMode){
    const c=this.plan()?.community;
    if(action==='disconnect'&&!confirm('Удалить сохранённый доступ VK ID, отвязать все группы и снять публикации с очереди? Локальный план сохранится.'))return;
    if(action==='unlink'&&!confirm('Отвязать группу и отменить очередь ВК? Номер группы и локальные записи сохранятся.'))return;
    if(action==='mode' && c?.vkMode==='auto' && mode!=='auto' && !confirm('Отменить все отложенные отправки ВК этой группы?'))return;
    void this.run(async()=>{
      await this.request('vk/'+(action==='disconnect'?'':c?.id+'/')+action,{mode});
      if(action==='sync' && c){await this.read(c.id);return}
      if(action==='disconnect'){this.managed.set(null);this.listRestricted.set(false)}
      this.linkTarget='';
      await this.load(c?.id);this.go('vk');
    });
  }
  needsAttention(post:Post){
    return post.delivery==='failed' || post.delivery==='unknown' ||
      (post.state==='approved' && post.delivery==='none' && !!this.plan()?.community.vk && Date.parse(post.plannedAt)<=this.now());
  }
  statusLabel(post:Post){
    if(post.delivery==='queued')return 'В очереди ВК';
    if(post.delivery==='sending')return 'Отправляется';
    if(post.delivery==='published')return 'Опубликовано';
    if(post.delivery==='failed')return 'Ошибка отправки';
    if(post.delivery==='unknown')return 'Проверьте стену';
    return post.state==='draft'?'Черновик':this.states[post.state];
  }
  private localStamp(d:Date){
    return new Date(d.getTime()-d.getTimezoneOffset()*60000).toISOString().slice(0,16);
  }
  planDelivery(post:Post,dialog:HTMLDialogElement){
    const date=new Date(post.plannedAt);
    this.scheduleWhen=date.getTime()>Date.now()?this.localStamp(date):'';
    this.scheduling.set(post);
    dialog.showModal();
  }
  validTime(){
    const date=new Date(this.scheduleWhen);
    return date.getTime()>this.now() && this.localStamp(date)===this.scheduleWhen;
  }
  schedulePost(dialog:HTMLDialogElement){
    const c=this.plan()?.community, post=this.scheduling();
    this.now.set(Date.now());
    if(!c?.vk || !post || !this.validTime() || this.busy())return;
    const plannedAt=new Date(this.scheduleWhen).toISOString();
    dialog.close();
    void this.run(async()=>{
      await this.request('vk/'+c.id+'/posts/'+post.id,{action:'queue',vkId:c.vkId,plannedAt,expectedDelivery:post.delivery});
      await this.read(c.id);
    });
  }
  editDay(dialog:HTMLDialogElement){
    const {date,reach,visitors,subscribed,unsubscribed}=this.report();
    this.editingDay.set({date,reach,visitors,subscribed,unsubscribed});
    dialog.showModal();
  }
  saveDay(dialog:HTMLDialogElement){
    const c=this.plan()?.community, entry=this.editingDay();
    if(!c?.vk || !entry || this.busy())return;
    dialog.close();
    void this.run(async()=>{
      await this.request('vk/'+c.id+'/days',{...entry,vkId:c.vkId});
      this.reportDate.set(entry.date);
      await this.read(c.id);
    });
  }
  send(post:Post,action:'publish'|'cancel'){
    const c=this.plan()?.community;
    if(!c?.vk || !c.vkId)return;
    const question=action==='cancel'?'Отменить отправку':'Опубликовать сейчас';
    if(!confirm(question+' в «'+c.vk.group.name+'» (vk.com/club'+c.vkId+')?\n\n'+post.body))return;
    void this.run(async()=>{
      await this.request('vk/'+c.id+'/posts/'+post.id,{action,vkId:c.vkId});
      await this.read(c.id);
    });
  }
  login(){
    const password=this.password;this.password='';
    void this.run(async()=>{await this.request('login',{password});await this.load()});
  }
  logout(){void this.run(async()=>{await this.request('logout',{});this.clear()})}
  add(){
    void this.run(async()=>{
      if(this.body.trim()&&!confirm('Открыть новую группу и очистить несохранённый текст?'))return;
      const entry=await this.request<Community>('communities',{name:this.name,vkId:this.vkId,goal:this.goal});
      this.name='';this.vkId=null;this.goal=10000;this.body='';this.when='';
      await this.load(entry.id);this.go('home');
    });
  }
  refreshTrash(){
    void this.run(async()=>this.trash.set(await this.request<RemovedCommunity[]>('communities/trash')));
  }
  removeGroup(dialog:HTMLDialogElement){
    const c=this.removal();
    if(!c||!this.validDays())return;
    dialog.close();
    void this.run(async()=>{
      const active=this.plan()?.community.id;
      await this.request('communities/'+c.id+'/trash',{days:this.retention});
      if(active===c.id){
        this.plan.set(null);this.body='';this.when='';this.reportDate.set(null);
      }
      this.managed.set(null);this.linkTarget='';this.publicId=null;
      this.groups.update(rows=>rows.filter(g=>g.id!==c.id));
      await this.load(active);
      this.go('groups');
    });
  }
  trashAction(c:RemovedCommunity,action:'restore'|'purge'){
    if(action==='purge' && this.confirmation!==c.name)return;
    const name=action==='purge'?this.confirmation:undefined;
    void this.run(async()=>{
      const active=this.plan()?.community.id;
      try{
        await this.request('communities/'+c.id+'/'+action,{trashId:c.trashId,name});
      }catch(e){
        if(!(e instanceof Error)||e.message!=='409')throw e;
        await this.load(active);
        this.go('groups');
        this.error.set('Состояние корзины изменилось. Проверьте обновлённый список.');
        return;
      }
      this.trash.update(list=>list.filter(t=>t.id!==c.id));
      await this.load(active);
      this.go('groups');
    });
  }
  open(id:string){
    void this.run(async()=>{
      if(this.plan()?.community.id!==id){
        if(this.body.trim()&&!confirm('Переключить группу и очистить несохранённый текст?'))return;
        this.body='';this.when='';
      }
      await this.read(id);this.go('home');
    });
  }
  changeRefresh(){
    const id=this.plan()?.community.id;
    if(id)void this.run(()=>this.read(id));
  }
  change(action:string,data:unknown={}){
    const id=this.plan()?.community.id;
    if(!id)return;
    void this.run(async()=>{
      await this.request('communities/'+id+'/'+action,data);
      if(action==='posts'){this.origin=null;this.body='';this.when='';this.showPlan('all')}
      await this.read(id);
    });
  }
  canDelete(post:Post){
    return post.wallId==null && (post.delivery==='none'||post.delivery==='failed'||post.delivery==='queued');
  }
  deletePost(dialog:HTMLDialogElement){
    const id=this.plan()?.community.id, post=this.deleting();
    if(!id || !post || !this.canDelete(post) || this.busy())return;
    dialog.close();
    void this.run(async()=>{
      const expected=new URLSearchParams({state:post.state,delivery:post.delivery});
      try {
        await this.request('communities/'+id+'/posts/'+post.id+'?'+expected,undefined,'DELETE');
      } catch(e){
        if(!(e instanceof Error) || (e.message!=='404' && e.message!=='409'))throw e;
        await this.read(id);
        this.error.set(e.message==='404' ? 'Запись уже удалена. План обновлён.' :
          'Статус записи изменился. Удаление отменено. Проверьте обновлённый план.');
        return;
      }
      await this.read(id);
    });
  }
  draft(){
    if(!this.when||Date.parse(this.when)<=Date.now()){
      this.error.set('Выберите будущее время.');return;
    }
    this.change('posts',{growthId:this.origin?.id,body:this.body,plannedAt:new Date(this.when).toISOString()});
  }
}
bootstrapApplication(Workspace).catch(console.error);
