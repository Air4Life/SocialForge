import {Component,effect,untracked,input,output,signal} from '@angular/core';
import {FormsModule} from '@angular/forms';
import {DatePipe} from '@angular/common';
import {ChatError,ChatStatus,Model,chatRequest} from './chat-api';
import {writingRequest} from './writing';

interface Turn {
  id:string; created:string; label:string; model:string; instructions:string; payload:string;
  answer:string; invalid:boolean; insightId:string|null;
}
interface HistoryPage {memory:string; items:Turn[]; more:boolean}

@Component({
  selector:'sf-assistant',imports:[FormsModule,DatePipe],templateUrl:'./assistant.html',styleUrl:'./assistant.css'
})
export class Assistant {
  group=input.required<string>();
  expired=output<void>();
  topics=[['analytics','Аналитика'],['content','Контент'],['growth','Развитие'],['media','Медиа']];
  topic='analytics';
  turns=signal<Turn[]>([]);
  models=signal<Model[]>([]);
  busy=signal(false);
  error=signal('');
  info=signal('');
  memory='';
  saved='';
  more=false;
  message='';
  profile='';
  model='';
  private controller=new AbortController();

  constructor(){
    effect(cleanup=>{
      const group=this.group();
      const controller=this.controller=new AbortController();
      cleanup(()=>controller.abort());
      this.topic='analytics';
      this.memory=this.saved=this.message=this.profile=this.model='';
      this.turns.set([]);this.models.set([]);this.busy.set(false);this.more=false;
      untracked(()=>this.run(async signal=>{
        await this.history('analytics',false,signal,true);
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
    this.turns.update(list=>append?[...list,...page.items]:page.items);
  }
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
      const turn=await chatRequest<Turn>(this.path()+this.topic+'/send',{profile:this.profile,model:this.model,message},signal);
      if(signal.aborted)return;
      this.turns.update(list=>[turn,...list]);this.message='';
    });
  }
  clear(){
    if(!confirm('Удалить всю историю этой темы? Память группы и отчёты в «Аналитике» останутся.'))return;
    void this.run(async signal=>{
      await chatRequest(this.path()+this.topic+'/clear',{},signal);
      if(!signal.aborted){this.turns.set([]);this.more=false}
    });
  }
  readable(value:string){
    try{return JSON.stringify(JSON.parse(value),null,2)}catch{return value}
  }
}
