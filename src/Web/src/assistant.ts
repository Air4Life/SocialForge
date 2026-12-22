import type {Source} from './growth';
import {Component,effect,untracked,input,output,signal} from '@angular/core';
import {Markdown} from './markdown';
import {ContextOptions} from './context-options';
import {FormsModule} from '@angular/forms';
import {DatePipe} from '@angular/common';
import {ChatError,ChatStatus,Model,chatRequest} from './chat-api';
import {writingRequest} from './writing';

interface Report {id:string;findings:string;actions:string[];ideas:string[];forecast:string;done:number}
interface Learning {id:string;created:string;start:string;end:string;evidence:string;hypothesis:string;edited:boolean;revision:string}
interface Knowledge {
  goal:number;items:Learning[];more:boolean;
  profile:{name:string;description:string;topic:string;audience:string;tone:string;style:string;restrictions:string;
    subscribers:number|null;wall:unknown[];planned:unknown[];postTextEnabled:boolean};
}
interface Turn {
  report?:Report;
  id:string; created:string; label:string; model:string; instructions:string; payload:string;
  answer:string; invalid:boolean; insightId:string|null;
}
interface HistoryPage {memory:string; items:Turn[]; more:boolean;reports:Report[]}

@Component({
  selector:'sf-assistant',imports:[FormsModule,DatePipe,Markdown,ContextOptions],templateUrl:'./assistant.html',styleUrl:'./assistant.css'
})
export class Assistant {
  group=input.required<string>();
  develop=output<Source>();
  expired=output<void>();
  topics=[['analytics','Аналитика'],['content','Контент'],['growth','Развитие'],['media','Медиа']];
  topic='analytics';
  turns=signal<Turn[]>([]);
  models=signal<Model[]>([]);
  busy=signal(false);
  error=signal('');
  info=signal('');
  knowledge=signal<Knowledge|null>(null);
  editing='';
  correction='';
  selected=signal<Turn|null>(null);
  memory='';
  saved='';
  more=false;
  message='';
  useGroup=true;
  includePlan=false;
  profile='';
  model='';
  private controller=new AbortController();

