import type {Source} from './growth';
import {Insights} from './insights';
import {Component,computed,effect,input,output,signal} from '@angular/core';
import {FormsModule} from '@angular/forms';
import {IconComponent} from './icons';

type Metric='views'|'reach'|'visitors'|'subscribers'|'subscribed'|'unsubscribed'|'viral'|'loyal'|'likes'|'shares'|'comments'|'hides'|'er';
type Format='posts'|'clips'|'videos'|'stories';
type Counts=Partial<Record<Metric,number|null>>;
interface Content {reach?:{all:number|null}|null;views?:{all:number|null}|null;likes:number|null;comments:number|null;shares:number|null;hides:number|null}
interface Day extends Counts {date:string;reachViral?:number|null;reachSubscribers?:number|null;content?:Partial<Record<Format,Content>>}
const shift=(day:string,n:number)=>new Date(Date.parse(day)+n*86400000).toISOString().slice(0,10);
const caption=(d:string)=>d.split('-').reverse().join('.');
const format=(v:number)=>v.toLocaleString('ru-RU',{maximumFractionDigits:2});
const labels:Record<Metric,string>={
  views:'Просмотры',reach:'Охват в день',visitors:'Посетители в день',subscribers:'Подписчики',
  subscribed:'Подписки',unsubscribed:'Отписки',viral:'Виральный охват в день',loyal:'Охват подписчиков в день',
  likes:'Лайки',shares:'Репосты',comments:'Комментарии',hides:'Скрытия',er:'ER по охвату'
};
function extract(row:Day|undefined,kind:Format|null):Counts{
  if(!row)return {};
  if(!kind)return {...row,viral:row.reachViral,loyal:row.reachSubscribers};
  const item=row.content?.[kind];
  if(!item)return {};
  const {likes,comments,shares,hides}=item,reach=item.reach?.all;
  const er=reach&&likes!=null&&comments!=null&&shares!=null?(likes+comments+shares)*100/reach:null;
  return {likes,comments,shares,hides,reach,views:item.views?.all,er};
}
function summary(rows:Counts[],key:Metric){
  const values=rows.map(d=>d[key]).filter((v):v is number=>v!=null);
  const n=values.length,total=values.reduce((a,b)=>a+b,0);
  const value=key==='subscribers'?rows.at(-1)?.[key]??null:
    !n?null:['reach','visitors','viral','loyal','er'].includes(key)?total/n:total;
  const complete=key==='subscribers'?value!=null:n===rows.length;
  return {value,complete,n,text:value==null?'—':format(value)+(key==='er'?'%':'')};
}

