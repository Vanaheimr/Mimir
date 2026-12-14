// The uploads of this page, one after the other, with a panel that shows
// how far they are. It lives beside the pages rather than in one, so that
// going to another folder does not cancel what is still on its way.

import { api, ApiError } from './api/client.ts';
import { joinPath } from './api/paths.ts';
import { quotaRefusal } from './changes/logic.ts';
import { ask } from './dialog.ts';
import { formatBytes } from './format.ts';
import { html, render } from './html.ts';
import { session } from './session.ts';

type State = 'waiting' | 'sending' | 'done' | 'failed' | 'cancelled' | 'skipped';

interface Upload {
    id:          number;
    file:        File;
    directory:   string;
    state:       State;
    sent:        number;
    message?:    string;
    controller:  AbortController;
}

type DoneListener = (directory: string) => void;

const queue          = [] as Upload[];
const doneListeners  = new Set<DoneListener>();

let panel:    HTMLElement | null = null;
let running   = false;
let nextId    = 1;

/** Where the panel is drawn; once, at start. */
export function attachUploadPanel(element: HTMLElement): void {

    panel = element;

    panel.addEventListener('click', event => {

        const button = (event.target as Element).closest<HTMLButtonElement>('button[data-action]');

        if (!button)
            return;

        if (button.dataset['action'] === 'cancel') {
            const upload = queue.find(upload => upload.id === Number(button.dataset['id']));
            if (upload?.state === 'waiting')
                upload.state = 'cancelled';
            upload?.controller.abort();
            draw();
        }

        if (button.dataset['action'] === 'clear') {
            for (let i = queue.length - 1; i >= 0; i--)
                if (queue[i]!.state !== 'waiting' && queue[i]!.state !== 'sending')
                    queue.splice(i, 1);
            draw();
        }

    });

    draw();

}

/** Called with the directory of every upload that is through. */
export function onUploaded(listener: DoneListener): () => void {
    doneListeners.add(listener);
    return () => doneListeners.delete(listener);
}

/** Files to go into a directory. */
export function enqueueUploads(directory: string, files: Iterable<File>): void {

    for (const file of files)
        queue.push({ id: nextId++, file, directory, state: 'waiting', sent: 0, controller: new AbortController() });

    draw();
    void run();

}

/** Whether an upload is still on its way - worth a warning before the page is left. */
export function uploadsPending(): boolean {
    return queue.some(upload => upload.state === 'waiting' || upload.state === 'sending');
}


async function run(): Promise<void> {

    if (running)
        return;

    running = true;

    try
    {
        let upload: Upload | undefined;

        while ((upload = queue.find(upload => upload.state === 'waiting')) !== undefined)
            await send(upload, false);
    }
    finally
    {
        running = false;
    }

}

async function send(upload: Upload, overwrite: boolean): Promise<void> {

    upload.state  = 'sending';
    upload.sent   = 0;
    draw();

    let lastDraw = 0;

    try
    {

        if (!overwrite && await api.exists(joinPath(upload.directory, upload.file.name)))
            throw new ApiError(412, 'AlreadyExists', 'There is a file of this name already.');

        const tooBig = overwrite ? null : quotaRefusal(joinPath(upload.directory, upload.file.name), upload.file.size, session.current?.quota, formatBytes);

        if (tooBig !== null)
            throw new ApiError(507, 'QuotaExceeded', tooBig);

        await api.upload(joinPath(upload.directory, upload.file.name), upload.file, {
            overwrite,
            signal:      upload.controller.signal,
            onProgress:  sent => {
                upload.sent = sent;
                // Progress events come by the hundred a second.
                if (performance.now() - lastDraw > 100) {
                    lastDraw = performance.now();
                    draw();
                }
            }
        });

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
        }

        else if (error instanceof ApiError && error.code === 'AlreadyExists' && !overwrite) {

            const answer = await ask('Replace the file?',
                                     html`There is a file <strong>${upload.file.name}</strong> in this folder already.`,
                                     [ { value: 'skip',    label: 'Keep it' },
                                       { value: 'replace', label: 'Replace it', primary: true, danger: true } ]);

            if (answer === 'replace')
                return await send(upload, true);

            upload.state = 'skipped';

        }

        else {
            upload.state    = 'failed';
            upload.message  = error instanceof Error ? error.message : String(error);
        }

    }

    draw();

}


const stateLabels: Record<State, string> = {
    waiting:    'waiting',
    sending:    'sending',
    done:       'done',
    failed:     'failed',
    cancelled:  'cancelled',
    skipped:    'kept the other'
};

function draw(): void {

    if (panel === null)
        return;

    panel.hidden = queue.length === 0;

    if (queue.length === 0) {
        panel.replaceChildren();
        return;
    }

    const open      = queue.filter(upload => upload.state === 'waiting' || upload.state === 'sending').length;
    const finished  = queue.length - open;

    render(panel, html`
        <div class="uploads-head">
            <strong>${open > 0 ? `Uploading ${open} file${open === 1 ? '' : 's'}` : 'Uploads'}</strong>
            ${finished > 0 ? html`<button type="button" class="link-button" data-action="clear">Clear finished</button>` : ''}
        </div>
        <ul class="uploads-list">
            ${queue.map(upload => {

                const percent = upload.file.size > 0 ? Math.floor(100 * upload.sent / upload.file.size) : 100;

                return html`
                    <li class="upload upload-${upload.state}">
                        <div class="upload-line">
                            <span class="upload-name" title="${joinPath(upload.directory, upload.file.name)}">${upload.file.name}</span>
                            <span class="upload-state">${upload.state === 'sending' ? `${percent} %` : stateLabels[upload.state]}</span>
                            ${upload.state === 'waiting' || upload.state === 'sending'
                                  ? html`<button type="button" class="icon-button" data-action="cancel" data-id="${upload.id}" title="Cancel" aria-label="Cancel the upload of ${upload.file.name}"><i class="fa-solid fa-xmark" aria-hidden="true"></i></button>`
                                  : ''}
                        </div>
                        ${upload.state === 'sending' ? html`<progress max="100" value="${percent}" aria-label="${upload.file.name}"></progress>` : ''}
                        <div class="upload-detail muted">${upload.message ?? `${formatBytes(upload.file.size)} into ${upload.directory}`}</div>
                    </li>`;

            })}
        </ul>
    `);

}
