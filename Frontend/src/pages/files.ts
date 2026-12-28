import { api, ApiError, type Entry, type Listing } from '../api/client.ts';
import { joinPath, nameOf, parentOf, webdavAddress } from '../api/paths.ts';
import { affects } from '../changes/logic.ts';
import { changes } from '../changes/feed.ts';
import { breadcrumbs, browserURL, checkName, iconFor, isFolder, pathFromBrowserURL, previewKind, sortEntries, stemLength,
         type SortDirection, type SortKey } from '../browser/logic.ts';
import { versionsDialog } from '../browser/versions.ts';
import { ask, prompt, tell } from '../dialog.ts';
import { formatAge, formatBytes } from '../format.ts';
import { html, must, render, type HTMLFragment } from '../html.ts';
import type { Cleanup, Page, PageContext } from '../router.ts';
import { session, signInURL } from '../session.ts';
import { shareDialog } from '../shares/dialog.ts';
import { enqueueFound, enqueueUploads, onUploaded } from '../uploads.ts';
import { whatWasDropped, type Found } from '../uploads/found.ts';
import { folderOf } from '../uploads/logic.ts';

// The file browser: one directory of the virtual file system per page URL,
// /files/<path>. Folders are links, so that the browser's own back button,
// new tabs and bookmarks all work; files open in a preview where the
// browser can show them safely, and are downloaded otherwise.

const sortStorageKey = 'mimir.sort';

interface Sort {
    key:        SortKey;
    direction:  SortDirection;
}

function loadSort(): Sort {
    try {
        const stored = JSON.parse(localStorage.getItem(sortStorageKey) ?? 'null') as Sort | null;
        if (stored && ['name', 'size', 'modified'].includes(stored.key) && ['asc', 'desc'].includes(stored.direction))
            return stored;
    }
    catch {
        // Whatever it was, it is not a sort order.
    }
    return { key: 'name', direction: 'asc' };
}


export const filesPage: Page = {

    title: 'Files',

    render(context) {
        return new FolderView(context).start();
    }

};


class FolderView {

    private readonly path:      string;
    private listing:            Listing | null = null;
    private sort:               Sort           = loadSort();
    private readonly cleanups:  (() => void)[] = [];
    private dragDepth           = 0;
    private reloadTimer:        ReturnType<typeof setTimeout> | null = null;

    constructor(private readonly context: PageContext) {
        this.path = pathFromBrowserURL(context.url.pathname) ?? '/';
    }

    private get root(): HTMLElement {
        return this.context.root;
    }

    async start(): Promise<Cleanup> {

        document.title = (this.path === '/' ? 'Files' : nameOf(this.path)) + document.title.slice(document.title.indexOf(' · '));

        render(this.root, html`
            <section class="browser">
                <nav class="crumbs" aria-label="Folder">${this.crumbs()}</nav>
                <div class="toolbar">
                    <button type="button" class="button" data-action="upload" disabled><i class="fa-solid fa-upload" aria-hidden="true"></i> Upload</button>
                    <button type="button" class="button" data-action="upload-folder" disabled><i class="fa-solid fa-folder-open" aria-hidden="true"></i> Upload folder</button>
                    <button type="button" class="button" data-action="mkdir"  disabled><i class="fa-solid fa-folder-plus" aria-hidden="true"></i> New folder</button>
                    <button type="button" class="icon-button" data-action="refresh" title="Refresh" aria-label="Refresh"><i class="fa-solid fa-rotate" aria-hidden="true"></i></button>
                    <input type="file" name="files" multiple hidden />
                    <input type="file" name="folder" webkitdirectory hidden />
                </div>
                <div class="listing" aria-live="polite"><p class="muted loading">Loading …</p></div>
                <div class="drop-hint" hidden><i class="fa-solid fa-cloud-arrow-up" aria-hidden="true"></i> Drop to upload into <strong>${nameOf(this.path) || 'this folder'}</strong></div>
                <p class="dav-hint muted">
                    <i class="fa-solid fa-network-wired" aria-hidden="true"></i> As a network drive, over WebDAV:
                    <code>${webdavAddress(location.origin, this.path)}</code>
                    <button type="button" class="icon-button" data-action="copy-dav" title="Copy the address" aria-label="Copy the WebDAV address"><i class="fa-regular fa-copy" aria-hidden="true"></i></button>
                </p>
            </section>
        `);

        this.wire();
        await this.load();

        return () => this.cleanups.forEach(cleanup => cleanup());

    }


