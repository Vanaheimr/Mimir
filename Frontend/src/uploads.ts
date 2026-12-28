// The uploads of this page, one after the other, with a panel that shows
// how far they are. It lives beside the pages rather than in one, so that
// going to another folder does not cancel what is still on its way.
//
// A large file goes in pieces: a connection that breaks costs a pause, and
// not the upload. What was not finished when the page was closed goes on
// once the same file is picked for the same folder again.

import { api, ApiError } from './api/client.ts';
import { joinPath, nameOf } from './api/paths.ts';
import { checkName } from './browser/logic.ts';
import { quotaRefusal } from './changes/logic.ts';
import { ask } from './dialog.ts';
import { formatBytes } from './format.ts';
import { html, render } from './html.ts';
import { session } from './session.ts';
import type { Found } from './uploads/found.ts';
import { flatName, foldersNeeded, isPassing, maxAttempts, parseUnfinished, placeIn, retryDelay, smallFile, unfinishedOf, type Unfinished } from './uploads/logic.ts';
import { pause, transfer } from './uploads/transfer.ts';

type State = 'waiting' | 'sending' | 'done' | 'failed' | 'cancelled' | 'skipped';

/** What was dropped or picked together: one answer may be for all of it. */
interface Batch {
    existing:  'ask' | 'keep' | 'replace';
}

interface Upload {
    id:          number;
    file:        File;
    name:        string;
    /** Where it goes: a directory, or the token of a letter box. */
    directory:   string;
    letterBox:   string | null;
    batch:       Batch;
    overwrite:   boolean;
    state:       State;
    sent:        number;
    /** The server's name for it, while it goes on in pieces. */
    upload:      string | null;
    message?:    string;
    /** Why nothing moves at the moment. */
    pausing?:    string;
    controller:  AbortController;
}

type DoneListener = (directory: string) => void;

const queue          = [] as Upload[];
const doneListeners  = new Set<DoneListener>();
const storageKey     = 'mimir.uploads';

/** How many uploads the panel shows at most; a folder may have thousands. */
const shownAtMost    = 50;

let panel:       HTMLElement | null = null;
let running      = false;
let nextId       = 1;
let interrupted: Unfinished[] = [];

/** Where the panel is drawn; once, at start. */
export function attachUploadPanel(element: HTMLElement): void {

    panel = element;

    panel.addEventListener('click', event => {

        const button = (event.target as Element).closest<HTMLButtonElement>('button[data-action]');

        if (!button)
            return;

        const upload = queue.find(upload => upload.id === Number(button.dataset['id']));

        switch (button.dataset['action'])
        {

            case 'cancel':
                if (upload?.state === 'waiting')
                    upload.state = 'cancelled';
                upload?.controller.abort();
                break;

            case 'cancel-all':
                for (const one of queue) {
                    if (one.state === 'waiting')
                        one.state = 'cancelled';
                    if (one.state === 'sending')
                        one.controller.abort();
                }
                break;

            case 'retry':
                if (upload?.state === 'failed') {
                    upload.state       = 'waiting';
                    upload.message     = undefined;
                    upload.controller  = new AbortController();
                    void run();
                }
                break;

            case 'clear':
                for (let i = queue.length - 1; i >= 0; i--)
                    if (queue[i]!.state !== 'waiting' && queue[i]!.state !== 'sending')
                        queue.splice(i, 1);
                break;

            case 'discard':
                discard(button.dataset['upload'] ?? '');
                break;

        }

        draw();

    });

    // Those of whoever is signed in; what another login began is not shown.
    session.subscribe(current => {
        interrupted = current === null ? [] : remembered().filter(one => one.login === current.login && !queue.some(upload => upload.upload === one.id));
        draw();
    });

}

/** Called with the directory of every upload that is through. */
export function onUploaded(listener: DoneListener): () => void {
    doneListeners.add(listener);
    return () => doneListeners.delete(listener);
}

/** Files to go into a directory. */
export function enqueueUploads(directory: string, files: Iterable<File>): void {

    const batch: Batch = { existing: 'ask' };

    for (const file of files)
        queue.push(newUpload(file, file.name, directory, null, batch));

    draw();
    void run();

}

/**
 * Files and folders to go into a directory: the folders first - also the
 * empty ones -, then what is in them.
 */
