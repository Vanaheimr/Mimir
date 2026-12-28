import { api, ApiError, type Entry, type SharedEntry, type SharedInfo } from '../api/client.ts';
import { segmentsOf } from '../api/paths.ts';
import { iconFor, previewKind, sortEntries } from '../browser/logic.ts';
import { formatAge, formatBytes } from '../format.ts';
import { html, must, render, type HTMLFragment } from '../html.ts';
import type { Page, PageContext } from '../router.ts';
import { formatExpiry, pathFromSharedURL, sharedURL } from '../shares/logic.ts';
import { enqueueForLetterBox } from '../uploads.ts';
import { whatWasDropped } from '../uploads/found.ts';
import { folderOf } from '../uploads/logic.ts';

// The page of a link, for whoever has it - no login needed: the shared file
// to download, or the shared folder to look through. A link with a password
// asks for it first; the server then remembers it for this browser. A letter
// box takes files, and shows nothing.

export const sharedPage: Page = {

    title: 'Shared with you',

    render(context) {
        return show(context);
    }

};

/** What the file browser's helpers take: a shared entry, for which nothing may be changed. */
function asEntry(entry: SharedEntry): Entry {
    return { ...entry, canWrite: false, canRemove: false };
}

async function show(context: PageContext): Promise<void> {

    const where = pathFromSharedURL(context.url.pathname);

    if (where === null)
        return gone(context);

    let info: SharedInfo;

    try
    {
        info = await api.shared.info(where.token);
    }
    catch (error)
    {
        return error instanceof ApiError && error.status === 404
                   ? gone(context)
                   : failed(context, error);
    }

    if (info.locked)
        return askPassword(context, where.token);

    if (info.kind === 'drop')
        return showLetterBox(context, where.token, info);

    const entry = info.entry!;

    document.title = entry.name + document.title.slice(document.title.indexOf(' · '));

    return entry.type === 'file'
               ? showFile(context, where.token, entry, info)
               : showFolder(context, where.token, where.path, entry, info);

}


function showLetterBox(context: PageContext, token: string, info: SharedInfo): void {

    const label = info.label ?? 'Send files';

    document.title = label + document.title.slice(document.title.indexOf(' · '));

    render(context.root, html`
        <section class="card shared letter-box">
            <h1><i class="fa-solid fa-inbox" aria-hidden="true"></i> ${label}</h1>
            <p>Files you put in here arrive at whoever gave you this link. Nobody else with the link sees them, and neither do you: what is in cannot be had back, or changed.</p>
            <div class="drop-zone">
                <i class="fa-solid fa-cloud-arrow-up" aria-hidden="true"></i>
                <p>Drop files or folders here</p>
                <p>
                    <button type="button" class="button primary" data-pick="files">Choose files</button>
                    <button type="button" class="button" data-pick="folder">Choose a folder</button>
                </p>
                <input type="file" name="files" multiple hidden />
                <input type="file" name="folder" webkitdirectory hidden />
            </div>
            ${expiryNote(info)}
        </section>
    `);

    const zone = must<HTMLElement>(context.root, '.drop-zone');

    for (const pick of [ 'files', 'folder' ]) {

        const input   = must<HTMLInputElement>(zone, `input[name="${pick}"]`);
        const button  = must<HTMLButtonElement>(zone, `[data-pick="${pick}"]`);

        button.hidden = pick === 'folder' && !('webkitdirectory' in input);
        button.addEventListener('click', () => input.click());

        input.addEventListener('change', () => {
            enqueueForLetterBox(token, { files: [...(input.files ?? [])].map(file => ({ file, folder: folderOf(file.webkitRelativePath) })) });
            input.value = '';
        });

    }

    for (const type of [ 'dragenter', 'dragover' ] as const)
        zone.addEventListener(type, event => {
            event.preventDefault();
            zone.classList.add('dragging');
        });

    zone.addEventListener('dragleave', () => zone.classList.remove('dragging'));

    zone.addEventListener('drop', async event => {
        event.preventDefault();
        zone.classList.remove('dragging');
        if (event.dataTransfer)
            enqueueForLetterBox(token, await whatWasDropped(event.dataTransfer));
    });

}

