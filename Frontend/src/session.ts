// Who is signed in, for the parts of the page that show it. The server is
// the one that knows: this is only what it said last.

import { api, ApiError, type SessionInfo } from './api/client.ts';

type Listener = (current: SessionInfo | null) => void;

let current: SessionInfo | null = null;
let asked = false;
const listeners = new Set<Listener>();

function publish(info: SessionInfo | null): void {

    current  = info;
    asked    = true;

    for (const listener of listeners)
        listener(current);

}

export const session = {

    get current(): SessionInfo | null {
        return current;
    },

    /** Whether the server was asked at all yet, or told this page. */
    get asked(): boolean {
        return asked;
    },

    /** Ask the server; null when nobody is signed in. */
    async refresh(): Promise<SessionInfo | null> {

        try
        {
            publish(await api.session());
        }
        catch (error)
        {
            if (error instanceof ApiError && error.isUnauthorized)
                publish(null);
            else
                throw error;
        }

        return current;

    },

    async signIn(login: string, password: string): Promise<SessionInfo> {
        const info = await api.signIn(login, password);
        publish(info);
        return info;
    },

    /** Signed in some other way: with a passkey. */
    began(info: SessionInfo): void {
        publish(info);
    },

    async signOut(): Promise<void> {
        try {
            await api.signOut();
        }
        finally {
            publish(null);
        }
    },

    /** The server said 401 to something: the session is over. */
    ended(): void {
        publish(null);
    },

    subscribe(listener: Listener): () => void {
        listeners.add(listener);
        listener(current);
        return () => listeners.delete(listener);
    }

};

export { afterSignIn, signInURL } from './navigation.ts';