    // -----------------------------------------------------------------------
    // Loading and drawing
    // -----------------------------------------------------------------------

    private async load(): Promise<void> {

        try
        {
            this.listing = await api.list(this.path);
            this.draw();
        }
        catch (error)
        {
            if (!this.handleUnauthorized(error))
                this.drawError(error);
        }

    }

    /**
     * The folder read again, a moment from now: a sync client that changes
     * a hundred files is one reload, not a hundred.
     */
    private reloadSoon(): void {

        if (this.reloadTimer !== null)
            clearTimeout(this.reloadTimer);

        this.reloadTimer = setTimeout(() => {
            this.reloadTimer = null;
            void this.load();
        }, 300);

    }

    private draw(): void {

        const listing    = this.listing!;
        const writable   = listing.entry.canWrite && listing.entry.type !== 'file';
        const entries    = sortEntries(listing.entries ?? [], this.sort.key, this.sort.direction);

        for (const button of this.root.querySelectorAll<HTMLButtonElement>('[data-action="upload"], [data-action="upload-folder"], [data-action="mkdir"]')) {
            button.disabled  = !writable;
            button.title     = writable ? '' : 'This folder is read-only for you.';
        }

        render(must<HTMLElement>(this.root, '.listing'), entries.length === 0
            ? html`
                <div class="empty">
                    <i class="fa-regular fa-folder-open" aria-hidden="true"></i>
                    <p>${writable ? 'Nothing here yet. Drop files or folders here, or use Upload.' : 'Nothing here.'}</p>
                </div>`
            : html`
                <table class="entries">
                    <thead>
                        <tr>
                            <th class="col-icon"></th>
                            ${this.header('name',     'Name')}
                            ${this.header('size',     'Size',     'col-size')}
                            ${this.header('modified', 'Modified', 'col-modified')}
                            <th class="col-actions"><span class="visually-hidden">Actions</span></th>
                        </tr>
                    </thead>
                    <tbody>
                        ${entries.map(entry => this.row(entry))}
                    </tbody>
                </table>`);

    }

    private header(key: SortKey, label: string, className = ''): HTMLFragment {

        const active  = this.sort.key === key;
        const sorted  = active ? (this.sort.direction === 'asc' ? 'ascending' : 'descending') : 'none';

        return html`
            <th class="${className}" aria-sort="${sorted}">
                <button type="button" class="sort-button${active ? ' active' : ''}" data-sort="${key}">
                    ${label}
                    ${active ? html`<i class="fa-solid ${this.sort.direction === 'asc' ? 'fa-caret-up' : 'fa-caret-down'}" aria-hidden="true"></i>` : ''}
                </button>
            </th>`;

    }

