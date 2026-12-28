import { api, type Kept, type TrashList } from '../api/client.ts';
import { parentOf } from '../api/paths.ts';
import { browserURL, iconFor } from '../browser/logic.ts';
import { ask, tell } from '../dialog.ts';
import { formatAge, formatBytes } from '../format.ts';
import { html, must, render } from '../html.ts';
import type { Page, PageContext } from '../router.ts';
import { signedOut } from './signedOut.ts';

// What was removed, wherever the login may look: brought back, or gone for good.

export const trashPage: Page = {

    title: 'Trash',

    async render(context) {

        render(context.root, html`
            <section class="trash">
                <div class="page-head">
                    <h1>Trash</h1>
                    <button type="button" class="button" data-action="empty" hidden><i class="fa-solid fa-trash-can" aria-hidden="true"></i> Empty the trash</button>
                </div>
                <p class="muted intro"></p>
                <div class="listing" aria-live="polite"><p class="muted loading">Loading …</p></div>
            </section>
        `);

        await load(context);

    }

};

async function load(context: PageContext): Promise<void> {

    const listing = must<HTMLElement>(context.root, '.listing');
    const empty   = must<HTMLButtonElement>(context.root, '[data-action="empty"]');

    let trash: TrashList;

    try
    {
        trash = await api.trash();
    }
    catch (error)
    {
        if (!signedOut(context, error))
            render(listing, html`<div class="error-box">The trash could not be read: ${error instanceof Error ? error.message : String(error)}</div>`);
        return;
    }

    must<HTMLElement>(context.root, '.intro').textContent = trash.keepDays > 0
        ? `What was removed stays here for ${trash.keepDays} day${trash.keepDays === 1 ? '' : 's'}, and is gone for good after that.`
        : 'This server keeps nothing that is removed.';

    empty.hidden = !trash.entries.some(entry => entry.canRestore);

    empty.onclick = async () => {

        const answer = await ask('Empty the trash?',
                                 'Everything you may change in it is gone for good, also what others removed from the folders you share with them.',
                                 [ { value: 'empty', label: 'Empty it', primary: true, danger: true } ]);

        if (answer === 'empty')
            await change(context, () => api.purgeTrash(null));

    };

    if (trash.entries.length === 0) {
        render(listing, html`
            <div class="empty">
                <i class="fa-regular fa-trash-can" aria-hidden="true"></i>
                <p>Nothing in the trash.</p>
            </div>`);
        return;
    }

    render(listing, html`
        <table class="entries">
            <thead>
                <tr>
                    <th class="col-icon"></th>
                    <th>What</th>
                    <th class="col-size">Size</th>
                    <th class="col-modified">Removed</th>
                    <th class="col-actions"><span class="visually-hidden">Actions</span></th>
                </tr>
            </thead>
            <tbody>
                ${trash.entries.map(entry => html`
                    <tr data-id="${entry.id}" data-path="${entry.path}" class="${entry.type === 'directory' ? 'folder' : 'file'}">
                        <td class="col-icon"><i class="fa-solid ${icon(entry)}" aria-hidden="true"></i></td>
                        <td class="col-name">
                            <span class="entry-name">${entry.name}</span>
                            <span class="muted small from">from <a href="${browserURL(parentOf(entry.path))}">${parentOf(entry.path)}</a>${entry.by !== null ? `, by ${entry.by}` : ''}</span>
                            <span class="entry-meta muted">${formatBytes(entry.size)} · ${formatAge(new Date(entry.until))}</span>
                        </td>
                        <td class="col-size">${formatBytes(entry.size)}</td>
                        <td class="col-modified" title="${new Date(entry.until).toLocaleString()}">${formatAge(new Date(entry.until))}</td>
                        <td class="col-actions">
                            ${entry.canRestore ? html`
                                <button type="button" class="icon-button" data-action="restore" title="Bring it back" aria-label="Bring ${entry.name} back"><i class="fa-solid fa-trash-arrow-up" aria-hidden="true"></i></button>
                                <button type="button" class="icon-button danger" data-action="purge" title="Remove for good" aria-label="Remove ${entry.name} for good"><i class="fa-solid fa-xmark" aria-hidden="true"></i></button>` : ''}
                        </td>
                    </tr>`)}
            </tbody>
        </table>`);

    listing.onclick = async event => {

        const button  = (event.target as Element).closest<HTMLElement>('button[data-action]');
        const row     = button?.closest<HTMLElement>('tr');
        const entry   = trash.entries.find(entry => entry.id === row?.dataset['id'] && entry.path === row.dataset['path']);

        if (!button || !entry)
            return;

        if (button.dataset['action'] === 'restore')
            await change(context, async () => {

                const back = await api.restoreTrash(entry.id);

                if (back.path !== entry.path)
                    await ask('Back, under another name',
                              html`There is something of the name <strong>${entry.name}</strong> by now. It is back as <strong>${back.path}</strong>.`,
                              [ { value: 'ok', label: 'OK', primary: true } ]);

            });

        if (button.dataset['action'] === 'purge') {

            const answer = await ask('Remove for good?',
                                     html`<strong>${entry.path}</strong> cannot be had back after that.`,
                                     [ { value: 'purge', label: 'Remove', primary: true, danger: true } ]);

            if (answer === 'purge')
                await change(context, () => api.purgeTrash(entry.id));

        }

    };

}

function icon(entry: Kept): string {
    return iconFor({ name: entry.name, path: entry.path, type: entry.type, modified: entry.modified, canWrite: false, canRemove: false });
}

async function change(context: PageContext, action: () => Promise<unknown>): Promise<void> {

    try
    {
        await action();
    }
    catch (error)
    {
        if (signedOut(context, error))
            return;
        await tell('That did not work', error);
    }

    await load(context);

}