export async function enqueueFound(directory: string, found: Found): Promise<void> {

    const batch: Batch  = { existing: 'ask' };
    const refused       = new Map<string, string>(found.unreadable.map(path => [path, 'It could not be read.']));

    for (const folder of foldersNeeded([...found.folders, ...found.files.map(one => one.folder)])) {

        // Below one that could not be made, nothing can.
        if ([...refused.keys()].some(above => folder.startsWith(above + '/')))
            continue;

        const problem = checkName(nameOf(folder));

        if (problem !== null) {
            refused.set(folder, problem);
            continue;
        }

        try
        {
            await api.createFolder(placeIn(directory, folder));
        }
        catch (error)
        {

            if (error instanceof ApiError && error.isUnauthorized)
                throw error;

            // There already is what is wanted; that it is a file, the files that go into it will say.
            if (!(error instanceof ApiError && error.code === 'AlreadyExists'))
                refused.set(folder, error instanceof Error ? error.message : String(error));

        }

    }

    for (const listener of doneListeners)
        listener(directory);

    for (const { file, folder } of found.files)
        if (![...refused.keys()].some(path => folder === path || folder.startsWith(path + '/')))
            queue.push(newUpload(file, file.name, placeIn(directory, folder), null, batch));

    draw();
    void run();

    if (refused.size > 0)
        await ask('Not everything can be uploaded',
                  html`${[...refused].slice(0, 10).map(([path, why]) => html`<strong>${path}</strong>: ${why}<br />`)}${refused.size > 10 ? `and ${refused.size - 10} more` : ''}`,
                  [ { value: 'ok', label: 'OK', primary: true } ]);

}

/** Files, and those in folders, for a letter box - which has no folders: their names go into those of the files. */
export function enqueueForLetterBox(token: string, found: Pick<Found, 'files'>): void {

    const batch: Batch = { existing: 'keep' };

    for (const { file, folder } of found.files)
        queue.push(newUpload(file, flatName(folder, file.name), '', token, batch));

    draw();
    void run();

}

/** Whether an upload is still on its way - worth a warning before the page is left. */
export function uploadsPending(): boolean {
    return queue.some(upload => upload.state === 'waiting' || upload.state === 'sending');
}


function newUpload(file: File, name: string, directory: string, letterBox: string | null, batch: Batch): Upload {
    return { id: nextId++, file, name, directory, letterBox, batch, overwrite: false, state: 'waiting', sent: 0, upload: null, controller: new AbortController() };
}

async function run(): Promise<void> {

    if (running)
        return;

    running = true;

    try
    {
        let upload: Upload | undefined;

        while ((upload = queue.find(upload => upload.state === 'waiting')) !== undefined)
            await send(upload);
    }
    finally
    {
        running = false;
    }

}

async function send(upload: Upload): Promise<void> {

    upload.state    = 'sending';
    upload.pausing  = undefined;
    draw();

    let lastDraw = 0;

    const onProgress = (sent: number): void => {
        upload.sent = sent;
        // Progress events come by the hundred a second.
        if (performance.now() - lastDraw > 100) {
            lastDraw = performance.now();
            draw();
        }
    };

    const onWaiting = (why: string | null): void => {
        if (upload.pausing !== (why ?? undefined)) {
            upload.pausing = why ?? undefined;
            draw();
        }
    };

    try
    {

        if (upload.letterBox !== null)
            await sendToLetterBox(upload, upload.letterBox, onProgress, onWaiting);
        else
            await sendToDirectory(upload, onProgress, onWaiting);

        upload.state = 'done';
        upload.sent  = upload.file.size;

        // The bar in the top bar, at once rather than with the next change.
        if (session.current?.quota?.limit != null)
            void session.refresh().catch(() => null);

        for (const listener of doneListeners)
            listener(upload.directory);

    }
    catch (error)
    {

        if (error instanceof DOMException && error.name === 'AbortError') {
            upload.state = 'cancelled';
            giveUp(upload);
        }

        else if (error instanceof ApiError && error.code === 'AlreadyExists' && !upload.overwrite) {

            giveUp(upload);

            const others = queue.some(other => other !== upload && other.batch === upload.batch && other.state === 'waiting');

            if (upload.batch.existing === 'ask') {

                const answer = await ask('Replace the file?',
                                         html`There is a file <strong>${upload.name}</strong> in ${upload.directory} already.`,
                                         [ { value: 'skip', label: 'Keep it' },
                                           ...(others ? [ { value: 'skip-all' as const,    label: 'Keep all' },
                                                          { value: 'replace-all' as const, label: 'Replace all', danger: true } ] : []),
                                           { value: 'replace', label: 'Replace it', primary: true, danger: true } ]);

                if (answer === 'skip-all')
                    upload.batch.existing = 'keep';

                if (answer === 'replace-all')
                    upload.batch.existing = 'replace';

                if (answer === 'replace') {
                    upload.overwrite = true;
                    return await send(upload);
                }

            }

            if (upload.batch.existing === 'replace') {
                upload.overwrite = true;
                return await send(upload);
            }

            upload.state = 'skipped';

        }

        else {

            upload.state    = 'failed';
            upload.message  = error instanceof Error ? error.message : String(error);

            // What a pause may cure keeps what arrived, for another try.
            if (!(error instanceof ApiError && (isPassing(error.status) || error.isUnauthorized)))
                giveUp(upload);

        }

    }

    upload.pausing = undefined;
    draw();

}

