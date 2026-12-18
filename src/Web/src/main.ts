import {Component, computed, signal} from '@angular/core';
import {bootstrapApplication} from '@angular/platform-browser';
import {FormsModule} from '@angular/forms';
import {DatePipe} from '@angular/common';
import {IconComponent} from './icons';

interface Community {
  id:string; name:string; vkId:number|null; goal:number;
  intervalHours:number; nextCheck:string|null;
}
interface Post {id:string; body:string; plannedAt:string; state:'draft'|'review'|'approved'}
interface Check {
  id:string; createdAt:string; finishedAt:string|null; scheduled:boolean;
  approved:number|null; waiting:number|null;
}
interface Plan {community:Community; posts:Post[]; checks:Check[]}
type Filter = 'all' | Post['state'];
type Page = 'home'|'groups'|'plan'|'checks'|'settings'|'editor'|'create';

@Component({
  selector:'sf-root', imports:[FormsModule, DatePipe, IconComponent], templateUrl:'./main.html'
})
class Workspace {
  auth = signal(false);
  loading = signal(true);
  busy = signal(false);
  error = signal('');
  groups = signal<Community[]>([]);
  plan = signal<Plan|null>(null);
  page = signal<Page>('home');
  menu = signal(false);
  dark = signal(false);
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
  pageTitles = {home:'Обзор',groups:'Сообщества',plan:'Контент-план',checks:'Автоматизация',settings:'Настройки',editor:'Новая публикация',create:'Добавить сообщество'};
  nav: {id:Page; icon:string}[] = [
    {id:'home',icon:'grid'}, {id:'groups',icon:'users'}, {id:'plan',icon:'cal'}, {id:'checks',icon:'sliders'}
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
  rows = computed(()=>{
    const list=this.plan()?.posts ?? [];
    if(this.page()==='home') return list.filter(p=>Date.parse(p.plannedAt)>=this.now()).slice(0,4);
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
    void this.run(()=>this.load(),true);
    setInterval(()=>{
      const view=this.plan();
      if(this.auth() && view && !this.busy() && !document.hidden){
        this.now.set(Date.now());
        if(view.checks.some(c=>!c.finishedAt) || (view.community.nextCheck &&
          Date.parse(view.community.nextCheck)<=Date.now()))
          void this.run(()=>this.read(view.community.id));
      }
    },5000);
  }
  theme(){
    this.dark.update(x=>!x);
    try{localStorage.setItem('sf-theme',this.dark()?'dark':'light')}catch{}
  }
  go(target:Page){
    this.menu.set(false);this.page.set(target);this.error.set('');
    this.filter.set('all');this.selectedDay.set(null);window.scrollTo(0,0);
  }
  showPlan(filter:Filter, day:number|null=null){
    this.go('plan');this.filter.set(filter);this.selectedDay.set(day);
  }
  period(hours:number){return hours===0?'Только вручную':hours===1?'Каждый час':'Интервал, ч · '+hours}
  number(value:number){return value.toLocaleString('ru-RU')}

  private async request<T>(path:string, data?:unknown):Promise<T> {
    const res=await fetch('/api/'+path,data===undefined?{}:{
      method:'POST', headers:{'Content-Type':'application/json','X-SocialForge':'1'},
      body:JSON.stringify(data)
    });
    if(!res.ok)throw new Error(String(res.status));
    return res.status===204?undefined as T:await res.json() as T;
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
      } else this.error.set(code==='409'?'Конфликт данных. Проверьте VK ID, дату и статус записи.':
        code==='400'?'Проверьте заполнение полей и время публикации.':
        code==='429'?'Слишком много попыток входа. Повторите позже.':'Сервис недоступен. Повторите попытку.');
    } finally { this.busy.set(false); this.loading.set(false); }
  }
  private clear(){
    this.plan.set(null);this.groups.set([]);this.auth.set(false);
    this.body='';this.when='';this.name='';this.vkId=null;this.showPassword=false;this.go('home');
  }
  private async load(id?:string){
    const groups=await this.request<Community[]>('communities');
    this.auth.set(true); this.groups.set(groups);
    if(groups.length)await this.read(id||groups[0].id);
    else this.go('create');
  }
  private async read(id:string){
    const result=await this.request<Plan>('communities/'+id);
    this.plan.set(result);
    this.groups.update(rows=>rows.map(g=>g.id===id?result.community:g));
    this.now.set(Date.now());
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
      if(action==='posts'){this.body='';this.when='';this.showPlan('all')}
      await this.read(id);
    });
  }
  draft(){
    if(!this.when||Date.parse(this.when)<=Date.now()){
      this.error.set('Выберите будущее время.');return;
    }
    this.change('posts',{body:this.body,plannedAt:new Date(this.when).toISOString()});
  }
}
bootstrapApplication(Workspace).catch(console.error);
