import {Component, ElementRef, Input, ViewChild, computed, output, signal} from '@angular/core';
import {FormsModule} from '@angular/forms';

interface Profile {id:string; label:string; active:boolean; enabled:boolean}
interface Model {slug:string; name:string}
interface ChatStatus {profiles:Profile[]; welcome:boolean}
export class ChatError extends Error {
  readonly diagnostic:string;
  constructor(message:string,diagnostic=''){super(message);this.diagnostic=diagnostic}
}

export async function chatRequest<T>(path:string, data?:unknown, signal?:AbortSignal):Promise<T>{
  const res=await fetch('/api/generators/chatgpt/'+path, {
    method:data===undefined?'GET':'POST', signal, referrerPolicy:'same-origin',
    headers:{'Content-Type':'application/json','X-SocialForge':'1'},
    body:JSON.stringify(data)
  });
  if(res.status===401)throw new Error('401');
  const value=await res.json().catch(()=>null);
  if(!res.ok||!value)throw new ChatError(value?.message||'Не удалось получить ответ от SocialForge.',value?.diagnostic??'');
  return value as T;
}

export function finishChat(params:URLSearchParams){
  return chatRequest<ChatStatus>('callback',{
    state:params.get('state'),code:params.get('code'),clientId:params.get('client_id'),
    error:params.get('error'),issuer:params.get('iss')
  });
}

@Component({
  selector:'sf-chat',imports:[FormsModule],templateUrl:'./chat.html',styleUrl:'./chat.css'
})
export class ChatPanel {
  @Input() editor=false;
  @Input() draft='';
  @Input() welcome=false;
  @ViewChild('intro') intro?:ElementRef<HTMLDialogElement>;
  insert=output<string>();
  settings=output<void>();
  expired=output<void>();
  dismiss=output<void>();
  local=location.hostname==='127.0.0.1' && location.protocol==='http:';
  profiles=signal<Profile[]>([]);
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
  private controller=new AbortController();

  ngOnInit(){if(!this.editor)this.load()}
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
  load(){
    void this.run(async()=>{
      await this.status();
      const profile=this.account()?.id;
      if(!this.editor||!profile||!this.account()?.enabled)return;
      const models=await chatRequest<Model[]>('models',{profile},this.controller.signal);
      this.models.set(models);
      this.model=models.find(m=>m.slug===this.model)?.slug ?? models[0]?.slug ?? '';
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
      const result=await chatRequest<{text:string}>('generate',{
        profile:this.account()?.id,model:this.model,prompt:this.prompt.trim(),
        draft:this.useDraft&&this.draft.trim()?this.draft:null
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
