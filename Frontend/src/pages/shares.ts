import { api, type Share } from '../api/client.ts';
import { nameOf, parentOf } from '../api/paths.ts';
import { browserURL } from '../browser/logic.ts';
import { ask } from '../dialog.ts';
import { formatAge, formatBytes } from '../format.ts';
import { html, must, render } from '../html.ts';
import type { Page, PageContext } from '../router.ts';
import { formatExpiry } from '../shares/logic.ts';
import { signedOut } from './signedOut.ts';

// The links of the login signed in: what each shares, until when, and
// taking one back. The links themselves are not here - the server keeps
// only their hashes, and showed each once, when it was made.

export const sharesPage: Page = {

    title: 'Shared links',

    async render(context) {

        render(context.root, html`
            <section class="shares">
                <h1>Shared links</h1>
                <p class="muted">What you gave a link to, for people without a login. A link is shown once, when it is made; one that is lost is taken back here and made anew.</p>
                <div class="listing" aria-live="polite"><p class="muted loading">Loading …</p></div>
            </section>
        `);

        await load(context);

    }

};

async function load(context: PageContext): Promise<void> {

    const listing = must<HTMLElement>(context.root, '.listing');

    let shares: Share[];

    try
    {
        shares = await api.shares();
    }
    catch (error)
    {

        if (signedOut(context, error))
            return;

        render(listing, html`<div class="error-box">The links could not be read: ${error instanceof Error ? error.message : String(error)}</div>`);
        return;

    }

    if (shares.length === 0) {
        render(listing, html`
            <div class="empty">
                <i class="fa-solid fa-share-nodes" aria-hidden="true"></i>
                <p>No links yet. Share a file or folder with <i class="fa-solid fa-share-nodes" aria-label="the share button"></i> in <a href="/files">Files</a>.</p>
            </div>`);
        return;
    }

    render(listing, html`
        <table class="entries">
            <thead>
                <tr>
                    <th>What</th>
                    <th class="col-modified">Made</th>
                    <th>Works</th>
                    <th class="col-actions"><span class="visually-hidden">Actions</span></th>
                </tr>
            </thead>
            <tbody>
                ${shares.map(share => {
                    const expiry = formatExpiry(share.expires);
                    return html`
                        <tr data-id="${share.id}" class="${expiry === 'expired' ? 'expired' : ''}">
                            <td class="col-name">
                                <a class="entry-name" href="${browserURL(parentOf(share.path))}" title="${share.path}">${nameOf(share.path) || share.path}</a>
                                ${share.kind === 'drop' ? html`<span class="tag" title="A letter box: whoever has the link puts files in, and sees nothing">letter box</span>` : ''}
                                ${share.kind === 'drop' ? html`<span class="muted small from">${share.label ? `“${share.label}” · ` : ''}${formatBytes(share.received ?? 0)} arrived${share.maxBytes != null ? ` of ${formatBytes(share.maxBytes)} at most` : ''}</span>` : ''}
                                <span class="entry-meta muted">${share.path}</span>
                            </td>
                            <td class="col-modified" title="${new Date(share.created).toLocaleString()}">${formatAge(new Date(share.created))}</td>
                            <td title="${share.expires !== null ? new Date(share.expires).toLocaleString() : ''}">
                                ${expiry === 'never' ? 'until taken back' : expiry === 'expired' ? html`<span class="tag">expired</span>` : 'until ' + expiry}
                                ${share.password ? html` <i class="fa-solid fa-lock" title="With a password" aria-label="with a password"></i>` : ''}
                            </td>
                            <td class="col-actions">
                                <button type="button" class="icon-button danger" data-action="revoke" title="Take the link back" aria-label="Take back the link to ${share.path}"><i class="fa-solid fa-link-slash" aria-hidden="true"></i></button>
                            </td>
                        </tr>`;
                })}
            </tbody>
        </table>`);

    // A property, not a listener: every load replaces the one before.
    listing.onclick = async event => {

        const row = (event.target as Element).closest<HTMLElement>('[data-action="revoke"]')?.closest<HTMLElement>('tr');
        const share = shares.find(share => share.id === row?.dataset['id']);

        if (!share)
            return;

        const answer = await ask('Take the link back?',
                                 html`Whoever has the link to <strong>${share.path}</strong> cannot use it any more.`,
                                 [ { value: 'revoke', label: 'Take back', primary: true, danger: true } ]);

        if (answer !== 'revoke')
            return;

        try
        {
            await api.removeShare(share.id);
        }
        catch (error)
        {
            if (signedOut(context, error))
                return;
            await ask('That did not work', error instanceof Error ? error.message : String(error), [ { value: 'ok', label: 'OK', primary: true } ]);
        }

        await load(context);

    };

}