function showFile(context: PageContext, token: string, entry: SharedEntry, info: SharedInfo): void {

    const kind  = previewKind(asEntry(entry));
    const url   = api.shared.fileURL(token, '/');

    render(context.root, html`
        <section class="card shared">
            <h1><i class="fa-solid ${iconFor(asEntry(entry))}" aria-hidden="true"></i> ${entry.name}</h1>
            <p class="muted">${entry.size !== undefined ? formatBytes(entry.size) : ''} · changed ${formatAge(new Date(entry.modified))}</p>
            ${kind === 'image' ? html`<img class="shared-preview" src="${url}" alt="${entry.name}" />` : ''}
            ${kind === 'video' ? html`<video class="shared-preview" src="${url}" controls></video>` : ''}
            ${kind === 'audio' ? html`<audio class="shared-preview" src="${url}" controls></audio>` : ''}
            <p><a class="button primary" href="${api.shared.fileURL(token, '/', true)}" download><i class="fa-solid fa-download" aria-hidden="true"></i> Download</a></p>
            ${expiryNote(info)}
        </section>
    `);

}

async function showFolder(context: PageContext, token: string, path: string, root: SharedEntry, info: SharedInfo): Promise<void> {

    render(context.root, html`
        <section class="browser shared">
            <nav class="crumbs" aria-label="Folder">${crumbs(token, path, root.name)}</nav>
            <div class="listing" aria-live="polite"><p class="muted loading">Loading …</p></div>
            ${expiryNote(info)}
        </section>
    `);

    const listing = must<HTMLElement>(context.root, '.listing');

    try
    {

        const folder   = await api.shared.list(token, path);
        const entries  = sortEntries((folder.entries ?? []).map(asEntry), 'name', 'asc');

        render(listing, entries.length === 0
            ? html`<div class="empty"><i class="fa-regular fa-folder-open" aria-hidden="true"></i><p>Nothing here.</p></div>`
            : html`
                <table class="entries">
                    <thead>
                        <tr>
                            <th class="col-icon"></th>
                            <th>Name</th>
                            <th class="col-size">Size</th>
                            <th class="col-modified">Modified</th>
                            <th class="col-actions"><span class="visually-hidden">Actions</span></th>
                        </tr>
                    </thead>
                    <tbody>${entries.map(entry => row(token, entry))}</tbody>
                </table>`);

    }
    catch (error)
    {

        if (error instanceof ApiError && error.status === 401)
            return askPassword(context, token);

        render(listing, html`<div class="error-box">${error instanceof ApiError && error.status === 404
                                                         ? `There is no folder ${path} here.`
                                                         : `This folder could not be read: ${error instanceof Error ? error.message : String(error)}`}</div>`);

    }

}

function row(token: string, entry: Entry): HTMLFragment {

    const folder    = entry.type === 'directory';
    const modified  = new Date(entry.modified);

    // A file the browser can show safely opens in a tab of its own - the
    // server sends it in a sandbox; every other file is a download.
    const name = folder
                     ? html`<a class="entry-name" href="${sharedURL(token, entry.path)}">${entry.name}</a>`
                     : previewKind(entry) !== null
                           ? html`<a class="entry-name" href="${api.shared.fileURL(token, entry.path)}" target="_blank" rel="noopener">${entry.name}</a>`
                           : html`<a class="entry-name" href="${api.shared.fileURL(token, entry.path, true)}" download>${entry.name}</a>`;

    return html`
        <tr class="${folder ? 'folder' : 'file'}">
            <td class="col-icon"><i class="fa-solid ${iconFor(entry)}" aria-hidden="true"></i></td>
            <td class="col-name">
                ${name}
                <span class="entry-meta muted">${[entry.size !== undefined ? formatBytes(entry.size) : '', formatAge(modified)].filter(part => part !== '').join(' · ')}</span>
            </td>
            <td class="col-size">${entry.size !== undefined ? formatBytes(entry.size) : ''}</td>
            <td class="col-modified" title="${modified.toLocaleString()}">${formatAge(modified)}</td>
            <td class="col-actions">
                ${!folder ? html`<a class="icon-button" href="${api.shared.fileURL(token, entry.path, true)}" download title="Download" aria-label="Download ${entry.name}"><i class="fa-solid fa-download" aria-hidden="true"></i></a>` : ''}
            </td>
        </tr>`;

}

