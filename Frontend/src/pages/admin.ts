import { api, ApiError, type AccountChange, type AdminAccount, type AdminAccounts, type AdminMount, type AdminMounts, type AdminPeers, type Grant } from '../api/client.ts';
import { describeGrants, parseGroups, parseSize, peerState, principalText, sizeText } from '../admin/logic.ts';
import { ask, formDialog, isTicked, secretDialog, tell, valueOf } from '../dialog.ts';
import { formatAge, formatBytes } from '../format.ts';
import { html, must, render, type HTMLFragment } from '../html.ts';
import type { Page, PageContext } from '../router.ts';
import { session } from '../session.ts';
import { signedOut } from './signedOut.ts';

// The administration: the logins, the shared folders and who may do what
// with them, and the other servers. A change asks for the password again
// where it was given a while ago.

export const adminPage: Page = {

    title: 'Administration',

    render(context) {
        return new Administration(context).start();
    }

};


/** What needs the password first asks for it, and is done then. Null where it was not given. */
async function confirmed<T>(action: () => Promise<T>): Promise<T | null> {

    try
    {
        return await action();
    }
    catch (error)
    {

        if (!(error instanceof ApiError && error.code === 'ConfirmPassword'))
            throw error;

        // Without a password there is only signing in again.
        if (session.current?.password === false)
            throw error;

        const given = await formDialog({
            title:    'Your password, once more',
            confirm:  'Go on',
            body:     html`
                <p>You have been signed in for a while. This makes sure that it is you who changes the server, and not whoever found this browser open.</p>
                <input type="hidden" name="username" autocomplete="username" value="${session.current?.login ?? ''}" />
                <label class="field">
                    <span>Password of ${session.current?.login ?? 'your login'}</span>
                    <input name="password" type="password" autocomplete="current-password" />
                </label>`,
            submit:   async form => { await api.admin.confirm(valueOf(form, 'password')); return true; }
        });

        return given === null ? null : await action();

    }

}

/** In a form: not confirmed is no reason to close it. */
async function confirmedInForm<T>(action: () => Promise<T>): Promise<T> {

    const result = await confirmed(async () => ({ done: await action() }));

    if (result === null)
        throw new Error('Nothing was changed: that needs your password.');

    return result.done;

}


class Administration {

    private accounts:  AdminAccounts | null = null;
    private mounts:    AdminMounts   | null = null;
    private peers:     AdminPeers    | null = null;

    constructor(private readonly context: PageContext) {}

    async start(): Promise<void> {

        render(this.context.root, html`
            <section class="admin">
                <h1>Administration</h1>

                <div class="page-head">
                    <h2>Logins</h2>
                    <button type="button" class="button" data-action="add-login"><i class="fa-solid fa-user-plus" aria-hidden="true"></i> Add a login</button>
                </div>
                <div class="listing logins" aria-live="polite"><p class="muted loading">Loading …</p></div>

                <div class="page-head">
                    <h2>Shared folders</h2>
                    <button type="button" class="button" data-action="add-mount"><i class="fa-solid fa-folder-plus" aria-hidden="true"></i> Share a folder</button>
                </div>
                <p class="muted">Folders of the server that logins and groups see beside their own files.</p>
                <div class="listing mounts" aria-live="polite"><p class="muted loading">Loading …</p></div>

                <div class="page-head">
                    <h2>Other servers</h2>
                    <span>
                        <button type="button" class="button" data-action="sync-peers" hidden><i class="fa-solid fa-rotate" aria-hidden="true"></i> Ask them now</button>
                        <button type="button" class="button" data-action="add-peer"><i class="fa-solid fa-server" aria-hidden="true"></i> Add a server</button>
                    </span>
                </div>
                <p class="muted">Servers that keep the same files, logins and links as this one. Each is told of the other.</p>
                <div class="listing peers" aria-live="polite"><p class="muted loading">Loading …</p></div>
            </section>
        `);

        this.context.root.querySelector('.admin')!.addEventListener('click', event => void this.onClick(event));

        await this.load();

    }

