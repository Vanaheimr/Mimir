// Sharing a file or folder: how long, whether with a password - and then the
// link, shown this once, to copy. On the browser's own <dialog>, like the
// other questions.

import { api, type CreatedShare, type Entry } from '../api/client.ts';
import { formDialog, secretDialog, valueOf } from '../dialog.ts';
import { html } from '../html.ts';
import { expiryOf, formatExpiry, letterBoxSizes, lifetimes, linkAddress, type Lifetime } from './logic.ts';


/**
 * The dialog to share the entry. Resolves once it is closed: true when a
 * link was made, false when not; rejects with a 401 ApiError when the
 * session ended meanwhile.
 */
export async function shareDialog(entry: Entry): Promise<boolean> {

    const folder = entry.type !== 'file';

    const share = await formDialog<CreatedShare>({

        title:    `Share ${entry.name}`,
        confirm:  'Create link',

        body:     html`
            ${folder ? html`
                <fieldset class="choices">
                    <legend class="visually-hidden">What whoever has the link can do</legend>
                    <label><input type="radio" name="kind" value="read" checked />
                        <span><strong>See and download</strong><small class="muted">everything in this folder - without a login, and without changing anything</small></span></label>
                    <label><input type="radio" name="kind" value="drop" />
                        <span><strong>Letter box</strong><small class="muted">put files into this folder - without a login, and without seeing anything of what is in it</small></span></label>
                </fieldset>
                <div class="letter-box-fields" hidden>
                    <label class="field">
                        <span>What visitors read <small class="muted">(optional)</small></span>
                        <input name="label" type="text" maxlength="200" autocomplete="off" placeholder="Photos of the party" />
                    </label>
                    <label class="field">
                        <span>Takes at most</span>
                        <select name="maxBytes">
                            ${letterBoxSizes.map(size => html`<option value="${size.value}">${size.label}</option>`)}
                        </select>
                    </label>
                </div>`
            : html`<p>Anybody with the link can download this file - without a login, and without seeing or changing anything else.</p>`}
            <label class="field">
                <span>Works for</span>
                <select name="lifetime">
                    ${lifetimes.map(lifetime => html`<option value="${lifetime.value}">${lifetime.label}</option>`)}
                </select>
            </label>
            <label class="field">
                <span>Password <small class="muted">(optional)</small></span>
                <input name="password" type="password" autocomplete="new-password" spellcheck="false" />
            </label>`,

        ready:    form => form.addEventListener('change', () => {
            const fields = form.querySelector<HTMLElement>('.letter-box-fields');
            if (fields)
                fields.hidden = !isLetterBox(form);
        }),

        submit:   form => {

            const password  = valueOf(form, 'password');
            const label     = valueOf(form, 'label').trim();
            const maxBytes  = valueOf(form, 'maxBytes');

            return api.createShare(entry.path,
                                   expiryOf(valueOf(form, 'lifetime') as Lifetime),
                                   password === '' ? null : password,
                                   isLetterBox(form)
                                       ? { label: label === '' ? null : label, maxBytes: maxBytes === '' ? null : Number(maxBytes) }
                                       : null);

        }

    });

    if (share === null)
        return false;

    await secretDialog(share.kind === 'drop' ? `${entry.name} is a letter box` : `${entry.name} is shared`,
                       html`Copy the link now: it is shown only this once. Lost, it is taken back on <a href="/shares">Shared links</a>, and shared anew.`,
                       [ { label: 'The link', value: linkAddress(location.origin, share.link) } ],
                       `Works ${share.expires === null ? 'until it is taken back' : 'until ' + new Date(share.expires).toLocaleString() + ' (' + formatExpiry(share.expires) + ')'}${share.password ? ', with the password' : ''}.`);

    return true;

}

function isLetterBox(form: HTMLFormElement): boolean {
    return form.querySelector<HTMLInputElement>('input[name="kind"][value="drop"]')?.checked === true;
}