async function sendToDirectory(upload: Upload, onProgress: (sent: number) => void, onWaiting: (why: string | null) => void): Promise<void> {

    const path   = joinPath(upload.directory, upload.name);
    const size   = upload.file.size;
    const login  = session.current?.login ?? '';

    const known  = upload.upload ?? unfinishedOf(remembered(), login, upload.directory, upload.file)?.id ?? null;

    if (known === null) {

        if (!upload.overwrite && await patiently(upload, onWaiting, () => api.exists(path)))
            throw new ApiError(412, 'AlreadyExists', 'There is a file of this name already.');

        const tooBig = upload.overwrite ? null : quotaRefusal(path, size, session.current?.quota, formatBytes);

        if (tooBig !== null)
            throw new ApiError(507, 'QuotaExceeded', tooBig);

    }

    if (known === null && size <= smallFile) {

        await patiently(upload, onWaiting, async () => {
            try {
                await api.upload(path, upload.file, { overwrite: upload.overwrite, signal: upload.controller.signal, onProgress });
            }
            catch (error) {
                // There by now, of this size, after an attempt whose answer got lost.
                if (error instanceof ApiError && error.code === 'AlreadyExists' && upload.pausing !== undefined && await api.sizeOf(path) === size)
                    return;
                throw error;
            }
        });

        return;

    }

    await transfer({
        file:       upload.file,
        begin:      () => api.beginUpload(path, size, upload.overwrite),
        urlOf:      id => '/uploads/' + encodeURIComponent(id),
        id:         known,
        onId:       id => {
            const before   = upload.upload;
            upload.upload  = id;
            remember(all => [ ...all.filter(one => one.id !== before && one.id !== (id ?? known)),
                              ...(id !== null ? [ { id, login, directory: upload.directory, name: upload.name, size, lastModified: upload.file.lastModified, began: Date.now() } ] : []) ]);
        },
        arrived:    async () => !upload.overwrite && await api.sizeOf(path) === size,
        signal:     upload.controller.signal,
        onProgress,
        onWaiting
    });

}

async function sendToLetterBox(upload: Upload, token: string, onProgress: (sent: number) => void, onWaiting: (why: string | null) => void): Promise<void> {

    await transfer({
        file:       upload.file,
        begin:      () => api.shared.beginUpload(token, upload.name, upload.file.size),
        urlOf:      id => '/shared/' + encodeURIComponent(token) + '/uploads/' + encodeURIComponent(id),
        id:         upload.upload,
        onId:       id => { upload.upload = id; },
        // A letter box does not tell. Rather twice in it than not at all.
        arrived:    async () => false,
        signal:     upload.controller.signal,
        onProgress,
        onWaiting
    });

}

/** Something asked of the server again and again while the connection is away. */
async function patiently<T>(upload: Upload, onWaiting: (why: string | null) => void, action: () => Promise<T>): Promise<T> {

    for (let attempt = 1; ; attempt++) {
        try
        {
            const result = await action();
            onWaiting(null);
            return result;
        }
        catch (error)
        {

            if (!(error instanceof ApiError && isPassing(error.status)) || attempt > maxAttempts)
                throw error;

            onWaiting('The connection broke off; trying again …');
            await pause(retryDelay(attempt), upload.controller.signal);

        }
    }

}


// ---------------------------------------------------------------------------
// What was begun and not finished
// ---------------------------------------------------------------------------

function remembered(): Unfinished[] {
    try {
        return parseUnfinished(localStorage.getItem(storageKey), Date.now());
    }
    catch {
        return [];
    }
}

function remember(change: (all: Unfinished[]) => Unfinished[]): void {

    const all = change(remembered());

    interrupted = interrupted.filter(one => all.some(other => other.id === one.id) && !queue.some(upload => upload.upload === one.id));

    try {
        localStorage.setItem(storageKey, JSON.stringify(all));
    }
    catch {
        // A browser that keeps nothing: it goes on within this page only.
    }

}

