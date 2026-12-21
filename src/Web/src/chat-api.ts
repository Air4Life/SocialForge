interface Profile {id:string; label:string; active:boolean; enabled:boolean}
export interface Model {slug:string; name:string}
export interface ChatStatus {profiles:Profile[]; welcome:boolean}
export class ChatError extends Error {
  readonly diagnostic:string;
  constructor(message:string,diagnostic=''){super(message);this.diagnostic=diagnostic}
}

export async function chatRequest<T>(path:string, data?:unknown, signal?:AbortSignal):Promise<T>{
  return aiRequest<T>('generators/chatgpt/'+path,data,signal);
}

export async function aiRequest<T>(path:string,data?:unknown,signal?:AbortSignal,method='POST'):Promise<T>{
  const res=await fetch('/api/'+path, {
    method:data===undefined?'GET':method, signal, referrerPolicy:'same-origin',
    headers:{'Content-Type':'application/json','X-SocialForge':'1'},
    body:JSON.stringify(data)
  });
  if(res.status===401)throw new Error('401');
  const value=await res.json().catch(()=>null);
  if(!res.ok||!value)throw new ChatError(value?.message||'Не удалось получить ответ от SocialForge.',value?.diagnostic??'');
  return value as T;
}