    private row(entry: Entry): HTMLFragment {

        const modified  = new Date(entry.modified);
        const folder    = isFolder(entry);
        const preview   = previewKind(entry);

        const name = folder
                         ? html`<a class="entry-name" href="${browserURL(entry.path)}">${entry.name}</a>`
                         : preview !== null
                               ? html`<a class="entry-name" href="${api.fileURL(entry.path)}" data-action="preview" data-name="${entry.name}">${entry.name}</a>`
                               : html`<a class="entry-name" href="${api.fileURL(entry.path, true)}" download>${entry.name}</a>`;

        return html`
            <tr data-name="${entry.name}" class="${folder ? 'folder' : 'file'}">
                <td class="col-icon"><i class="fa-solid ${iconFor(entry)}" aria-hidden="true"></i></td>
                <td class="col-name">
                    ${name}
                    ${entry.type === 'mount' && !entry.canWrite ? html`<span class="tag" title="You may read this, but not change it">read-only</span>` : ''}
                    <span class="entry-meta muted">${[entry.size !== undefined ? formatBytes(entry.size) : '', entry.type === 'virtual' ? '' : formatAge(modified)].filter(part => part !== '').join(' · ')}</span>
                </td>
                <td class="col-size">${entry.size !== undefined ? formatBytes(entry.size) : ''}</td>
                <td class="col-modified" title="${modified.toLocaleString()}">${entry.type === 'virtual' ? '' : formatAge(modified)}</td>
                <td class="col-actions">
                    ${!folder ? html`<a class="icon-button" href="${api.fileURL(entry.path, true)}" download title="Download" aria-label="Download ${entry.name}"><i class="fa-solid fa-download" aria-hidden="true"></i></a>` : ''}
                    ${entry.canWrite && entry.type !== 'virtual' ? html`
                        <button type="button" class="icon-button" data-action="share" data-name="${entry.name}" title="Share a link" aria-label="Share ${entry.name}"><i class="fa-solid fa-share-nodes" aria-hidden="true"></i></button>` : ''}
                    ${!folder && session.current?.keepDays ? html`
                        <button type="button" class="icon-button" data-action="versions" data-name="${entry.name}" title="Old versions" aria-label="Old versions of ${entry.name}"><i class="fa-solid fa-clock-rotate-left" aria-hidden="true"></i></button>` : ''}
                    ${entry.canRemove ? html`
                        <button type="button" class="icon-button" data-action="rename" data-name="${entry.name}" title="Rename" aria-label="Rename ${entry.name}"><i class="fa-solid fa-pen" aria-hidden="true"></i></button>
                        <button type="button" class="icon-button danger" data-action="delete" data-name="${entry.name}" title="Delete" aria-label="Delete ${entry.name}"><i class="fa-solid fa-trash-can" aria-hidden="true"></i></button>` : ''}
                </td>
            </tr>`;

    }

    private crumbs(): HTMLFragment {

        const crumbs = breadcrumbs(this.path);

        return html`<ol>${crumbs.map((crumb, index) => html`
            <li>${index === crumbs.length - 1
                      ? html`<span aria-current="page">${index === 0 ? html`<i class="fa-solid fa-box-archive" aria-hidden="true"></i> Files` : crumb.name}</span>`
                      : html`<a href="${browserURL(crumb.path)}">${index === 0 ? html`<i class="fa-solid fa-box-archive" aria-hidden="true"></i> Files` : crumb.name}</a>`}</li>`)}
        </ol>`;

    }

    private drawError(error: unknown): void {

        const notFound = error instanceof ApiError && error.status === 404;

        render(must<HTMLElement>(this.root, '.listing'), html`
            <div class="error-box">
                ${notFound ? `There is no folder ${this.path} - or not for you.` : `This folder could not be read: ${error instanceof Error ? error.message : String(error)}`}
            </div>
            ${this.path !== '/' ? html`<p><a href="${browserURL(parentOf(this.path))}">Up to ${nameOf(parentOf(this.path)) || 'Files'}</a></p>` : ''}
        `);

    }


    // -----------------------------------------------------------------------
    // What the page reacts to
    // -----------------------------------------------------------------------