    private async load(): Promise<void> {

        try
        {
            [ this.accounts, this.mounts, this.peers ] = await Promise.all([ api.admin.accounts(), api.admin.mounts(), api.admin.peers() ]);
        }
        catch (error)
        {

            if (signedOut(this.context, error))
                return;

            render(this.context.root, html`<div class="error-box">${error instanceof Error ? error.message : String(error)}</div>`);
            return;

        }

        this.drawAccounts(this.accounts);
        this.drawMounts(this.mounts);
        this.drawPeers(this.peers);

    }


    // -----------------------------------------------------------------------
    // Drawing
    // -----------------------------------------------------------------------

    private drawAccounts(all: AdminAccounts): void {

        render(must<HTMLElement>(this.context.root, '.logins'), html`
            <table class="entries">
                <thead><tr><th>Login</th><th>Signs in with</th><th class="col-size">In /home</th><th class="col-actions"><span class="visually-hidden">Actions</span></th></tr></thead>
                <tbody>
                    ${all.accounts.map(account => html`
                        <tr data-login="${account.login}">
                            <td class="col-name">
                                <span class="entry-name">${account.login}</span>
                                ${account.groups.map(group => html`<span class="tag"${group === all.group ? html` title="Administers the server"` : ''}>@${group}</span>`)}
                                <span class="entry-meta muted">${formatBytes(account.used)}${account.quota !== null ? ` of ${formatBytes(account.quota)}` : ''}</span>
                            </td>
                            <td class="muted small">${signsInWith(account)}</td>
                            <td class="col-size">${formatBytes(account.used)}${account.quota !== null ? ` of ${formatBytes(account.quota)}` : ''}</td>
                            <td class="col-actions">
                                <button type="button" class="icon-button" data-action="edit-login" title="Groups and quota" aria-label="Change groups and quota of ${account.login}"><i class="fa-solid fa-pen" aria-hidden="true"></i></button>
                                <button type="button" class="icon-button" data-action="password" title="A new password" aria-label="Give ${account.login} a new password"><i class="fa-solid fa-key" aria-hidden="true"></i></button>
                                <button type="button" class="icon-button" data-action="sign-out" title="Sign out everywhere" aria-label="Sign ${account.login} out of every browser" ${account.sessions === 0 ? 'disabled' : ''}><i class="fa-solid fa-right-from-bracket" aria-hidden="true"></i></button>
                                <button type="button" class="icon-button danger" data-action="remove-login" title="Remove" aria-label="Remove ${account.login}" ${account.login === session.current?.login ? 'disabled' : ''}><i class="fa-solid fa-trash-can" aria-hidden="true"></i></button>
                            </td>
                        </tr>`)}
                </tbody>
            </table>`);

    }

    private drawMounts(all: AdminMounts): void {

        render(must<HTMLElement>(this.context.root, '.mounts'), all.mounts.length === 0
            ? html`<p class="muted loading">None yet: every login sees its own files only.</p>`
            : html`
                <table class="entries">
                    <thead><tr><th>Folder</th><th>Who</th><th class="col-actions"><span class="visually-hidden">Actions</span></th></tr></thead>
                    <tbody>
                        ${all.mounts.map(mount => html`
                            <tr data-path="${mount.path}">
                                <td class="col-name">
                                    <span class="entry-name">${mount.path}</span>
                                    ${mount.available ? '' : html`<span class="tag bad">not there</span>`}
                                    <span class="muted small from">${mount.directory}</span>
                                </td>
                                <td class="small">${describeGrants(mount.grants)}</td>
                                <td class="col-actions">
                                    <button type="button" class="icon-button" data-action="grants" title="Who may do what" aria-label="Who may do what with ${mount.path}"><i class="fa-solid fa-user-lock" aria-hidden="true"></i></button>
                                    <button type="button" class="icon-button danger" data-action="remove-mount" title="Share it no longer" aria-label="Share ${mount.path} no longer"><i class="fa-solid fa-trash-can" aria-hidden="true"></i></button>
                                </td>
                            </tr>`)}
                    </tbody>
                </table>`);

    }

