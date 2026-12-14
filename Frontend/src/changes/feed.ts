// The changes on the server, as they happen: one stream of Server-Sent
// Events per page while somebody is signed in, shared by everything on the
// page that shows files. The browser reconnects on its own, and sends the
// id of the last event it got, so that nothing in between is missed.

import { api, type Change } from '../api/client.ts';

type Listener = (changes: Change[]) => void;

const listeners = new Set<Listener>();

let source:   EventSource | null = null;
let failures  = 0;
let reopened  = false;

function publish(changes: Change[]): void {
    for (const listener of listeners)
        listener(changes);
}

function open(): void {

    if (source !== null)
        return;

    source = new EventSource(api.changesStreamURL());

    source.addEventListener('changes', event => {

        failures = 0;

        try {
            publish((JSON.parse((event as MessageEvent<string>).data) as { changes: Change[] }).changes);
        }
        catch {
            // Not what the server sends.
        }

    });

    // The changes since the last event are not known any more - the server
    // was restarted: everything shown may be different.
    source.addEventListener('reset', () => {
        failures = 0;
        publish([ { type: 'rescan', path: '/', time: new Date().toISOString() } ]);
    });

    // A stream begun anew, rather than taken up by the browser where it
    // broke off, does not know what changed in between.
    source.addEventListener('hello', () => {
        failures = 0;
        if (reopened)
            publish([ { type: 'rescan', path: '/', time: new Date().toISOString() } ]);
        reopened = false;
    });

    source.addEventListener('error', () => {

        // CONNECTING: the browser tries again by itself. CLOSED: the server
        // answered with something other than a stream - signed out, most
        // likely; whoever needs to will notice at its next request.
        if (source?.readyState === EventSource.CLOSED) {

            source = null;

            // Not more often than every few seconds, and less often the more
            // it fails.
            if (++failures <= 5)
                setTimeout(() => {
                    if (listeners.size > 0) {
                        reopened = true;
                        open();
                    }
                }, 2000 * failures);

        }

    });

}

function close(): void {
    source?.close();
    source = null;
}

export const changes = {

    /** The changes as they come; returns the way to stop listening. */
    subscribe(listener: Listener): () => void {

        listeners.add(listener);
        open();

        return () => {
            listeners.delete(listener);
            if (listeners.size === 0)
                close();
        };

    }

};