    private wire(): void {

        const section  = must<HTMLElement>(this.root, '.browser');
        const input    = must<HTMLInputElement>(this.root, 'input[name="files"]');
        const folder   = must<HTMLInputElement>(this.root, 'input[name="folder"]');

        // A phone's browser may know no folders.
        must<HTMLElement>(this.root, '[data-action="upload-folder"]').hidden = !('webkitdirectory' in folder);

        section.addEventListener('click', event => void this.onClick(event, input, folder));

        folder.addEventListener('change', () => {
            void this.uploadFound({
                files:       [...(folder.files ?? [])].map(file => ({ file, folder: folderOf(file.webkitRelativePath) })),
                folders:     [],
                unreadable:  []
            });
            folder.value = '';
        });

        input.addEventListener('change', () => {
            if (input.files && input.files.length > 0)
                enqueueUploads(this.path, input.files);
            input.value = '';
        });

        this.cleanups.push(onUploaded(directory => {
            if (directory === this.path)
                void this.load();
        }));

        // What others change - in another tab, over WebDAV, from a sync
        // client - shows up here as well, without a click on Refresh.
        this.cleanups.push(changes.subscribe(changed => {
            if (changed.some(change => affects(this.path, change)))
                this.reloadSoon();
        }));

        this.cleanups.push(() => {
            if (this.reloadTimer !== null)
                clearTimeout(this.reloadTimer);
        });

        this.wireDragAndDrop(section);

    }

    /** Folders with what is in them, and files. */
    private async uploadFound(found: Found): Promise<void> {

        try
        {
            await enqueueFound(this.path, found);
        }
        catch (error)
        {
            if (!this.handleUnauthorized(error))
                await tell('That did not work', error);
        }

    }

    private async onClick(event: MouseEvent, input: HTMLInputElement, folder: HTMLInputElement): Promise<void> {

        const target  = event.target as Element;
        const sort    = target.closest<HTMLButtonElement>('button[data-sort]');

        if (sort) {
            const key = sort.dataset['sort'] as SortKey;
            this.sort = { key, direction: this.sort.key === key && this.sort.direction === 'asc' ? 'desc' : 'asc' };
            localStorage.setItem(sortStorageKey, JSON.stringify(this.sort));
            this.draw();
            return;
        }

        const action = target.closest<HTMLElement>('[data-action]');

        if (!action)
            return;

        const entry = this.listing?.entries?.find(entry => entry.name === action.dataset['name']);

        switch (action.dataset['action'])
        {

            case 'upload':   input.click();            break;
            case 'upload-folder': folder.click();      break;
            case 'refresh':  await this.load();        break;
            case 'mkdir':    await this.createFolder(); break;

            case 'rename':   if (entry) await this.rename(entry); break;
            case 'share':    if (entry) await this.share(entry);  break;
            case 'delete':   if (entry) await this.remove(entry); break;
            case 'versions': if (entry) await this.versions(entry); break;

            case 'copy-dav': await copyText(must<HTMLElement>(this.root, '.dav-hint code'), action); break;

            case 'preview':

                // A modified click is the browser's: a new tab, a download.
                if (entry && !event.ctrlKey && !event.metaKey && !event.shiftKey && !event.altKey && event.button === 0) {
                    event.preventDefault();
                    await this.preview(entry);
                }
                break;

        }

    }

    private wireDragAndDrop(section: HTMLElement): void {

        const hint      = must<HTMLElement>(section, '.drop-hint');
        const carries   = (event: DragEvent): boolean => event.dataTransfer?.types.includes('Files') ?? false;
        const writable  = (): boolean => this.listing?.entry.canWrite === true;

        section.addEventListener('dragenter', event => {
            if (!carries(event) || !writable())
                return;
            event.preventDefault();
            this.dragDepth++;
            hint.hidden = false;
            section.classList.add('dragging');
        });

        section.addEventListener('dragover', event => {
            if (!carries(event) || !writable())
                return;
            event.preventDefault();
            event.dataTransfer!.dropEffect = 'copy';
        });

        section.addEventListener('dragleave', () => {
            if (--this.dragDepth <= 0) {
                this.dragDepth = 0;
                hint.hidden = true;
                section.classList.remove('dragging');
            }
        });

        section.addEventListener('drop', event => {

            if (!carries(event) || !writable())
                return;

            event.preventDefault();
            this.dragDepth = 0;
            hint.hidden = true;
            section.classList.remove('dragging');

            void whatWasDropped(event.dataTransfer!).then(found => this.uploadFound(found));

        });

    }