    private drawPeers(all: AdminPeers): void {

        must<HTMLElement>(this.context.root, '[data-action="add-peer"]').  hidden = !all.available;
        must<HTMLElement>(this.context.root, '[data-action="sync-peers"]').hidden = all.peers.length === 0;

        const labels = { new: 'not heard of yet', good: 'the same as here', behind: 'behind', away: 'does not answer' };

        render(must<HTMLElement>(this.context.root, '.peers'), all.peers.length === 0
            ? html`<p class="muted loading">${all.available ? 'None: this is the only one.' : 'This server does not replicate.'}</p>`
            : html`
                <table class="entries">
                    <thead><tr><th>Server</th><th>State</th><th class="col-actions"><span class="visually-hidden">Actions</span></th></tr></thead>
                    <tbody>
                        ${all.peers.map(peer => {
                            const state = peerState(peer);
                            return html`
                                <tr data-peer="${peer.name}">
                                    <td class="col-name">
                                        <span class="entry-name">${peer.name}</span>
                                        <span class="muted small from">${peer.url}</span>
                                    </td>
                                    <td class="small">
                                        <span class="tag state-${state}">${labels[state]}${state === 'behind' ? ` by ${peer.behind}` : ''}</span>
                                        <span class="muted from">${peer.lastError ?? (peer.lastContact !== null ? `asked ${formatAge(new Date(peer.lastContact))}` : '')}${peer.conflicts > 0 ? ` · ${peer.conflicts} conflict${peer.conflicts === 1 ? '' : 's'}` : ''}</span>
                                    </td>
                                    <td class="col-actions">
                                        <button type="button" class="icon-button danger" data-action="remove-peer" title="Remove" aria-label="Remove the server ${peer.name}"><i class="fa-solid fa-trash-can" aria-hidden="true"></i></button>
                                    </td>
                                </tr>`;
                        })}
                    </tbody>
                </table>`);

    }


    // -----------------------------------------------------------------------
    // Changing
    // -----------------------------------------------------------------------

    private async onClick(event: Event): Promise<void> {

        const button = (event.target as Element).closest<HTMLButtonElement>('button[data-action]');

        if (!button || button.disabled)
            return;

        const row      = button.closest<HTMLElement>('tr');
        const account  = this.accounts?.accounts.find(account => account.login === row?.dataset['login']);
        const mount    = this.mounts?.mounts.find(mount => mount.path === row?.dataset['path']);
        const peer     = row?.dataset['peer'];

        button.disabled = true;

        try
        {

            switch (button.dataset['action'])
            {
                case 'add-login':     await this.addLogin();                       break;
                case 'edit-login':    if (account) await this.editLogin(account);   break;
                case 'password':      if (account) await this.newPassword(account); break;
                case 'sign-out':      if (account) await confirmed(() => api.admin.endSessions(account.login)); break;
                case 'remove-login':  if (account) await this.removeLogin(account); break;
                case 'add-mount':     await this.addMount();                       break;
                case 'grants':        if (mount) await this.grants(mount);          break;
                case 'remove-mount':  if (mount) await this.removeMount(mount);     break;
                case 'add-peer':      await this.addPeer();                        break;
                case 'remove-peer':   if (peer) await this.removePeer(peer);        break;
                case 'sync-peers':    await this.syncPeers();                      break;
                default:              return;
            }

        }
        catch (error)
        {
            if (signedOut(this.context, error))
                return;
            await tell('That did not work', error);
        }
        finally
        {
            button.disabled = false;
        }

        await this.load();

    }

