import { api, type PasskeyInfo } from '../api/client.ts';
import { ask, formDialog, tell, valueOf } from '../dialog.ts';
import { formatAge } from '../format.ts';
import { html, must, render } from '../html.ts';
import { addPasskey, canUsePasskeys } from '../passkeys/passkeys.ts';
import { suggestName } from '../passkeys/encoding.ts';
import type { Page, PageContext } from '../router.ts';
import { session } from '../session.ts';
import { signedOut } from './signedOut.ts';

// The login signed in: its password, and its passkeys.

export const accountPage: Page = {

    title: 'Your login',

    async render(context) {

        const current = session.current;

        if (current === null)
            return;

        render(context.root, html`
            <section class="account">
                <h1><i class="fa-solid fa-user" aria-hidden="true"></i> ${current.login}</h1>
                ${current.groups.length > 0 ? html`<p class="muted">In ${current.groups.join(', ')}</p>` : ''}
                <div class="card">
                    <h2>Password</h2>
                    ${current.password === false
                          ? html`<p>This login has no password. Who administers the server can give it one.</p>`
                          : html`
                                <p class="muted">It is also what network drives, SFTP and sync clients sign in with: they need the new one, too.</p>
                                <button type="button" class="button" data-action="password">Change the password</button>`}
                </div>
                ${current.passkeys ? html`
                    <div class="card">
                        <h2>Passkeys</h2>
                        <p class="muted">Signing in here with a finger, a face or a PIN instead of the password. Nobody can be talked out of one on a page that only looks like this one.</p>
                        <div class="passkeys" aria-live="polite"></div>
                    </div>` : ''}
            </section>
        `);

        context.root.querySelector<HTMLButtonElement>('[data-action="password"]')?.addEventListener('click', () => void changePassword(context));

        if (current.passkeys)
            await loadPasskeys(context);

    }

};

async function changePassword(context: PageContext): Promise<void> {

    try
    {

        const ended = await formDialog<number>({
            title:    'Change the password',
            confirm:  'Change it',
            body:     html`
                <input type="hidden" name="username" autocomplete="username" value="${session.current?.login ?? ''}" />
                <label class="field">
                    <span>The password you have now</span>
                    <input name="current" type="password" autocomplete="current-password" />
                </label>
                <label class="field">
                    <span>The new one</span>
                    <input name="next" type="password" autocomplete="new-password" />
                </label>
                <label class="field">
                    <span>The new one once more</span>
                    <input name="again" type="password" autocomplete="new-password" />
                </label>
                <p class="muted small">Every other browser is signed out by it.</p>`,
            submit:   async form => {

                if (valueOf(form, 'next') !== valueOf(form, 'again'))
                    throw new Error('The new password is not the same twice.');

                return await api.changePassword(valueOf(form, 'current'), valueOf(form, 'next'));

            }
        });

        if (ended !== null)
            await ask('The password is changed',
                      ended > 0 ? `${ended} other session${ended === 1 ? ' was' : 's were'} signed out.` : 'You stay signed in here.',
                      [ { value: 'ok', label: 'OK', primary: true } ]);

    }
    catch (error)
    {
        if (!signedOut(context, error))
            throw error;
    }

}

async function loadPasskeys(context: PageContext): Promise<void> {

    const element = must<HTMLElement>(context.root, '.passkeys');

    let domain:    string | null;
    let passkeys:  PasskeyInfo[];

    try
    {
        ({ domain, passkeys } = await api.passkeys());
    }
    catch (error)
    {
        if (!signedOut(context, error))
            render(element, html`<div class="error-box">Your passkeys could not be read: ${error instanceof Error ? error.message : String(error)}</div>`);
        return;
    }

    const why = domain === null
                    ? 'New ones are made where this server is opened by its host name: a passkey is for a name, not for an address.'
                    : !canUsePasskeys()
                          ? 'This browser makes none here: it needs a connection over HTTPS, with a certificate it trusts.'
                          : session.current?.password === false
                                ? 'A login without a password makes none.'
                                : null;

    render(element, html`
        ${passkeys.length === 0
              ? html`<p>None yet.</p>`
              : html`
                    <ul class="versions">
                        ${passkeys.map(passkey => html`
                            <li>
                                <span class="version-what">
                                    <strong>${passkey.name}</strong>
                                    <small class="muted">for ${passkey.domain} · made ${formatAge(new Date(passkey.created))} · ${passkey.lastUsed === null ? 'never used' : `last used ${formatAge(new Date(passkey.lastUsed))}`}${passkey.synced ? ' · on all your devices' : ''}</small>
                                </span>
                                <button type="button" class="icon-button danger" data-id="${passkey.id}" title="Remove" aria-label="Remove the passkey ${passkey.name}"><i class="fa-solid fa-trash-can" aria-hidden="true"></i></button>
                            </li>`)}
                    </ul>`}
        ${why !== null
              ? html`<p class="muted">${why}</p>`
              : html`<button type="button" class="button" data-action="add"><i class="fa-solid fa-key" aria-hidden="true"></i> Add a passkey</button>`}
    `);

    element.onclick = async event => {

        const button = (event.target as Element).closest<HTMLButtonElement>('button');

        if (!button)
            return;

        try
        {

            if (button.dataset['action'] === 'add') {

                await formDialog({
                    title:    'Add a passkey',
                    confirm:  'Go on',
                    body:     html`
                        <label class="field">
                            <span>What to call it</span>
                            <input name="name" type="text" maxlength="64" autocomplete="off" value="${suggestName(navigator.userAgent)}" />
                        </label>
                        <label class="field">
                            <span>Your password</span>
                            <input name="password" type="password" autocomplete="current-password" />
                        </label>
                        <p class="muted small">The browser then asks where to keep the passkey: on this device, on your phone, or on a security key.</p>`,
                    submit:   async form => {
                        if (await addPasskey(valueOf(form, 'password'), valueOf(form, 'name').trim()) === null)
                            throw new Error('No passkey was made. Try again, or cancel.');
                        return true;
                    }
                });

            }

            else {

                const passkey = passkeys.find(passkey => passkey.id === button.dataset['id']);

                if (!passkey)
                    return;

                const answer = await ask('Remove the passkey?',
                                         html`Nobody signs in with <strong>${passkey.name}</strong> any more, and whoever is signed in with it is signed out${session.current?.via === 'passkey' ? ' - maybe you' : ''}.`,
                                         [ { value: 'remove', label: 'Remove', primary: true, danger: true } ]);

                if (answer !== 'remove')
                    return;

                await api.removePasskey(passkey.id);

            }

        }
        catch (error)
        {
            if (signedOut(context, error))
                return;
            await tell('That did not work', error);
        }

        await loadPasskeys(context);

    };

}