    // -----------------------------------------------------------------------
    // Changing things
    // -----------------------------------------------------------------------

    private async createFolder(): Promise<void> {

        const name = await prompt('New folder', 'Name', {
            confirm:  'Create',
            check:    name => checkName(name) ?? (this.listing?.entries?.some(entry => entry.name === name) ? 'There is something of this name here already.' : null)
        });

        if (name !== null)
            await this.change(() => api.createFolder(joinPath(this.path, name)));

    }

    private async rename(entry: Entry): Promise<void> {

        const name = await prompt(`Rename ${isFolder(entry) ? 'folder' : 'file'}`, 'New name', {
            value:    entry.name,
            select:   [0, isFolder(entry) ? entry.name.length : stemLength(entry.name)],
            confirm:  'Rename',
            check:    name => checkName(name) ?? (name !== entry.name && this.listing?.entries?.some(other => other.name === name) ? 'There is something of this name here already.' : null)
        });

        if (name !== null && name !== entry.name)
            await this.change(() => api.move(entry.path, joinPath(this.path, name)));

    }

    private async share(entry: Entry): Promise<void> {

        try
        {
            await shareDialog(entry);
        }
        catch (error)
        {
            this.handleUnauthorized(error);
        }

    }

    private async versions(entry: Entry): Promise<void> {

        try
        {
            if (await versionsDialog(entry))
                await this.load();
        }
        catch (error)
        {
            if (!this.handleUnauthorized(error))
                await tell('That did not work', error);
        }

    }

    private async remove(entry: Entry): Promise<void> {

        const folder  = isFolder(entry);
        const days    = session.current?.keepDays ?? 0;
        const after   = days > 0
                            ? `It can be had back from the trash for ${days} day${days === 1 ? '' : 's'}.`
                            : 'There is no trash to get it back from.';
        const answer  = await ask(`Delete ${folder ? 'folder' : 'file'}?`,
                                  folder
                                      ? html`<strong>${entry.name}</strong> and everything in it will be gone. ${after}`
                                      : html`<strong>${entry.name}</strong> will be gone. ${after}`,
                                  [ { value: 'delete', label: 'Delete', primary: true, danger: true } ]);

        if (answer === 'delete')
            await this.change(() => api.remove(entry.path, folder));

    }

    /** A change, then the folder anew - or what went wrong. */
    private async change(action: () => Promise<unknown>): Promise<void> {

        try
        {
            await action();
        }
        catch (error)
        {

            if (this.handleUnauthorized(error))
                return;

            await ask('That did not work',
                      error instanceof Error ? error.message : String(error),
                      [ { value: 'ok', label: 'OK', primary: true } ]);

        }

        await this.load();

    }


    // -----------------------------------------------------------------------
    // Preview
    // -----------------------------------------------------------------------