function crumbs(token: string, path: string, rootName: string): HTMLFragment {

    const segments  = segmentsOf(path);
    const trail     = [ { name: rootName, path: '/' },
                        ...segments.map((segment, index) => ({ name: segment, path: '/' + segments.slice(0, index + 1).join('/') })) ];

    return html`<ol>${trail.map((crumb, index) => html`
        <li>${index === trail.length - 1
                  ? html`<span aria-current="page">${index === 0 ? html`<i class="fa-solid fa-share-nodes" aria-hidden="true"></i> ` : ''}${crumb.name}</span>`
                  : html`<a href="${sharedURL(token, crumb.path)}">${index === 0 ? html`<i class="fa-solid fa-share-nodes" aria-hidden="true"></i> ` : ''}${crumb.name}</a>`}</li>`)}
    </ol>`;

}

function expiryNote(info: SharedInfo): HTMLFragment {

    return info.expires === null
               ? html``
               : html`<p class="muted shared-expiry"><i class="fa-regular fa-clock" aria-hidden="true"></i> This link works until ${new Date(info.expires).toLocaleString()} (${formatExpiry(info.expires)}).</p>`;

}


function askPassword(context: PageContext, token: string): void {

    document.title = 'Password' + document.title.slice(document.title.indexOf(' · '));

    render(context.root, html`
        <section class="card shared">
            <h1><i class="fa-solid fa-lock" aria-hidden="true"></i> This link asks for a password</h1>
            <p class="muted">Whoever gave you the link knows it.</p>
            <form class="unlock" novalidate>
                <label class="field">
                    <span>Password</span>
                    <input name="password" type="password" autocomplete="off" required />
                    <small class="field-error" hidden></small>
                </label>
                <button type="submit" class="button primary">Open</button>
            </form>
        </section>
    `);

    const form   = must<HTMLFormElement>(context.root, 'form');
    const input  = must<HTMLInputElement>(form, 'input');
    const error  = must<HTMLElement>(form, '.field-error');

    input.focus();

    form.addEventListener('submit', async event => {

        event.preventDefault();

        const button = must<HTMLButtonElement>(form, 'button');
        button.disabled = true;

        try
        {
            await api.shared.unlock(token, input.value);
            await show(context);
        }
        catch (problem)
        {

            if (problem instanceof ApiError && problem.status === 404)
                return gone(context);

            error.textContent  = problem instanceof ApiError && problem.status === 401 ? 'That is not the password.' : problem instanceof Error ? problem.message : String(problem);
            error.hidden       = false;
            button.disabled    = false;
            input.select();

        }

    });

}

function gone(context: PageContext): void {

    document.title = 'Link' + document.title.slice(document.title.indexOf(' · '));

    render(context.root, html`
        <section class="card shared">
            <h1><i class="fa-solid fa-link-slash" aria-hidden="true"></i> This link does not work</h1>
            <p>It never did, it has expired, or it was taken back. Ask whoever gave it to you for a new one.</p>
        </section>
    `);

}

function failed(context: PageContext, error: unknown): void {

    render(context.root, html`
        <div class="error-box">This link could not be opened: ${error instanceof Error ? error.message : String(error)}</div>
    `);

}

