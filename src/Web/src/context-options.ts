import {Component,input,model} from '@angular/core';
import {FormsModule} from '@angular/forms';

@Component({
  selector:'sf-context',imports:[FormsModule],
  styles:[':host{display:grid;gap:8px} label{display:flex;align-items:flex-start;gap:9px;font-weight:400;font-size:14px} input{width:17px;height:17px;flex-shrink:0;accent-color:var(--accent)}'],
  template:'<label><input type="checkbox" [ngModel]="group()" (ngModelChange)="toggle($event)" [disabled]="busy()">Передать профиль, настройки ИИ, число подписчиков, показатели стены и даты очереди</label>'+
    '@if(group()){<small>До 10 записей стены. Фрагменты текстов включаются по настройке «Учитывать последние публикации».</small>'+
    '<label><input type="checkbox" [ngModel]="plan()" (ngModelChange)="plan.set($event)" [disabled]="busy()">Добавить тексты очереди ВК · до 10 фрагментов по 240 символов</label>}'
})
export class ContextOptions {
  busy=input(false);
  group=model(true);
  plan=model(false);
  toggle(value:boolean){this.group.set(value);if(!value)this.plan.set(false)}
}
