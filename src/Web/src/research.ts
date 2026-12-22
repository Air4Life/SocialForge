import {Component,input,output,signal} from '@angular/core';
import {FormsModule} from '@angular/forms';
import {DatePipe} from '@angular/common';
import {aiRequest,ChatError,ChatStatus,chatRequest,Model} from './chat-api';
import {writingRequest} from './writing';

interface Candidate {id:number;name:string}
interface Sample {id:number;text:string;date:string;views:number|null;likes:number|null;comments:number|null;shares:number|null}
interface Rival {
  vkId:number;name:string;members:number|null;previousMembers:number|null;previousAt:string|null;
  updated:string;hours:number;next:string|null;error:string|null;posts:Sample[];
}
interface Niche {topic:string;audience:string;evidence:string;test:string}
interface Item {topic:string;body:string}
interface Result {
  id:string;kind:'calendar'|'niches';created:string;model:string;brief:string;start:string;
  posts:Item[];niches:Niche[];importedAt:string|null;
}
function localDay(offset:number){
  const d=new Date();d.setDate(d.getDate()+offset);
  return new Date(d.getTime()-d.getTimezoneOffset()*60000).toISOString().slice(0,10);
}
function slot(start:string,i:number,hour:string){
  return new Date(Date.parse(start)+i*86400000).toISOString().slice(0,10)+'T'+hour;
}

@Component({selector:'sf-research',imports:[FormsModule,DatePipe],templateUrl:'./research.html',styleUrl:'./research.css'})
export class Research {
  group=input.required<string>();
  expired=output<void>();
  saved=output<void>();
  tab=signal('tasks');
  tabs=[['tasks','Задачи'],['rivals','Конкуренты'],['niches','Поиск ниш'],['calendar','План с ИИ']];
  rivals=signal<Rival[]>([]);
  found=signal<Candidate[]|null>(null);
  models=signal<Model[]>([]);
  history=signal<Result[]>([]);
  result=signal<Result|null>(null);
  error=signal('');
  busy=signal(false);
  query='';
  vkId:number|null=null;
  model='';
  profile='';
  brief='';
  includeMemory=true;
  includeRivals=false;
  count=3;
  start=localDay(1);
  today=localDay(0);
  hour='12:00';
  drafts:(Item&{when:string;keep:boolean})[]=[];
  private controller=new AbortController();
  ngOnDestroy(){this.controller.abort()}
  private path(){return 'vk/'+this.group()+'/rivals'}
  private ai(){return 'research/'+this.group()}
  private async run(work:(s:AbortSignal)=>Promise<void>){
    if(this.busy())return;
    this.busy.set(true);this.error.set('');
    const s=this.controller.signal;
    try{await work(s)}
    catch(e){
      if(s.aborted)return;
      if(e instanceof Error&&e.message==='401'){this.expired.emit();return}
      this.error.set(e instanceof ChatError?e.message+' '+e.diagnostic:'Не удалось получить данные. Попробуйте ещё раз.');
    }finally{if(!s.aborted)this.busy.set(false)}
  }
  private async list(s:AbortSignal){this.rivals.set(await aiRequest<Rival[]>(this.path(),undefined,s))}
  private leave(){
    const r=this.result();
    return !r||!!r.importedAt||!this.drafts.some((d,i)=>!d.keep||d.body!==r.posts[i].body||d.when!==slot(r.start,i,this.hour))
      ||confirm('Изменения в предпросмотре не сохранятся. Продолжить?');
  }
  open(tab:string){
    if(this.busy()||!this.leave())return;
    this.tab.set(tab);this.error.set('');this.result.set(null);this.drafts=[];
    if(tab==='tasks')return;
    void this.run(async s=>{
      await this.list(s);
      if(tab==='rivals')return;
      this.history.set(await chatRequest<Result[]>(this.ai(),undefined,s));
      this.models.set([]);this.model='';this.profile='';
      const status=await chatRequest<ChatStatus>('status',undefined,s);
      const active=status.profiles.find(p=>p.active&&p.enabled);
      if(!active)return;
      const models=await chatRequest<Model[]>('models',{profile:active.id},s);
      const preferred=(await writingRequest(this.group(),s)).settings.defaultModel;
      this.models.set(models);this.profile=active.id;
      this.model=models.find(m=>m.slug===preferred)?.slug??models[0]?.slug??'';
    });
  }
  watched(id:number){return this.rivals().some(r=>r.vkId===id)}
  search(){
    this.found.set(null);
    void this.run(async s=>this.found.set(await aiRequest<Candidate[]>(this.path()+'/search',{query:this.query},s)));
  }
  change(action:string,vkId:number|null,hours=0){
    if(!vkId||this.busy())return;
    if(action==='remove'&&!confirm('Убрать группу из мониторинга и удалить сохранённую копию стены? Архив запросов ИИ останется.'))return;
    void this.run(async s=>{
      await aiRequest(this.path(),{action,vkId,hours},s);
      this.vkId=null;
      await this.list(s);
    });
  }
  choose(n:Niche){
    this.brief=[n.topic,n.audience,n.test].join('. ').slice(0,700);
    this.open('calendar');
  }
  show(r:Result){
    this.result.set(r);
    this.drafts=r.posts.map((p,i)=>({...p,keep:true,when:slot(r.start,i,this.hour||'12:00')}));
  }
  archive(r:Result){
    if(!this.leave())return;
    this.tab.set(r.kind);this.brief=r.brief;this.show(r);
  }
  generate(){
    if(!this.leave())return;
    const kind=this.tab();
    void this.run(async s=>{
      const r=await chatRequest<Result>(this.ai()+'/generate/'+kind,{
        profile:this.profile,model:this.model,brief:this.brief.trim(),count:kind==='calendar'?this.count:3,
        start:kind==='calendar'?this.start:this.today,includeMemory:this.includeMemory,includeRivals:this.includeRivals
      },s);
      this.history.update(rows=>[r,...rows].slice(0,15));this.show(r);
    });
  }
  save(){
    const r=this.result();
    const selected=this.drafts.filter(x=>x.keep);
    if(!r||r.importedAt||!selected.length)return;
    if(selected.some(p=>!p.body.trim()||!p.when||!(Date.parse(p.when)>Date.now()))){
      this.error.set('Заполните текст и укажите будущее время для каждой выбранной записи.');return;
    }
    if(!confirm('Сохранить черновики ('+selected.length+')? Повторный импорт этой подборки будет закрыт. Публикация не запускается.'))return;
    void this.run(async s=>{
      await chatRequest(this.ai()+'/save',{id:r.id,posts:selected.map(p=>({body:p.body,plannedAt:new Date(p.when).toISOString()}))},s);
      if(!s.aborted)this.saved.emit();
    });
  }
  clear(){
    if(!confirm('Удалить историю поиска ниш и генерации планов этой группы? Черновики в плане останутся.'))return;
    void this.run(async s=>{
      await chatRequest(this.ai()+'/clear',{},s);
      this.history.set([]);this.result.set(null);this.drafts=[];
    });
  }
}
