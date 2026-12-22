import {Component,computed,input} from '@angular/core';
import {Marked} from 'marked';

// Model output is untrusted. Drop raw HTML and external resources, then use Angular's HTML sanitizer.
const markdown=new Marked({gfm:true,breaks:true,renderer:{
  html(){return ''},
  image(){return ''},
  link({tokens}){return this.parser.parseInline(tokens)}
}});

@Component({
  selector:'sf-markdown',
  template:'<div class="sf-markdown" [innerHTML]="html()"></div>'
})
export class Markdown {
  text=input.required<string>();
  html=computed(()=>markdown.parse(this.text(),{async:false}));
}