@Component({selector:'sf-analytics',imports:[FormsModule,IconComponent,Insights],templateUrl:'./analytics.html',styleUrl:'./analytics.css'})
export class Analytics {
  group=input.required<string>();
  today=input.required<string>();
  updated=input.required<string>();
  issue=input<string|null>(null);
  busy=input(false);
  sync=output<void>();
  develop=output<Source>();
  expired=output<void>();
  presets=['Сегодня','Вчера','7 дней','30 дней','90 дней','Этот месяц','Прошлый месяц','Свой период'];
  tabs=['Общее','Аудитория','Контент','Вовлечённость'];
  formats:{id:Format;name:string}[]=[{id:'posts',name:'Посты'},{id:'clips',name:'Клипы'},{id:'videos',name:'Видео'},{id:'stories',name:'Истории'}];
  labels=labels;
  preset=signal(2);
  custom=signal<{from:string;to:string}|null>(null);
  from=''; to='';
  tab=signal(0);
  kind=signal<Format>('posts');
  metric=signal<Metric>('views');
  compare=signal(true);
  focus=signal<number|null>(null);
  retry=signal(0);
  data=signal<Day[]>([]);
  loading=signal(true);
  error=signal(false);
  range=computed(()=>{
    const today=this.today(),preset=this.preset(),first=today.slice(0,8)+'01';
    let to=today,from=today;
    if(preset===1)from=to=shift(today,-1);
    if(preset>=2&&preset<=4)from=shift(today,1-[7,30,90][preset-2]);
    if(preset===5)from=first;
    if(preset===6){to=shift(first,-1);from=to.slice(0,8)+'01'}
    if(preset===7){const c=this.custom();if(c){from=c.from;to=c.to}}
    const length=(Date.parse(to)-Date.parse(from))/86400000+1;
    const previous=shift(from,-length);
    return {from,to,length,previous,title:caption(from)+' – '+caption(to),before:caption(previous)+' – '+caption(shift(from,-1))};
  });
  setPeriod(i:number){
    if(i===7){
      const {from,to}=this.range();
      this.from=from;this.to=to;this.custom.set({from,to});
    }
    this.preset.set(i);
  }
  valid(){
    return !!this.from&&!!this.to&&this.from>='2000-01-01'&&this.to<=this.today()&&this.to>=this.from&&
      (Date.parse(this.to)-Date.parse(this.from))/86400000<366;
  }
  constructor(){
    effect(cleanup=>{
      const id=this.group(),{from,to}=this.range();
      this.updated();this.retry();
      const controller=new AbortController();
      cleanup(()=>controller.abort());
      this.loading.set(true);this.error.set(false);this.data.set([]);this.focus.set(null);
      fetch('/api/communities/'+encodeURIComponent(id)+'/analytics?from='+from+'&to='+to,{signal:controller.signal})
        .then(async r=>{
          if(controller.signal.aborted)return;
          if(r.status===401){this.expired.emit();return}
          if(!r.ok)throw Error();
          const rows=await r.json();
          if(!controller.signal.aborted)this.data.set(rows);
        }).catch(()=>{if(!controller.signal.aborted)this.error.set(true)})
        .finally(()=>{if(!controller.signal.aborted)this.loading.set(false)});
    });
  }
  hasReport=(item:{row:Day|undefined})=>!!item.row;
  index=computed(()=>new Map(this.data().map(d=>[d.date.slice(0,10),d])));
  periods=computed(()=>{
    const {from,previous,length}=this.range();
    const days=(start:string)=>Array.from({length},(_,i)=>{
      const date=shift(start,i);
      return {date,row:this.index().get(date)};
    });
    return {current:days(from),prior:days(previous)};
  });
  keys=computed<Metric[]>(()=>[
    ['views','reach','visitors','subscribers'],
    ['subscribers','subscribed','unsubscribed','loyal','viral'],
    ['views','reach','likes','comments','shares','hides'],
    ['er','likes','comments','shares','hides']
  ][this.tab()] as Metric[]);
  selectTab(i:number){this.tab.set(i);this.metric.set(this.keys()[0]);this.focus.set(null)}
  summarize(kind:Format|null,keys:Metric[]){
    const {current,prior}=this.periods();
    const a=current.map(p=>extract(p.row,kind)),b=prior.map(p=>extract(p.row,kind));
    return keys.map(key=>{
      const now=summary(a,key),before=summary(b,key);
      const delta=now.complete&&before.complete&&now.value!=null&&before.value!=null?now.value-before.value:null;
      const diff=delta==null?'':(delta>0?'+':'')+format(delta)+(key==='er'?' п. п.':'');
      return {key,now,before,diff};
    });
  }
  cards=computed(()=>this.summarize(this.tab()>=2?this.kind():null,this.keys()));
  tableKeys:Metric[]=['views','reach','likes','comments','shares','hides','er'];
  table=computed(()=>this.formats.map(f=>({...f,cells:this.summarize(f.id,this.tableKeys)})));
  chart=computed(()=>{
    const {current,prior}=this.periods(),key=this.metric(),kind=this.tab()>=2?this.kind():null;
    const read=(d:Day|undefined)=>extract(d,kind)[key]??null;
    const display=(v:number|null)=>v==null?'—':format(v)+(key==='er'?'%':'');
    const points=current.map((p,i)=>{
      const a=read(p.row),b=this.compare()?read(prior[i].row):null;
      const title=caption(p.date)+' · '+display(a)+(this.compare()?' / '+caption(prior[i].date)+' · '+display(b):'');
      return {a,b,title};
    });
    return {points,max:Math.max(0,...points.map(p=>Math.max(p.a??0,p.b??0))),
      any:points.some(p=>p.a!=null||p.b!=null)};
  });
  format=format;
}
