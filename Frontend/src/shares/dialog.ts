// Sharing a file or folder: how long, whether with a password - and then the
// link, shown this once, to copy. On the browser's own <dialog>, like the
// other questions.

import { api, ApiError, type Entry } from '../api/client.ts';
import { html, must, render } from '../html.ts';
import { expiryOf, formatExpiry, lifetimes, linkAddress, type Lifetime } from './logic.ts';


/**
 * The dialog to share the entry. Resolves once it is closed: true when a
 * link was made, false when not; rejects with a 401 ApiError when the
 * session ended meanwhile.
 */
export function shareDialog(entry: Entry): Promise<boolean> {

    return new Promise((resolve, reject) => {

        const folder  = entry.type !== 'file';
        const dialog  = document.createElement('dialog');
        dialog.className = 'dialog share-dialog';

        let made = false;

        render(dialog as unknown as HTMLElement, html`
            <form class="dialog-form" novalidate>
                <h2>Share ${entry.name}</h2>
                <p>Anybody with the link can ${folder ? 'see and download everything in this folder' : 'download this file'} - without a login, and without changing anything.</p>
                <label class="field">
                    <span>Works for</span>
                    <select name="lifetime">
                        ${lifetimes.map(lifetime => html`<option value="${lifetime.value}">${lifetime.label}</option>`)}
                    </select>
                </label>
                <label class="field">
                    <span>Password <small class="muted">(optional)</small></span>
                    <input name="password" type="password" autocomplete="new-password" spellcheck="false" />
                    <small class="field-error" hidden></small>
                </label>
                <div class="dialog-buttons">
                    <button type="button" class="button" data-choice="cancel">Cancel</button>
                    <button type="submit" class="button primary">Create link</button>
                </div>
            </form>
        `);

        const form = must<HTMLFormElement>(dialog, 'form');

        form.addEventListener('click', event => {
            if ((event.target as Element).closest('[data-choice="cancel"], [data-choice="close"]'))
                dialog.close();
        });

        form.addEventListener('submit', async event => {

            event.preventDefault();

            const submit    = must<HTMLButtonElement>(form, 'button[type="submit"]');
            const error     = must<HTMLElement>(form, '.field-error');
            const lifetime  = must<HTMLSelectElement>(form, 'select[name="lifetime"]').value as Lifetime;
            const password  = must<HTMLInputElement>(form, 'input[name="password"]').value;

            submit.disabled = true;

            try
            {

                const share   = await api.createShare(entry.path, expiryOf(lifetime), password === '' ? null : password);
                const address = linkAddress(location.origin, share.link);

                made = true;

                render(form, html`
                    <h2>${entry.name} is shared</h2>
                    <p>Copy the link now: it is shown only this once. Lost, it is taken back on <a href="/shares">Shared links</a>, and shared anew.</p>
                    <div class="link-row">
                        <input class="link" type="text" readonly value="${address}" aria-label="The link" />
                        <button type="button" class="button primary" data-choice="copy"><i class="fa-regular fa-copy" aria-hidden="true"></i> Copy</button>
                    </div>
                    <p class="muted">Works ${share.expires === null ? 'until it is taken back' : 'until ' + new Date(share.expires).toLocaleString() + ' (' + formatExpiry(share.expires) + ')'}${share.password ? ', with the password' : ''}.</p>
                    <div class="dialog-buttons">
                        <button type="button" class="button" data-choice="close">Close</button>
                    </div>
                `);

                const link = must<HTMLInputElement>(form, 'input.link');

                link.addEventListener('focus', () => link.select());

                must<HTMLButtonElement>(form, '[data-choice="copy"]').addEventListener('click', async event => {
                    const button = event.currentTarget as HTMLButtonElement;
                    button.innerHTML = (await copy(link)) ? '<i class="fa-solid fa-check" aria-hidden="true"></i> Copied' : 'Select and copy';
                });

                link.focus();

            }
            catch (problem)
            {

                if (problem instanceof ApiError && problem.isUnauthorized) {
                    dialog.close();
                    reject(problem);
                    return;
                }

                error.textContent  = problem instanceof Error ? problem.message : String(problem);
                error.hidden       = false;
                submit.disabled    = false;

            }

        });

        dialog.addEventListener('close', () => {
            dialog.remove();
            resolve(made);
        });

        document.body.appendChild(dialog);
        dialog.showModal();

        must<HTMLSelectElement>(dialog, 'select').focus();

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
