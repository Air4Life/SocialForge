import type {Source} from './growth';
import {Component,computed,effect,input,output,signal} from '@angular/core';
import {Markdown} from './markdown';
import {ContextOptions} from './context-options';
import {FormsModule} from '@angular/forms';
import {DatePipe} from '@angular/common';
import {ChatError,ChatStatus,Model,chatRequest} from './chat-api';
import {writingRequest} from './writing';

interface Insight {
  id:string; created:string; start:string; end:string; compared:boolean; model:string;
  findings:string; actions:string[]; ideas:string[]; forecast:string; done:number;
}

@Component({
  selector:'sf-insights',imports:[FormsModule,DatePipe,Markdown,ContextOptions],templateUrl:'./insights.html',styleUrl:'./insights.css'
})
export class Insights {
  group=input.required<string>();
  range=input.required<{from:string;to:string;title:string}>();
  available=input.required<boolean>();
  compare=input.required<boolean>();
  develop=output<Source>();
  expired=output<void>();
  open=signal(false);
  busy=signal(false);
  generating=signal(false);
  error=signal('');
  history=signal<Insight[]>([]);
  selected=signal('');
  current=computed(()=>this.history().find(i=>i.id===this.selected())??this.history()[0]);
  models=signal<Model[]>([]);
  learn=true;
  useContext=true;
  useGroup=true;
  includePlan=false;
  profile='';
  model='';
  private controller=new AbortController();
  constructor(){
    effect(cleanup=>{
      this.group();
      this.controller=new AbortController();
      cleanup(()=>this.controller.abort());
      this.history.set([]);this.selected.set('');this.models.set([]);this.open.set(false);
      this.error.set('');this.busy.set(false);this.generating.set(false);
      this.profile='';this.model='';this.useGroup=true;this.includePlan=false;this.learn=true;this.useContext=true;
    });
  }
  private path(){return 'insights/'+this.group()}
  private async run(work:(signal:AbortSignal)=>Promise<void>){
    if(this.busy())return;
    this.error.set('');this.busy.set(true);
    const signal=this.controller.signal;
    try{await work(signal)}
    catch(e){
      if(signal.aborted)return;
      if(e instanceof Error&&e.message==='401'){this.expired.emit();return}
      this.error.set(e instanceof ChatError?e.message+' '+e.diagnostic:'Не удалось связаться с SocialForge.');
    }finally{if(!signal.aborted){this.busy.set(false);this.generating.set(false)}}
  }
  toggle(){
    this.open.update(x=>!x);
    if(!this.open())return;
    void this.run(async signal=>{
      this.models.set([]);
      this.history.set(await chatRequest<Insight[]>(this.path(),undefined,signal));
      const status=await chatRequest<ChatStatus>('status',undefined,signal);
      const active=status.profiles.find(p=>p.active&&p.enabled);
      if(!active)return;
      this.profile=active.id;
      const models=await chatRequest<Model[]>('models',{profile:active.id},signal);
      const saved=(await writingRequest(this.group(),signal)).settings.defaultModel;
      this.model=models.find(m=>m.slug===saved)?.slug??models[0]?.slug??'';
      this.models.set(models);
    });
  }
  analyze(){
    if(!this.model)return;
    void this.run(async signal=>{
      this.generating.set(true);
      const {from:start,to:end}=this.range();
      const row=await chatRequest<Insight>(this.path(),{
        profile:this.profile,model:this.model,start,end,compare:this.compare(),useContext:this.useContext,
        useGroup:this.useGroup,includePlan:this.includePlan,learn:this.learn&&this.available()
      },signal);
      this.history.update(items=>[row,...items].slice(0,30));
      this.selected.set(row.id);
    });
  }
  checked(row:Insight,i:number){return !!(row.done&(1<<i))}
  mark(row:Insight,index:number){
    if(this.checked(row,index)&&!confirm('Снять отметку? Если есть задача, её проверка и результаты будут сброшены.'))return;
    void this.run(async signal=>{
      const updated=await chatRequest<Insight>(this.path()+'/'+row.id,{index,completed:!this.checked(row,index)},signal);
      this.history.update(list=>list.map(r=>r.id===row.id?updated:r));
    });
  }
}
