// Modal questions, on the browser's own <dialog>: it keeps the focus inside,
// closes on Escape and gives the focus back where it was - all of which a
// hand-made overlay would have to get right itself.

import { ApiError } from './api/client.ts';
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

/** What a form asks for, and what it does with the answers. */
export interface FormOptions<T> {
    title:     string;
    /** The fields, with whatever is to be said about them. */
    body:      HTMLFragment;
    confirm:   string;
    danger?:   boolean;
    wide?:     boolean;
    /** Once the fields are there. */
    ready?:    (form: HTMLFormElement) => void;
    /** What the form is for. What it throws is shown in the form, which stays open - unless the session is over. */
    submit:    (form: HTMLFormElement) => Promise<T>;
}

/**
 * A form that stays open until what it is for has worked; null for Cancel
 * or Escape. Rejects with a 401 ApiError once the session is over.
 */
export function formDialog<T>(options: FormOptions<T>): Promise<T | null> {

    return new Promise((resolve, reject) => {

        const dialog = document.createElement('dialog');
        dialog.className = 'dialog' + (options.wide ? ' wide' : '');

        render(dialog as unknown as HTMLElement, html`
            <form class="dialog-form" novalidate>
                <h2>${options.title}</h2>
                ${options.body}
                <div class="error-box" role="alert" hidden></div>
                <div class="dialog-buttons">
                    <button type="button" class="button" data-choice="cancel">Cancel</button>
                    <button type="submit" class="button primary${options.danger ? ' danger' : ''}">${options.confirm}</button>
                </div>
            </form>
        `);

        const form     = dialog.querySelector('form')!;
        const problem  = dialog.querySelector<HTMLElement>('.error-box')!;
        const button   = dialog.querySelector<HTMLButtonElement>('button[type="submit"]')!;
        let   result:  T | null = null;

        form.addEventListener('click', event => {
            if ((event.target as Element).closest('[data-choice="cancel"]'))
                dialog.close();
        });

        form.addEventListener('submit', async event => {

            event.preventDefault();

            button.disabled  = true;
            problem.hidden   = true;

            try
            {
                result = await options.submit(form);
                dialog.close();
            }
            catch (error)
            {

                if (error instanceof ApiError && error.isUnauthorized) {
                    reject(error);
                    dialog.close();
                    return;
                }

                problem.textContent  = error instanceof Error ? error.message : String(error);
                problem.hidden       = false;

            }
            finally
            {
                button.disabled = false;
            }

        });

        dialog.addEventListener('close', () => {
            dialog.remove();
            resolve(result);
        });

        document.body.appendChild(dialog);
        options.ready?.(form);
        dialog.showModal();

        (form.querySelector<HTMLElement>('input:not([type="hidden"]), select, textarea') ?? button).focus();

    });

}

/** Something shown this once, to be copied: a link, a password, a secret. */
export function secretDialog(title: string, message: HTMLFragment | string, secrets: { label: string; value: string }[], note: HTMLFragment | string = ''): Promise<void> {

    return new Promise(resolve => {

        const dialog = document.createElement('dialog');
        dialog.className = 'dialog share-dialog';

        render(dialog as unknown as HTMLElement, html`
            <form class="dialog-form" method="dialog">
                <h2>${title}</h2>
                <p>${message}</p>
                ${secrets.map((secret, index) => html`
                    ${secrets.length > 1 ? html`<label class="link-label" for="secret-${index}">${secret.label}</label>` : ''}
                    <div class="link-row">
                        <input class="link" id="secret-${index}" type="text" readonly value="${secret.value}" aria-label="${secret.label}" />
                        <button type="button" class="button primary" data-copy="secret-${index}"><i class="fa-regular fa-copy" aria-hidden="true"></i> Copy</button>
                    </div>`)}
                ${note === '' ? '' : html`<p class="muted">${note}</p>`}
                <div class="dialog-buttons">
                    <button type="submit" class="button">Close</button>
                </div>
            </form>
        `);

        dialog.addEventListener('click', async event => {

            // A link goes to another page, which this would cover.
            if ((event.target as Element).closest('a'))
                dialog.close();

            const button = (event.target as Element).closest<HTMLButtonElement>('button[data-copy]');

            if (button)
                button.innerHTML = (await copy(dialog.querySelector<HTMLInputElement>(`#${button.dataset['copy']}`)!))
                                       ? '<i class="fa-solid fa-check" aria-hidden="true"></i> Copied'
                                       : 'Select and copy';

        });

        dialog.addEventListener('focusin', event => {
            if (event.target instanceof HTMLInputElement)
                event.target.select();
        });

        dialog.addEventListener('close', () => {
            dialog.remove();
            resolve();
        });

        document.body.appendChild(dialog);
        dialog.showModal();
        dialog.querySelector<HTMLInputElement>('.link')?.focus();

    });

}

/**
 * The text of the field to the clipboard - where the browser lets a page
 * have one: only in a secure context, so not over plain HTTP from another
 * machine. There the text is left selected, for Ctrl+C.
 */
async function copy(input: HTMLInputElement): Promise<boolean> {

    input.select();

    try
    {
        await navigator.clipboard.writeText(input.value);
        return true;
    }
    catch
    {
        return false;
    }

}

/** That something did not work, and why. */
export async function tell(title: string, error: unknown): Promise<void> {
    await ask(title, error instanceof Error ? error.message : String(error), [ { value: 'ok', label: 'OK', primary: true } ]);
}

/** The text in a field of a form. */
export function valueOf(form: HTMLFormElement, name: string): string {
    return form.querySelector<HTMLInputElement | HTMLSelectElement>(`[name="${name}"]`)?.value ?? '';
}

/** Whether a box of a form is ticked. */
export function isTicked(form: HTMLFormElement, name: string): boolean {
    return form.querySelector<HTMLInputElement>(`[name="${name}"]`)?.checked === true;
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