    private async addLogin(): Promise<void> {

        const made = await formDialog<AdminAccount>({
            title:    'Add a login',
            confirm:  'Add it',
            body:     html`
                <label class="field">
                    <span>Login</span>
                    <input name="login" type="text" autocomplete="off" autocapitalize="none" spellcheck="false" />
                    <small class="muted">Lower-case letters, digits, “.”, “-” and “_”.</small>
                </label>
                ${this.groupsField([])}
                ${quotaField(null)}
                ${this.passwordFields()}`,
            ready:    wirePasswordFields,
            submit:   async form => confirmedInForm(() => api.admin.addAccount(valueOf(form, 'login').trim(), {
                                                                ...passwordOf(form),
                                                                groups:  parseGroups(valueOf(form, 'groups')),
                                                                quota:   quotaOf(form)
                                                            }))
        });

        if (made)
            await showPassword(made);

    }

    private async editLogin(account: AdminAccount): Promise<void> {

        await formDialog({
            title:    account.login,
            confirm:  'Change it',
            body:     html`${this.groupsField(account.groups)}${quotaField(account.quota)}`,
            submit:   form => confirmedInForm(() => api.admin.changeAccount(account.login, { groups: parseGroups(valueOf(form, 'groups')), quota: quotaOf(form) }))
        });

    }

    private async newPassword(account: AdminAccount): Promise<void> {

        const changed = await formDialog<AdminAccount>({
            title:    `A new password for ${account.login}`,
            confirm:  'Set it',
            body:     html`${this.passwordFields()}<p class="muted small">The old one works no more, and every browser it signed in is signed out.</p>`,
            ready:    wirePasswordFields,
            submit:   form => confirmedInForm(() => api.admin.changeAccount(account.login, passwordOf(form)))
        });

        if (changed)
            await showPassword(changed);

    }

    private async removeLogin(account: AdminAccount): Promise<void> {

        const answer = await ask('Remove the login?',
                                 html`<strong>${account.login}</strong> signs in nowhere any more; its keys, passkeys and links are gone. Its files stay on the server's disk.`,
                                 [ { value: 'remove', label: 'Remove', primary: true, danger: true } ]);

        if (answer === 'remove')
            await confirmed(() => api.admin.removeAccount(account.login));

    }

    private async addMount(): Promise<void> {

        const directory = this.mounts?.dataDirectory ?? '';

        await formDialog({
            title:    'Share a folder',
            confirm:  'Share it',
            wide:     true,
            body:     html`
                <label class="field">
                    <span>Its name for the logins</span>
                    <input name="path" type="text" autocomplete="off" spellcheck="false" value="/" />
                </label>
                <label class="field">
                    <span>The folder on the server</span>
                    <input name="directory" type="text" autocomplete="off" spellcheck="false" />
                    <small class="muted">Below ${directory}. Any other folder is shared on the server's command line: mount add.</small>
                </label>
                <label class="check"><input type="checkbox" name="create" checked /> Make it, if it is not there</label>
                ${this.grantFields([])}`,
            ready:    wireGrantFields,
            submit:   form => confirmedInForm(() => api.admin.addMount(valueOf(form, 'path').trim(), valueOf(form, 'directory').trim(), isTicked(form, 'create'), grantsOf(form)))
        });

    }

    private async grants(mount: AdminMount): Promise<void> {

        await formDialog({
            title:    `Who may do what with ${mount.path}`,
            confirm:  'Change it',
            wide:     true,
            body:     this.grantFields(mount.grants),
            ready:    wireGrantFields,
            submit:   form => confirmedInForm(() => api.admin.setGrants(mount.path, grantsOf(form)))
        });

    }

    private async removeMount(mount: AdminMount): Promise<void> {

        const answer = await ask('Share the folder no longer?',
                                 html`Nobody sees <strong>${mount.path}</strong> any more. What is in it stays in ${mount.directory}.`,
                                 [ { value: 'remove', label: 'Share it no longer', primary: true, danger: true } ]);

        if (answer === 'remove')
            await confirmed(() => api.admin.removeMount(mount.path));

    }

