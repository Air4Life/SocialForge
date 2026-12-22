import {Component, Input} from '@angular/core';

const icons: Record<string, string> = {
  "vk": "M2 5h4c.3 4.5 2.5 8 4 8V5h4v4.8c1.6-.5 3.4-2.5 4-4.8h4c-.5 3-2.1 5.4-4.2 7 2.3 1.4 3.8 3.8 4.6 6.8h-4.2c-.6-2.2-2.1-4.4-4.2-4.7V19C6 19 2.5 13 2 5Z",
  "grid": "M3 3h7v7H3z M14 3h7v7h-7z M3 14h7v7H3z M14 14h7v7h-7z",
  "users": "M15 21v-2q0-5-6-5t-6 5v2 M12.5 7a3.5 3.5 0 1 1-7 0 3.5 3.5 0 0 1 7 0 M16 4q6 3 0 6 M17 14q5 1 4 7",
  "cal": "M5 5h14q2 0 2 2v12q0 2-2 2H5q-2 0-2-2V7q0-2 2-2 M3 10h18 M7 3v4 M17 3v4 M8 14h1m4 0h1m-6 3h1",
  "dialog": "M5 4h14q2 0 2 2v10q0 2-2 2H9l-6 4V6q0-2 2-2M8 9h8M8 13h5",
  "chart": "M4 20V10m6 10V4m6 16v-7m5 7H2",
  "post": "M5 3h11l4 4v12q0 2-2 2H5q-2 0-2-2V5q0-2 2-2 M8 9h4M8 13h8M8 17h6",
  "check": "M4 12l5 5L20 6",
  "clock": "M21 12a9 9 0 1 1-18 0 9 9 0 0 1 18 0M12 6v6l4 2",
  "gear": "M10 2h4l.6 2.4 2 .9 2.1-1.1 2.8 3.4-1.5 2 .5 2.1 2 1.3-1.3 4-2.6.1-1.5 1.5-.2 2.5-4 1.1L11 20l-2-.5-2.4 1-3-3 1-2.5L4 13l-2-1 .6-4 2.8-.5L7 6l.1-2.7Z M15.5 12a3.5 3.5 0 1 1-7 0 3.5 3.5 0 1 1 7 0",
  "sliders": "M3 6h4m4 0h10M3 18h10m4 0h4 M11 6a2 2 0 1 1-4 0 2 2 0 1 1 4 0 M17 18a2 2 0 1 1-4 0 2 2 0 1 1 4 0",
  "plus": "M5 12h14 M12 5v14",
  "menu": "M3 6h18M3 12h18M3 18h18",
  "down": "M6 9l6 6 6-6",
  "bell": "M4 17q2-3 2-8a6 6 0 1 1 12 0q0 5 2 8H4 M10 20q2 3 4 0",
  "sun": "M16 12a4 4 0 1 1-8 0 4 4 0 0 1 8 0M12 2v2m0 16v2M2 12h2m16 0h2M5 5l1 1m12 12 1 1M5 19l1-1M18 6l1-1",
  "moon": "M20 15A9 9 0 0 1 9 3a9 9 0 1 0 11 12Z",
  "trash": "M3 6h18M9 6V3h6v3M5 6l1 14q0 1 1 1h10q1 0 1-1l1-14M10 10v7m4-7v7",
  "cross": "M6 6l12 12m0-12L6 18",
  "eye": "M2 12Q12 -3 22 12 12 27 2 12Z M15 12a3 3 0 1 1-6 0 3 3 0 0 1 6 0",
  "log": "M3 5v5h5M3 10a9 9 0 1 1 1 7M12 7v5l3 2",
  "lock": "M5 10h14v11H5zM8 10V7a4 4 0 1 1 8 0v3 M12 14v3",
  "exit": "M9 4H4v16h5m5-13 5 5-5 5m5-5H9",
  "refresh": "M3 11a9 9 0 0 1 16-5l2 3M21 4v5h-5m5 4a9 9 0 0 1-16 5l-2-3m0 5v-5h5",
  "file": "M5 3h10l4 4v14H5z M14 3v5h5M9 13h6m-6 4h4",
  "write": "M12 19h8M6 14l10-10 4 4-10 10-6 2Z M14 6l4 4",
  "eyeoff": "M3 3l18 18M10 5Q17 4 22 12l-3 4m-3 2Q9 23 2 12l4-5m4 3a3 3 0 0 0 4 4"
};

@Component({
  selector: 'sf-icon',
  template: '<svg width="20" height="20" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path [attr.d]="icons[name]" /></svg>'
})
export class IconComponent {
  @Input({required:true}) name = '';
  readonly icons = icons;
}
