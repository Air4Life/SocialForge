import {Component, Input, output, signal} from '@angular/core';
import {FormsModule} from '@angular/forms';
import {IconComponent} from './icons';
import {aiRequest, chatRequest, ChatError, ChatStatus, Model} from './chat-api';

type Field='topic'|'audience'|'tone'|'style'|'restrictions'|'examples';
export type WritingProfile=Record<Field,string>&{defaultModel:string;useHistory:boolean;revision:string};
export interface WritingView {settings:WritingProfile;excerpts:string[]}
export function writingRequest(id:string,signal:AbortSignal,data?:WritingProfile){
  return aiRequest<WritingView>('communities/'+encodeURIComponent(id)+'/writing',data,signal,'PUT');
}

@Component({
  selector:'sf-writing',imports:[FormsModule,IconComponent],templateUrl:'./writing.html',styleUrl:'./writing.css'
})
export class WritingDialog {
  @Input({required:true}) group!: {id:string;name:string};
  @Input() models:Model[]=[];
  @Input() disabled=false;
  saved=output<WritingView>();
  expired=output<void>();
  profile=signal<WritingProfile|null>(null);
  choices=signal<Model[]>([]);
  saving=signal(false);
  error=signal('');
  note=signal('');
  success=signal(false);
  private controller?:AbortController;
  private initial='';
  readonly fields:{key:Field;label:string;max:number;hint:string}[]=[
    {key:'topic',label:'Тематика и описание',max:1200,hint:'Уютный дом без дорогого ремонта. Простые идеи для кухни и гостиной.'},
    {key:'audience',label:'Аудитория',max:800,hint:'Для кого пишем, чем интересуются читатели и что хотят решить'},
    {key:'tone',label:'Стиль и тон',max:500,hint:'Тепло и по делу, на «вы», с лёгким юмором'},
    {key:'style',label:'Правила оформления',max:1200,hint:'До 800 знаков, короткие абзацы, один вопрос в конце'},
    {key:'restrictions',label:'Запрещённые темы и выражения',max:1000,hint:'Без рекламы, клише и обещаний гарантированного результата'},
    {key:'examples',label:'Примеры удачных публикаций',max:4000,hint:'Вставьте один или несколько текстов. Отделяйте примеры пустой строкой.'}
  ];

  ngOnDestroy(){this.controller?.abort()}
  async show(dialog:HTMLDialogElement){
    this.controller?.abort();
    const signal=(this.controller=new AbortController()).signal;
    this.profile.set(null);this.error.set('');this.note.set('');this.choices.set(this.models);
    this.success.set(false);
    dialog.showModal();
    try{
      const data=await writingRequest(this.group.id,signal);
      if(signal.aborted)return;
      this.initial=JSON.stringify(data.settings);
      this.profile.set(data.settings);
    }catch(e){this.fail(e,signal);return}
    if(this.models.length)return;
    try{
      const status=await chatRequest<ChatStatus>('status',undefined,signal);
      const account=status.profiles.find(p=>p.active&&p.enabled);
      if(account)this.choices.set(await chatRequest<Model[]>('models',{profile:account.id},signal));
      else this.note.set('Модель можно выбрать после подключения ChatGPT. Остальные настройки доступны сейчас.');
    }catch(e){
      if(signal.aborted)return;
      if(e instanceof Error&&e.message==='401'){this.expired.emit();return}
      this.note.set('Список моделей не загрузился. Можно сохранить остальные настройки.');
    }
  }
  hasModel(name:string){return this.choices().some(m=>m.slug===name)}
  close(dialog:HTMLDialogElement){
    if(this.saving())return;
    if(this.profile() && JSON.stringify(this.profile())!==this.initial && !confirm('Закрыть без сохранения изменений?'))return;
    this.controller?.abort();dialog.close();
  }
  async save(dialog:HTMLDialogElement){
    const value=this.profile(),signal=this.controller?.signal;
    if(!value||!signal||this.saving())return;
    this.saving.set(true);this.error.set('');
    try{
      const updated=await writingRequest(this.group.id,signal,value);
      if(signal.aborted)return;
      this.saved.emit(updated);this.success.set(true);
      this.controller?.abort();dialog.close();
    }catch(e){this.fail(e,signal)}
    finally{this.saving.set(false)}
  }
  private fail(e:unknown,signal:AbortSignal){
    if(signal.aborted)return;
    if(e instanceof Error&&e.message==='401'){this.expired.emit();return}
    this.error.set(e instanceof ChatError?e.message:'Не удалось связаться с SocialForge. Проверьте подключение.');
  }
}
