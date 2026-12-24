import { Component, input, signal } from '@angular/core';

@Component({
  selector: 'app-copy',
  template: `<button type="button" class="quiet" (click)="copy()">{{ state() }}</button>`,
})
export class Copy {
  readonly text = input.required<string>();
  protected readonly state = signal('Copy');

  protected async copy() {
    try {
      await navigator.clipboard.writeText(this.text());
      this.state.set('Copied');
    } catch {
      // The browser permits the clipboard only on https and localhost.
      this.state.set('Copy not permitted');
    }
    setTimeout(() => this.state.set('Copy'), 2000);
  }
}
