// One file on its way to the server, in pieces, over a connection that may
// break: after a break the server is asked how much of it arrived, and the
// rest is sent. Gigabytes over a train's Wi-Fi arrive like that, where one
// request for all of it never would.

import { api, ApiError, send, type SentAnswer } from '../api/client.ts';
import { isPassing, maxAttempts, pieceEnd, retryDelay } from './logic.ts';

export interface Transfer {
    file:        Blob;
    /** Begins the upload; its id. */
    begin:       () => Promise<string>;
    /** Where the pieces of an upload go, below the API. */
    urlOf:       (id: string) => string;
    /** The upload to go on with, begun earlier; null for a new one. */
    id:          string | null;
    /** What to remember: the id of an upload begun, null once there is none any more. */
    onId:        (id: string | null) => void;
    onProgress:  (sent: number) => void;
    /** Why nothing is moving at the moment; null once it is again. */
    onWaiting:   (why: string | null) => void;
    /** Whether the file is there by now, asked where the answer to its last piece got lost. */
    arrived:     () => Promise<boolean>;
    signal:      AbortSignal;
}

/** Sends the file; rejects with an ApiError, or an AbortError where it was cancelled. */
export async function transfer(how: Transfer): Promise<void> {

    const size       = how.file.size;
    let   id         = how.id;
    let   offset     = 0;
    let   asked      = id === null;
    let   sentAll    = false;
    let   attempts   = 0;

    for (;;) {

        how.signal.throwIfAborted();

        try
        {

            if (id === null) {
                id      = await how.begin();
                offset  = 0;
                asked   = true;
                sentAll = false;
                how.onId(id);
            }

            if (!asked) {
                const there = await api.uploadOffset(how.urlOf(id));
                if (there !== offset)
                    attempts = 0;
                offset  = there;
                asked   = true;
                how.onProgress(offset);
            }

            const from    = offset;
            const end     = pieceEnd(from, size);
            const last    = end === size;

            how.onWaiting(null);

            if (last)
                sentAll = true;

            const answer: SentAnswer = await send('PATCH', how.urlOf(id), how.file.slice(from, end), {
                headers:     { 'Upload-Offset': String(from), 'Upload-Complete': last ? '?1' : '?0' },
                onProgress:  sent => how.onProgress(from + sent),
                signal:      how.signal
            });

            attempts  = 0;
            offset    = end;
            how.onProgress(offset);

            // Only the last piece is answered with what became of it.
            if (last && answer.status === 200) {
                how.onId(null);
                return;
            }

        }
        catch (error)
        {

            if (!(error instanceof ApiError))
                throw error;

            // Forgotten: given up, a day old, or the server began anew - or
            // finished, and only its answer got lost.
            if (error.status === 404 && id !== null) {

                how.onId(null);
                id = null;

                if (sentAll && await how.arrived().catch(() => false))
                    return;

                if (++attempts > maxAttempts)
                    throw error;

                continue;

            }

            if (error.code === 'OffsetMismatch' || error.code === 'UploadBusy' || error.code === 'Interrupted' || isPassing(error.status)) {

                if (++attempts > maxAttempts)
                    throw error;

                asked = id === null;

                if (error.code !== 'OffsetMismatch') {
                    how.onWaiting(error.status === 0 ? 'The connection broke off; trying again …' : 'The server is busy; trying again …');
                    await pause(retryDelay(attempts), how.signal);
                }

                continue;

            }

            throw error;

        }

    }

}

/** A wait that ends early once the browser says that it is online again. */
export function pause(milliseconds: number, signal: AbortSignal): Promise<void> {

    return new Promise((resolve, reject) => {

        const done = (): void => {
            clearTimeout(timer);
            window.removeEventListener('online', done);
            signal.removeEventListener('abort', aborted);
            resolve();
        };

        const aborted = (): void => {
            done();
            reject(signal.reason as Error);
        };

        const timer = setTimeout(done, milliseconds);

        window.addEventListener('online', done);
        signal.addEventListener('abort', aborted);

    });

}
