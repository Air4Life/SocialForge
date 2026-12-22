import {Component,computed,input,output,signal} from '@angular/core';
import {DatePipe} from '@angular/common';
import {FormsModule} from '@angular/forms';
import {aiRequest,ChatError} from './chat-api';

export interface Source {reportId:string;kind:'action'|'idea';position:number;title:string;completedAlready?:boolean}
const metrics={reach:'Средний охват',viral:'Средний виральный охват',visitors:'Посетители в день',
  views:'Просмотры за период',subscriptions:'Подписки за период',net:'Чистый прирост за период'};
const states={planned:'Запланировано',working:'В работе',done:'Выполнено',rejected:'Отклонено'};
export interface GrowthTask extends Source {
  id:string;communityId:string;created:string;due:string;state:keyof typeof states;metric:keyof typeof metrics;
  target:number|null;days:number;completed:string|null;before:number|null;after:number|null;
  beforeCount:number;afterCount:number;checked:string|null;revision:string;
}
const shift=(day:string,n:number)=>new Date(Date.parse(day)+n*86400000).toISOString().slice(0,10);

@Component({selector:'sf-growth',imports:[FormsModule,DatePipe],templateUrl:'./growth.html',styleUrl:'./growth.css'})
export class Growth {
  group=input.required<string>();
  today=input.required<string>();
  source=input<Source|null>(null);
  focus=input('');
  posts=input.required<{growthId?:string|null;body:string;plannedAt:string;delivery:string;state:string}[]>();
  expired=output<void>();
  draft=output<GrowthTask>();
  plan=output<void>();
  analytics=output<void>();
  rows=signal<GrowthTask[]>([]);
  metrics=metrics;
  states=states;
  options=Object.entries(metrics);
  due='';
  days=7;
  target:number|null=null;
  metric='reach';
  busy=signal(false);
  loaded=signal(false);
  error=signal('');
  closed=signal(false);
  filter=signal('all');
  shift=shift;
  private controller=new AbortController();
  match=computed(()=>{
    const s=this.source();
    return this.rows().find(t=>t.id===this.focus()||(s&&s.reportId===t.reportId&&s.kind===t.kind&&s.position===t.position));
  });
  visible=computed(()=>{
    const top=this.match();
    const list=this.rows().filter(t=>this.filter()==='all'||(this.filter()==='open'?this.active(t):t.state===this.filter()));
    return top&&list.includes(top)?[top,...list.filter(t=>t!==top)]:list;
  });
  active(t:GrowthTask){return t.state==='planned'||t.state==='working'}
  linked(t:GrowthTask){return this.posts().filter(p=>p.growthId===t.id)}
  ngOnInit(){this.due=shift(this.today(),7);this.load()}
  ngOnDestroy(){this.controller.abort()}
  private path(){return 'communities/'+this.group()+'/growth'}
  private async run(work:(signal:AbortSignal)=>Promise<void>){
    if(this.busy())return;
    const signal=this.controller.signal;
    this.busy.set(true);this.error.set('');
    try{await work(signal)}
    catch(e){
      if(signal.aborted)return;
      if(e instanceof Error&&e.message==='401'){this.expired.emit();return}
      this.error.set(e instanceof ChatError?e.message:'Не удалось загрузить задачи.');
    }finally{if(!signal.aborted)this.busy.set(false)}
  }
  load(){
    void this.run(async signal=>{
      this.rows.set(await aiRequest<GrowthTask[]>(this.path(),undefined,signal));
      this.loaded.set(true);
    });
  }
  create(write:boolean){
    const s=this.source();
    if(!s||this.match())return;
    void this.run(async signal=>{
      const task=await aiRequest<GrowthTask>(this.path(),{reportId:s.reportId,kind:s.kind,position:s.position,
        due:this.due,days:this.days,target:this.target,metric:this.metric},signal);
      if(signal.aborted)return;
      this.rows.update(rows=>[task,...rows]);this.filter.set('all');
      if(write&&this.active(task))this.draft.emit(task);
    });
  }
  change(t:GrowthTask,state:string){
    if(t.state==='done'&&state!=='check'&&!confirm('Вернуть задачу в работу и сбросить даты и результаты проверки?'))return;
    void this.run(async signal=>{
      const result=await aiRequest<GrowthTask>(this.path()+'/'+t.id,{state,revision:t.revision},signal);
      this.rows.update(rows=>rows.map(r=>r.id===result.id?result:r));
    });
  }
  delta(t:GrowthTask){
    const value=(t.after??0)-(t.before??0);
    return value.toLocaleString('ru-RU',{signDisplay:'exceptZero',maximumFractionDigits:2});
  }
}