    private async preview(first: Entry): Promise<void> {

        const previewable  = sortEntries(this.listing?.entries ?? [], this.sort.key, this.sort.direction).filter(entry => previewKind(entry) !== null);
        let   index        = Math.max(0, previewable.findIndex(entry => entry.name === first.name));

        const dialog = document.createElement('dialog');
        dialog.className = 'preview';
        document.body.appendChild(dialog);

        const show = async (): Promise<void> => {

            const entry  = previewable[index]!;
            const kind   = previewKind(entry);
            const url    = api.fileURL(entry.path);

            render(dialog as unknown as HTMLElement, html`
                <header class="preview-head">
                    <span class="preview-name" title="${entry.path}">${entry.name}</span>
                    <span class="muted">${entry.size !== undefined ? formatBytes(entry.size) : ''}</span>
                    <span class="preview-count muted">${previewable.length > 1 ? `${index + 1} / ${previewable.length}` : ''}</span>
                    <a class="icon-button" href="${api.fileURL(entry.path, true)}" download title="Download" aria-label="Download ${entry.name}"><i class="fa-solid fa-download" aria-hidden="true"></i></a>
                    <button type="button" class="icon-button" data-preview="close" title="Close (Esc)" aria-label="Close"><i class="fa-solid fa-xmark" aria-hidden="true"></i></button>
                </header>
                <div class="preview-body">
                    ${previewable.length > 1 ? html`<button type="button" class="preview-nav prev" data-preview="prev" title="Previous (←)" aria-label="Previous"><i class="fa-solid fa-chevron-left" aria-hidden="true"></i></button>` : ''}
                    <div class="preview-content">
                        ${kind === 'image' ? html`<img src="${url}" alt="${entry.name}" />` : ''}
                        ${kind === 'video' ? html`<video src="${url}" controls autoplay></video>` : ''}
                        ${kind === 'audio' ? html`<audio src="${url}" controls autoplay></audio>` : ''}
                        ${kind === 'text'  ? html`<pre class="preview-text">Loading …</pre>` : ''}
                    </div>
                    ${previewable.length > 1 ? html`<button type="button" class="preview-nav next" data-preview="next" title="Next (→)" aria-label="Next"><i class="fa-solid fa-chevron-right" aria-hidden="true"></i></button>` : ''}
                </div>
            `);

            if (kind === 'text') {

                const pre = must<HTMLElement>(dialog, '.preview-text');

                try {
                    const text = await api.text(entry.path);
                    if (previewable[index] === entry)
                        pre.textContent = text;
                }
                catch (error) {
                    pre.textContent = `This file could not be read: ${error instanceof Error ? error.message : String(error)}`;
                }

            }

        };

        const step = (by: number): void => {
            if (previewable.length > 1) {
                index = (index + by + previewable.length) % previewable.length;
                void show();
            }
        };

        dialog.addEventListener('click', event => {

            const button = (event.target as Element).closest<HTMLElement>('[data-preview]');

            switch (button?.dataset['preview'])
            {
                case 'close':  dialog.close(); break;
                case 'prev':   step(-1);       break;
                case 'next':   step(+1);       break;
                default:
                    // A click beside the content closes, as on every lightbox.
                    if (event.target === dialog || (event.target as Element).classList.contains('preview-body'))
                        dialog.close();
            }

        });

        // On the document, not the dialog: drawing the next file replaces
        // the button that had the focus, and the focus falls to the body.
        // A video or audio player keeps its own arrow keys for seeking.
        const onKey = (event: KeyboardEvent): void => {
            if ((event.target as Element | null)?.closest?.('video, audio'))
                return;
            if (event.key === 'ArrowLeft')   step(-1);
            if (event.key === 'ArrowRight')  step(+1);
        };

        document.addEventListener('keydown', onKey);

        // Closing stops a video, and leaves nothing behind.
        dialog.addEventListener('close', () => {
            document.removeEventListener('keydown', onKey);
            dialog.remove();
        });
        this.cleanups.push(() => { if (dialog.open) dialog.close(); });

        await show();
        dialog.showModal();

    }


    // -----------------------------------------------------------------------
    // Signed out meanwhile
    // -----------------------------------------------------------------------

    private handleUnauthorized(error: unknown): boolean {

        if (!(error instanceof ApiError && error.isUnauthorized))
            return false;

        session.ended();
        this.context.navigate(signInURL(this.context.url.pathname), true);

        return true;

    }

}

/**
 * The text of the element to the clipboard - or, where the browser does
 * not let the page have one (plain HTTP from another machine), selected
 * for Ctrl+C. The button says which.
 */
async function copyText(element: HTMLElement, button: HTMLElement): Promise<void> {

    try
    {
        await navigator.clipboard.writeText(element.textContent ?? '');
        button.title = 'Copied';
    }
    catch
    {
        const range = document.createRange();
        range.selectNodeContents(element);
        window.getSelection()?.removeAllRanges();
        window.getSelection()?.addRange(range);
        button.title = 'Selected: Ctrl+C copies it';
    }

}