    private async addPeer(): Promise<void> {

        const added = await formDialog<AdminPeers & { given: string }>({
            title:    'Add a server',
            confirm:  'Add it',
            wide:     true,
            body:     html`
                <p class="muted">Begin at either of the two. The first makes a secret up; the other one is given it.</p>
                <label class="field"><span>What to call it here</span><input name="name" type="text" autocomplete="off" spellcheck="false" /></label>
                <label class="field"><span>Its address</span><input name="url" type="url" autocomplete="off" spellcheck="false" placeholder="https://files-b.example.org:8443/" /></label>
                <label class="field"><span>The secret <small class="muted">(empty to make one up)</small></span><input name="secret" type="password" autocomplete="off" spellcheck="false" /></label>
                <label class="field"><span>SHA-256 of its certificate <small class="muted">(only where it is self-signed)</small></span><input name="certificate" type="text" autocomplete="off" spellcheck="false" /></label>`,
            submit:   async form => {

                const secret       = valueOf(form, 'secret').trim();
                const certificate  = valueOf(form, 'certificate').trim();
                const name         = valueOf(form, 'name').trim();

                return { ...await confirmedInForm(() => api.admin.addPeer({ name,
                                                                            url:  valueOf(form, 'url').trim(),
                                                                            ...(secret      !== '' ? { secret }      : {}),
                                                                            ...(certificate !== '' ? { certificate } : {}) })),
                         given: name };

            }
        });

        if (added?.secret)
            await secretDialog(`Now add this server at ${added.given}`,
                               'There, in the same place, with these. The secret is shown only this once.',
                               [ { label: 'The address of this server', value: added.url },
                                 { label: 'The secret',                 value: added.secret },
                                 ...(added.certificate !== null ? [ { label: 'SHA-256 of its certificate', value: added.certificate } ] : []) ]);

    }

    private async removePeer(name: string): Promise<void> {

        const answer = await ask('Remove the server?',
                                 html`This one asks <strong>${name}</strong> for nothing any more, and tells it nothing. What both have stays at both.`,
                                 [ { value: 'remove', label: 'Remove', primary: true, danger: true } ]);

        if (answer === 'remove')
            await confirmed(() => api.admin.removePeer(name));

    }

    private async syncPeers(): Promise<void> {

        const asked = await confirmed(() => api.admin.syncPeers());

        if (asked?.problem)
            await tell('Not every server answered', asked.problem);

    }


    // -----------------------------------------------------------------------
    // Fields
    // -----------------------------------------------------------------------

    private groupsField(groups: string[]): HTMLFragment {

        const administrators = this.accounts?.group ?? '';

        return html`
            <label class="field">
                <span>Groups <small class="muted">(optional)</small></span>
                <input name="groups" type="text" autocomplete="off" autocapitalize="none" spellcheck="false" value="${groups.join(', ')}" placeholder="family, friends" />
                <small class="muted">Whoever is in “${administrators}” administers this server.</small>
            </label>`;

    }

    private passwordFields(): HTMLFragment {

        return html`
            <label class="check"><input type="checkbox" name="generate" checked /> Make a password up, and show it once</label>
            <label class="field" hidden>
                <span>Password</span>
                <input name="password" type="password" autocomplete="new-password" />
                <small class="muted">At least ${this.accounts?.minPasswordLength ?? 8} characters.</small>
            </label>`;

    }

