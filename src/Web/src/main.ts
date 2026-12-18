import {Component, signal} from '@angular/core';
import {bootstrapApplication} from '@angular/platform-browser';
import {FormsModule} from '@angular/forms';
import {DatePipe} from '@angular/common';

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

@Component({
  selector:'sf-root', imports:[FormsModule, DatePipe], templateUrl:'./main.html'
})
class Workspace {
  auth = signal(false);
  loading = signal(true);
  busy = signal(false);
  error = signal('');
  groups = signal<Community[]>([]);
  plan = signal<Plan|null>(null);
  adding = signal(false);
  password = '';
  name = '';
  vkId:number|null = null;
  body = '';
  when = '';
  goal = 10000;
  hours = [0,1,6,12,24];
  states = {draft:'Черновик', review:'На согласовании', approved:'Одобрено'};

  constructor(){
    void this.run(async()=>{ await this.load(); },true);
    setInterval(()=>{
      const view=this.plan();
      if(this.auth() && view && !this.busy() && !document.hidden &&
        (view.checks.some(c=>!c.finishedAt) || (view.community.nextCheck &&
        Date.parse(view.community.nextCheck)<=Date.now())))
        void this.run(()=>this.read(view.community.id));
    },5000);
  }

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
    this.body='';this.when='';this.name='';this.vkId=null;this.adding.set(false);
  }
  private async load(id?:string){
    const groups=await this.request<Community[]>('communities');
    this.auth.set(true); this.groups.set(groups);
    if(groups.length)await this.read(id||groups[0].id);
    else this.adding.set(true);
  }
  private async read(id:string){
    this.plan.set(await this.request<Plan>('communities/'+id));
  }
  login(){
    const password=this.password;this.password='';
    void this.run(async()=>{await this.request('login',{password});await this.load()});
  }
  logout(){void this.run(async()=>{await this.request('logout',{});this.clear()})}
  add(){
    void this.run(async()=>{
      const entry=await this.request<Community>('communities',{name:this.name,vkId:this.vkId,goal:this.goal});
      this.name='';this.vkId=null;this.goal=10000;this.body='';this.when='';
      this.adding.set(false);await this.load(entry.id);
    });
  }
  open(id:string){
    void this.run(async()=>{
      if(this.plan()?.community.id!==id){
        if(this.body.trim()&&!confirm('Переключить группу и очистить несохранённый текст?'))return;
        this.body='';this.when='';
      }
      this.adding.set(false);await this.read(id);
    });
  }
  change(action:string,data:unknown={}){
    const id=this.plan()?.community.id;
    if(!id)return;
    void this.run(async()=>{
      await this.request('communities/'+id+'/'+action,data);
      if(action==='posts'){this.body='';this.when=''}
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