  constructor(){
    effect(cleanup=>{
      const group=this.group();
      const controller=this.controller=new AbortController();
      cleanup(()=>controller.abort());
      this.topic='analytics';this.useGroup=true;this.includePlan=false;
      this.knowledge.set(null);this.editing=this.correction='';this.selected.set(null);
      this.memory=this.saved=this.message=this.profile=this.model='';
      this.turns.set([]);this.models.set([]);this.busy.set(false);this.more=false;
      untracked(()=>this.run(async signal=>{
        await this.history('analytics',false,signal,true);
        await this.fetchKnowledge(signal);
        const status=await chatRequest<ChatStatus>('status',undefined,signal);
        const active=status.profiles.find(p=>p.active&&p.enabled);
        if(!active||signal.aborted)return;
        const models=await chatRequest<Model[]>('models',{profile:active.id},signal);
        const saved=(await writingRequest(group,signal)).settings.defaultModel;
        if(signal.aborted)return;
        this.profile=active.id;
        this.model=models.find(m=>m.slug===saved)?.slug??models[0]?.slug??'';
        this.models.set(models);
      }));
    });
  }
  private path(){return 'assistant/'+this.group()+'/'}
  private async run(work:(signal:AbortSignal)=>Promise<void>){
    if(this.busy())return;
    this.error.set('');this.info.set('');this.busy.set(true);
    const signal=this.controller.signal;
    try{await work(signal)}
    catch(e){
      if(signal.aborted)return;
      if(e instanceof Error&&e.message==='401'){this.expired.emit();return}
      this.error.set(e instanceof ChatError?e.message+' '+e.diagnostic:'Не удалось связаться с SocialForge.');
    }finally{if(!signal.aborted)this.busy.set(false)}
  }
  private async history(topic:string,append:boolean,signal:AbortSignal,initial=false){
    const page=await chatRequest<HistoryPage>(this.path()+topic+'?offset='+(append?this.turns().length:0),undefined,signal);
    if(signal.aborted)return;
    if(initial)this.saved=this.memory=page.memory;
    this.topic=topic;this.more=page.more;
    const items=page.items.reverse().map(t=>({...t,report:page.reports?.find(r=>r.id===t.insightId)}));
    this.turns.update(list=>append?[...items,...list]:items);
    if(!append)this.selected.set(null);
  }
  private async fetchKnowledge(signal:AbortSignal,append=false){
    const previous=append?this.knowledge()?.items??[]:[];
    const page=await chatRequest<Knowledge>(this.path()+'knowledge?offset='+previous.length,undefined,signal);
    if(signal.aborted)return;
    this.knowledge.set({...page,items:[...previous,...page.items]});
    this.editing='';
  }
  refresh(append=false){void this.run(signal=>this.fetchKnowledge(signal,append))}
  changeNote(n:Learning,action:'edit'|'delete'){
    if(action==='delete'&&!confirm('Удалить наблюдение из памяти? Исходный отчёт останется в истории.'))return;
    void this.run(async signal=>{
      const text=this.correction.trim();
      const {revision}=await chatRequest<{revision:string}>(this.path()+'knowledge/'+n.id+'/'+action,
        {revision:n.revision,text:action==='edit'?text:undefined},signal);
      if(signal.aborted)return;
      this.knowledge.update(k=>k&&({...k,items:action==='delete'?k.items.filter(x=>x.id!==n.id):
        k.items.map(x=>x.id===n.id?{...x,edited:true,hypothesis:text,revision}:x)}));
      this.editing='';
    });
  }
  done(r:Report,i:number){return !!(r.done&(1<<i))}
  open(topic:string,append=false){
    if(topic!==this.topic&&this.message.trim()&&!confirm('Удалить неотправленное сообщение?'))return;
    void this.run(async signal=>{
      const changed=topic!==this.topic;
      await this.history(topic,append,signal);
      if(changed&&!signal.aborted)this.message='';
    });
  }
  save(value:string,command=false){
    if(value.length>4000){this.error.set('Память ограничена 4000 символами.');return}
    if(!value.trim()&&this.saved&&!confirm('Очистить память группы? История диалогов останется.'))return;
    void this.run(async signal=>{
      const result=await chatRequest<{memory:string}>(this.path()+'memory',{value,original:this.saved},signal);
      if(signal.aborted)return;
      this.saved=this.memory=result.memory;
      if(command)this.message='';
      this.info.set('Память группы обновлена.');
    });
  }
  note(){return /^запомни[\s,:]+(.+)$/isu.exec(this.message.trim())?.[1]?.trim()}
  send(){
    const message=this.message.trim();
    if(!message||this.saved!==this.memory)return;
    const note=this.note();
    if(note){this.save([this.saved,note].filter(Boolean).join('\n'),true);return}
    if(!this.model)return;
    void this.run(async signal=>{
      const turn=await chatRequest<Turn>(this.path()+this.topic+'/send',{profile:this.profile,model:this.model,message,
        report:this.selected()?.insightId,useGroup:this.useGroup,includePlan:this.includePlan},signal);
      if(signal.aborted)return;
      this.turns.update(list=>[...list,turn]);this.message='';this.selected.set(null);
      requestAnimationFrame(()=>document.getElementById('last-answer')?.scrollIntoView({block:'start'}));
    });
  }
  clear(){
    if(!confirm('Удалить всю историю этой темы? Память группы, наблюдения и отчёты в «Аналитике» останутся.'))return;
    void this.run(async signal=>{
      await chatRequest(this.path()+this.topic+'/clear',{},signal);
      if(!signal.aborted){this.turns.set([]);this.selected.set(null);this.more=false}
    });
  }
  readable(value:string){
    try{return JSON.stringify(JSON.parse(value),null,2)}catch{return value}
  }
}