    private grantFields(grants: Grant[]): HTMLFragment {

        const accounts    = this.accounts?.accounts ?? [];
        const groups      = [...new Set(accounts.flatMap(account => account.groups))].sort();
        const principals  = [ '*', ...groups.map(group => `@${group}`), ...accounts.map(account => account.login) ];

        // Two empty ones: that is what most folders need.
        const rows        = [ ...grants, ...Array.from({ length: grants.length === 0 ? 2 : 1 }, () => ({ principal: '', access: 'rw' as const })) ];

        return html`
            <fieldset class="grants">
                <legend>Who may</legend>
                ${rows.map(grant => html`
                    <div class="grant">
                        <input name="principal" type="text" list="principals" autocomplete="off" autocapitalize="none" spellcheck="false" value="${grant.principal}" placeholder="a login, @group or *" aria-label="Who" />
                        <select name="access" aria-label="What">
                            <option value="rw" ${grant.access === 'rw' ? 'selected' : ''}>read and change</option>
                            <option value="r"  ${grant.access === 'r'  ? 'selected' : ''}>only read</option>
                        </select>
                        <button type="button" class="icon-button danger" data-grant="remove" title="Not any more" aria-label="Not any more"><i class="fa-solid fa-xmark" aria-hidden="true"></i></button>
                    </div>`)}
                <button type="button" class="link-button" data-grant="add">Another one</button>
                <datalist id="principals">${principals.map(principal => html`<option value="${principal}">${principalText(principal)}</option>`)}</datalist>
            </fieldset>`;

    }

}


function signsInWith(account: AdminAccount): string {

    const ways = [ account.password     ? 'password' : '',
                   account.passkeys > 0 ? `${account.passkeys} passkey${account.passkeys === 1 ? '' : 's'}` : '',
                   account.sshKeys  > 0 ? `${account.sshKeys} SSH key${account.sshKeys === 1 ? '' : 's'}`   : '',
                   account.totp         ? 'one-time passwords' : '' ].filter(way => way !== '').join(', ') || 'nothing: it cannot';

    return account.sessions > 0 ? `${ways} · signed in now` : ways;

}

function quotaField(quota: number | null): HTMLFragment {
    return html`
        <label class="field">
            <span>May keep in /home <small class="muted">(empty for as much as fits)</small></span>
            <input name="quota" type="text" autocomplete="off" spellcheck="false" value="${sizeText(quota)}" placeholder="10G" />
        </label>`;
}

function quotaOf(form: HTMLFormElement): number | null {

    const quota = parseSize(valueOf(form, 'quota'));

    if (quota === undefined)
        throw new Error(`“${valueOf(form, 'quota')}” is no size such as 500M or 10G.`);

    return quota;

}

function passwordOf(form: HTMLFormElement): AccountChange {

    if (isTicked(form, 'generate'))
        return { generate: true };

    if (valueOf(form, 'password') === '')
        throw new Error('A password, please - or have one made up.');

    return { password: valueOf(form, 'password') };

}

function wirePasswordFields(form: HTMLFormElement): void {
    form.querySelector('[name="generate"]')!.addEventListener('change', () => {
        form.querySelector<HTMLElement>('[name="password"]')!.closest<HTMLElement>('.field')!.hidden = isTicked(form, 'generate');
    });
}

async function showPassword(account: AdminAccount): Promise<void> {
    if (account.generated)
        await secretDialog(`The password of ${account.login}`,
                           'It is shown only this once. Hand it over some way nobody else reads; it is changed under “Your login”.',
                           [ { label: 'Password', value: account.generated } ]);
}

function wireGrantFields(form: HTMLFormElement): void {

    form.querySelector('.grants')!.addEventListener('click', event => {

        const button = (event.target as Element).closest<HTMLElement>('[data-grant]');
        const rows   = form.querySelectorAll<HTMLElement>('.grant');

        if (button?.dataset['grant'] === 'add') {
            const row = rows[rows.length - 1]!.cloneNode(true) as HTMLElement;
            row.querySelector('input')!.value = '';
            rows[rows.length - 1]!.after(row);
            row.querySelector('input')!.focus();
        }

        // The last one stays, empty: the next is a copy of it.
        if (button?.dataset['grant'] === 'remove') {
            if (rows.length > 1)
                button.closest('.grant')!.remove();
            else
                rows[0]!.querySelector('input')!.value = '';
        }

    });

}

function grantsOf(form: HTMLFormElement): Grant[] {
    return [...form.querySelectorAll<HTMLElement>('.grant')].
               map(row => ({ principal:  row.querySelector('input')!.value.trim(),
                             access:     row.querySelector('select')!.value as Grant['access'] })).
               filter(grant => grant.principal !== '');
}