/** The server need not keep what arrived of it any longer. */
function giveUp(upload: Upload): void {

    if (upload.upload === null)
        return;

    const id = upload.upload;
    upload.upload = null;

    if (upload.letterBox !== null)
        void api.cancelUpload('/shared/' + encodeURIComponent(upload.letterBox) + '/uploads/' + encodeURIComponent(id)).catch(() => null);
    else
        discard(id);

}

function discard(id: string): void {
    void api.cancelUpload('/uploads/' + encodeURIComponent(id)).catch(() => null);
    remember(all => all.filter(one => one.id !== id));
}


// ---------------------------------------------------------------------------
// The panel
// ---------------------------------------------------------------------------

const stateLabels: Record<State, string> = {
    waiting:    'waiting',
    sending:    'sending',
    done:       'done',
    failed:     'failed',
    cancelled:  'cancelled',
    skipped:    'kept the other'
};

/** What is worth seeing first: what moves, what went wrong, what comes next. */
const stateOrder: State[] = [ 'sending', 'failed', 'waiting', 'skipped', 'cancelled', 'done' ];

function draw(): void {

    if (panel === null)
        return;

    panel.hidden = queue.length === 0 && interrupted.length === 0;

    if (panel.hidden) {
        panel.replaceChildren();
        return;
    }

    const open      = queue.filter(upload => upload.state === 'waiting' || upload.state === 'sending').length;
    const finished  = queue.length - open;
    const shown     = queue.length <= shownAtMost
                          ? queue
                          : [...queue].sort((a, b) => stateOrder.indexOf(a.state) - stateOrder.indexOf(b.state)).slice(0, shownAtMost);

    // Drawn anew, but where it was scrolled to.
    const scrolled  = panel.querySelector('.uploads-list')?.scrollTop ?? 0;

    render(panel, html`
        <div class="uploads-head">
            <strong>${open > 0 ? `Uploading ${open} file${open === 1 ? '' : 's'}` : 'Uploads'}</strong>
            <span>
                ${open > 1 ? html`<button type="button" class="link-button" data-action="cancel-all">Cancel all</button>` : ''}
                ${finished > 0 ? html`<button type="button" class="link-button" data-action="clear">Clear finished</button>` : ''}
            </span>
        </div>
        <ul class="uploads-list">
            ${interrupted.map(one => html`
                <li class="upload upload-interrupted">
                    <div class="upload-line">
                        <span class="upload-name" title="${joinPath(one.directory, one.name)}">${one.name}</span>
                        <span class="upload-state">interrupted</span>
                        <button type="button" class="icon-button" data-action="discard" data-upload="${one.id}" title="Give it up" aria-label="Give up the upload of ${one.name}"><i class="fa-solid fa-xmark" aria-hidden="true"></i></button>
                    </div>
                    <div class="upload-detail muted" title="${one.directory}">Pick the same file again in ${one.directory}, and it goes on.</div>
                </li>`)}
            ${shown.map(upload => {

                const percent = upload.file.size > 0 ? Math.floor(100 * upload.sent / upload.file.size) : 100;

                return html`
                    <li class="upload upload-${upload.state}">
                        <div class="upload-line">
                            <span class="upload-name" title="${upload.letterBox === null ? joinPath(upload.directory, upload.name) : upload.name}">${upload.name}</span>
                            <span class="upload-state">${upload.state === 'sending' ? `${percent} %` : stateLabels[upload.state]}</span>
                            ${upload.state === 'failed'
                                  ? html`<button type="button" class="icon-button" data-action="retry" data-id="${upload.id}" title="Try again" aria-label="Try the upload of ${upload.name} again"><i class="fa-solid fa-rotate-right" aria-hidden="true"></i></button>`
                                  : ''}
                            ${upload.state === 'waiting' || upload.state === 'sending'
                                  ? html`<button type="button" class="icon-button" data-action="cancel" data-id="${upload.id}" title="Cancel" aria-label="Cancel the upload of ${upload.name}"><i class="fa-solid fa-xmark" aria-hidden="true"></i></button>`
                                  : ''}
                        </div>
                        ${upload.state === 'sending' ? html`<progress max="100" value="${percent}" aria-label="${upload.name}"></progress>` : ''}
                        <div class="upload-detail muted" title="${upload.message ?? ''}">${upload.message ?? upload.pausing ?? `${formatBytes(upload.file.size)}${upload.letterBox === null ? ` into ${upload.directory}` : ''}`}</div>
                    </li>`;

            })}
            ${queue.length > shown.length ? html`<li class="upload muted">and ${queue.length - shown.length} more</li>` : ''}
        </ul>
    `);

    const list = panel.querySelector('.uploads-list');

    if (list !== null)
        list.scrollTop = scrolled;

}
