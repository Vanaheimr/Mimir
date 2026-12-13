// Modal questions, on the browser's own <dialog>: it keeps the focus inside,
// closes on Escape and gives the focus back where it was - all of which a
// hand-made overlay would have to get right itself.

import { html, render, type HTMLFragment } from './html.ts';

export interface Choice<T extends string> {
    value:    T;
    label:    string;
    /** The one Enter picks. */
    primary?: boolean;
    /** Red: it removes something. */
    danger?:  boolean;
}

interface Options<T extends string> {
    title:     string;
    message?:  HTMLFragment | string;
    choices:   Choice<T>[];
}

function open<T extends string>(options: Options<T>,
                                field?: { value: string; label: string; select?: [number, number]; check?: (value: string) => string | null }): Promise<{ choice: T; value: string } | null> {

    return new Promise(resolve => {

        const dialog = document.createElement('dialog');
        dialog.className = 'dialog';

        render(dialog as unknown as HTMLElement, html`
            <form class="dialog-form" novalidate>
                <h2>${options.title}</h2>
                ${options.message ? html`<p>${options.message}</p>` : ''}
                ${field ? html`
                    <label class="field">
                        <span>${field.label}</span>
                        <input name="value" type="text" autocomplete="off" spellcheck="false" value="${field.value}" />
                        <small class="field-error" hidden></small>
                    </label>` : ''}
                <div class="dialog-buttons">
                    <button type="button" class="button" data-choice="">Cancel</button>
                    ${options.choices.map(choice => html`
                        <button type="${choice.primary ? 'submit' : 'button'}"
                                class="button${choice.primary ? ' primary' : ''}${choice.danger ? ' danger' : ''}"
                                data-choice="${choice.value}">${choice.label}</button>`)}
                </div>
            </form>
        `);

        const form    = dialog.querySelector('form')!;
        const input   = dialog.querySelector<HTMLInputElement>('input[name="value"]');
        const error   = dialog.querySelector<HTMLElement>('.field-error');
        let   result: { choice: T; value: string } | null = null;

        const valid = (): boolean => {

            const problem = input && field?.check ? field.check(input.value) : null;

            if (error) {
                error.textContent  = problem ?? '';
                error.hidden       = problem === null;
            }

            input?.setAttribute('aria-invalid', String(problem !== null));

            return problem === null;

        };

        const finish = (choice: string): void => {

            if (choice !== '' && !valid())
                return;

            result = choice === '' ? null : { choice: choice as T, value: input?.value ?? '' };
            dialog.close();

        };

        form.addEventListener('submit', event => {
            event.preventDefault();
            finish(options.choices.find(choice => choice.primary)?.value ?? '');
        });

        form.addEventListener('click', event => {
            const button = (event.target as Element).closest<HTMLButtonElement>('button[type="button"]');
            if (button)
                finish(button.dataset['choice'] ?? '');
        });

        input?.addEventListener('input', () => {
            if (error && !error.hidden)
                valid();
        });

        dialog.addEventListener('close', () => {
            dialog.remove();
            resolve(result);
        });

        document.body.appendChild(dialog);
        dialog.showModal();

        if (input) {
            input.focus();
            input.setSelectionRange(...(field?.select ?? [0, input.value.length]));
        }
        else
            dialog.querySelector<HTMLButtonElement>('.button.primary')?.focus();

    });

}

/** A question with buttons; null for Cancel or Escape. */
export async function ask<T extends string>(title: string, message: HTMLFragment | string, choices: Choice<T>[]): Promise<T | null> {
    return (await open({ title, message, choices }))?.choice ?? null;
}

/** A line of text; null for Cancel or Escape. check says why a value will not do. */
export async function prompt(title: string,
                             label: string,
                             options: { value?: string; confirm: string; select?: [number, number]; check?: (value: string) => string | null }): Promise<string | null> {

    const answer = await open({ title, choices: [{ value: 'ok', label: options.confirm, primary: true }] },
                              { value: options.value ?? '', label, select: options.select, check: options.check });

    return answer?.value ?? null;

}
