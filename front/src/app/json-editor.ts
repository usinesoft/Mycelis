import { Component, ElementRef, OnDestroy, effect, input, output, viewChild } from '@angular/core';
import { basicSetup } from 'codemirror';
import { json, jsonParseLinter } from '@codemirror/lang-json';
import { linter, lintGutter } from '@codemirror/lint';
import { Annotation, Compartment, EditorState } from '@codemirror/state';
import { EditorView } from '@codemirror/view';

/** Colours from the dashboard's tokens (styles.css), so the editor follows its light and dark themes. */
const theme = EditorView.theme({
  '&': { color: 'var(--text)', backgroundColor: 'var(--bg)', fontSize: '13px', height: '100%' },
  '.cm-content': { fontFamily: 'var(--mono)', caretColor: 'var(--text)' },
  '.cm-scroller': { fontFamily: 'var(--mono)', lineHeight: '1.5' },
  '.cm-gutters': {
    backgroundColor: 'var(--surface)',
    color: 'var(--muted)',
    borderRight: '1px solid var(--border)',
  },
  '.cm-activeLine': { backgroundColor: 'color-mix(in srgb, var(--brand) 6%, transparent)' },
  '.cm-activeLineGutter': { backgroundColor: 'color-mix(in srgb, var(--brand) 12%, transparent)' },
  '&.cm-focused': { outline: 'none' },
  '.cm-selectionBackground, &.cm-focused .cm-selectionBackground, ::selection': {
    backgroundColor: 'color-mix(in srgb, var(--brand) 25%, transparent) !important',
  },
  '.cm-cursor': { borderLeftColor: 'var(--text)' },
});

/** Marks the changes made by setting `value`, which are not reported as edits. */
const fromValue = Annotation.define<boolean>();

/** A JSON editor (CodeMirror 6): syntax highlighting, bracket matching, folding, search, and JSON errors marked. */
@Component({
  selector: 'app-json-editor',
  template: '<div #host class="host"></div>',
  styles: `
    :host {
      display: block;
      border: 1px solid var(--border);
      border-radius: 8px;
      overflow: hidden;
    }
    .host {
      height: 100%;
    }
  `,
})
export class JsonEditor implements OnDestroy {
  /** The text shown; setting it replaces the editor's content (its own edits come back through `edited`). */
  readonly value = input('');
  readonly readonly = input(false);
  readonly edited = output<string>();

  private readonly host = viewChild.required<ElementRef<HTMLElement>>('host');
  private readonly editable = new Compartment();
  private view: EditorView | null = null;

  constructor() {
    effect(() => {
      const value = this.value();
      const readonly = this.readonly();
      if (!this.view) {
        this.view = new EditorView({
          parent: this.host().nativeElement,
          state: EditorState.create({
            doc: value,
            extensions: [
              basicSetup,
              json(),
              linter(jsonParseLinter(), { delay: 300 }),
              lintGutter(),
              theme,
              this.editable.of(EditorState.readOnly.of(readonly)),
              EditorView.updateListener.of((update) => {
                // only the user's edits: not the content set through `value`
                if (
                  update.docChanged &&
                  !update.transactions.some((t) => t.annotation(fromValue))
                ) {
                  this.edited.emit(update.state.doc.toString());
                }
              }),
            ],
          }),
        });
        return;
      }

      const changes =
        value === this.view.state.doc.toString()
          ? undefined
          : { from: 0, to: this.view.state.doc.length, insert: value };
      this.view.dispatch({
        annotations: fromValue.of(true),
        changes,
        effects: this.editable.reconfigure(EditorState.readOnly.of(readonly)),
      });
    });
  }

  ngOnDestroy(): void {
    this.view?.destroy();
  }
}
