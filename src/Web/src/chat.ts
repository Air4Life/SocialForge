import {Component, ElementRef, Input, ViewChild, computed, output, signal} from '@angular/core';
import {FormsModule} from '@angular/forms';

import {ChatError, ChatStatus, Model, chatRequest} from './chat-api';
import {WritingDialog, WritingView, writingRequest} from './writing';

export function finishChat(params:URLSearchParams){
  return chatRequest<ChatStatus>('callback',{
    state:params.get('state'),code:params.get('code'),clientId:params.get('client_id'),
    error:params.get('error'),issuer:params.get('iss')
  });
}

@Component({
  selector:'sf-chat',imports:[FormsModule,WritingDialog],templateUrl:'./chat.html',styleUrl:'./chat.css'
})
export class ChatPanel {
  @Input() editor=false;
  @Input() group?:{id:string;name:string};
  @Input() draft='';
  @Input() brief='';
  @Input() welcome=false;
  @ViewChild('intro') intro?:ElementRef<HTMLDialogElement>;
  insert=output<string>();
  settings=output<void>();
  expired=output<void>();
  dismiss=output<void>();
  local=location.hostname==='127.0.0.1' && location.protocol==='http:';
  profiles=signal<ChatStatus['profiles']>([]);
  account=computed(()=>this.profiles().find(p=>p.active));
  open=signal(false);
  ready=signal(false);
  busy=signal(false);
  error=signal('');
  diagnostic=signal('');
  note=signal('');
  models=signal<Model[]>([]);
  text=signal('');
  prompt='';
  model='';
  selected='';
  useDraft=false;
  writing=signal<WritingView|null>(null);
  hasProfile=computed(()=>{
    const p=this.writing()?.settings;
    return !!(p&&(p.topic||p.audience||p.tone||p.style||p.restrictions||p.examples));
  });
  useProfile=false;
  useHistory=false;
  useAssistant=false;
  missingDefault=computed(()=>{
    const saved=this.writing()?.settings.defaultModel;
    return !!saved&&!this.models().some(m=>m.slug===saved);
  });
  private controller=new AbortController();

  ngOnInit(){
    if(!this.editor)this.load();
    else if(this.brief){
      this.prompt=('Подготовь один пост ВК по задаче. Не упоминай внутренние метрики и не выдумывай факты.\n'+this.brief).slice(0,2500);
      this.toggle();
    }
  }
  ngAfterViewInit(){if(this.welcome)this.intro?.nativeElement.showModal()}
  ngOnDestroy(){this.controller.abort()}

  private async run(task:()=>Promise<void>){
    if(this.busy())return;
    this.busy.set(true);this.error.set('');this.diagnostic.set('');this.note.set('');
    try{await task()}catch(e){
      if(this.controller.signal.aborted)return;
      if(e instanceof Error && e.message==='401'){this.expired.emit();return}
      if(e instanceof ChatError)this.diagnostic.set(e.diagnostic);
      this.error.set(e instanceof ChatError?e.message:'Не удалось связаться с SocialForge.');
    }finally{this.busy.set(false)}
  }
  private async status(){
    const result=await chatRequest<ChatStatus>('status',undefined,this.controller.signal);
    this.profiles.set(result.profiles);
    this.selected=this.account()?.id ?? result.profiles[0]?.id ?? '';
    this.ready.set(true);
  }
  toggle(){
    this.open.update(v=>!v);
    if(this.open() && !this.ready())this.load();
  }
  configure(view:WritingView){
    this.writing.set(view);
    this.useProfile=this.hasProfile();
    this.useHistory=view.settings.useHistory;
    this.model=this.models().find(m=>m.slug===view.settings.defaultModel)?.slug ?? this.models()[0]?.slug ?? '';
  }
  load(){
    void this.run(async()=>{
      await this.status();
      const profile=this.account()?.id;
      if(!this.editor||!this.group)return;
      const view=await writingRequest(this.group.id,this.controller.signal);
      if(!profile||!this.account()?.enabled){this.models.set([]);this.configure(view);return}
      const models=await chatRequest<Model[]>('models',{profile},this.controller.signal);
      this.models.set(models);
      if(this.writing()?.settings.revision===view.settings.revision){
        this.writing.set(view);
        if(!models.some(m=>m.slug===this.model))this.model=models[0]?.slug??'';
      }else this.configure(view);
    });
  }
  connect(){
    if(this.draft.trim()&&!confirm('При переходе к входу несохранённый текст будет потерян. Продолжить?'))return;
    void this.run(async()=>{
      const result=await chatRequest<{url:string}>('start',{profile:this.selected||null},this.controller.signal);
      const url=new URL(result.url);
      if(url.origin!=='https://auth.openai.com'||url.pathname!=='/api/accounts/authorize')throw new ChatError('Неверный адрес входа.');
      location.assign(url.href);
    });
  }
  disconnect(){
    if(!confirm('Завершить сеанс ChatGPT на этом сервере? Сохранённые черновики останутся в плане.'))return;
    void this.run(async()=>{
      const result=await chatRequest<{confirmed:boolean}>('disconnect',{profile:this.account()?.id},this.controller.signal);
      await this.status();
      if(result.confirmed)this.note.set('Сеанс ChatGPT завершён.');
      else this.error.set('Сеанс удалён с сервера. OpenAI не подтвердил отзыв доступа. Проверьте подключения в настройках ChatGPT.');
    });
  }
  generate(){
    if(!this.account()?.enabled||!this.prompt.trim()||!this.model)return;
    void this.run(async()=>{
      const view=this.writing();
      const writing=view&&this.group&&(this.useProfile||this.useHistory||this.useAssistant)?{
        communityId:this.group.id,revision:view.settings.revision,
        useProfile:this.useProfile,useHistory:this.useHistory,
        useAssistant:this.useAssistant||undefined,
        excerpts:this.useHistory?view.excerpts:undefined
      }:undefined;
      const result=await chatRequest<{text:string}>('generate',{
        profile:this.account()?.id,model:this.model,prompt:this.prompt.trim(),
        draft:this.useDraft&&this.draft.trim()?this.draft:null,writing
      },this.controller.signal);
      this.text.set(result.text);
    });
  }
  apply(){
    if(this.draft.trim()&&!confirm('Заменить текст в редакторе этим вариантом?'))return;
    this.insert.emit(this.text());this.text.set('');this.useDraft=false;
    this.open.set(false);
  }
}
