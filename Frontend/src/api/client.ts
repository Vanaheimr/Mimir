import { config } from '../config.ts';
import { encodePath } from './paths.ts';

/** What GET /api/v1/status answers: who the server is, asked before anybody signed in. */
export interface ServerStatus {
    service:    string;
    version:    string;
    hermod:     string | null;
    startedAt:  string;
    timestamp:  string;
}

/** Who is signed in: GET /api/v1/session. */
export interface SessionInfo {
    login:     string;
    groups:    string[];
    /** "session" for this browser's cookie; "basic" for HTTP Basic. */
    via:       'session' | 'basic';
    /** When the session ends unless it is used before. */
    expires?:  string;
    /** How much the login may keep in its private directory - limit null for no quota - and keeps. */
    quota?:    Quota;
}

/** A login's quota, in bytes. */
export interface Quota {
    limit:  number | null;
    used:   number;
}

/** What is at a path of the virtual file system. */
export interface Entry {
    name:       string;
    path:       string;
    /**
     * file and directory are what is on a disk; home is the login's own
     * directory, mount a shared one, virtual a directory the server makes
     * up above the mounts.
     */
    type:       'file' | 'directory' | 'home' | 'mount' | 'virtual';
    modified:   string;
    canWrite:   boolean;
    canRemove:  boolean;
    /** Files only. */
    size?:      number;
    /** Files only: what If-Match and If-None-Match compare. */
    etag?:      string;
    /** Files only, where the server knows it: the SHA-256, as 64 hex digits. */
    sha256?:    string;
}

/** One change on the server, as GET /api/v1/changes and its stream tell it. */
export interface Change {
    type:    'created' | 'changed' | 'removed' | 'moved' | 'rescan';
    path:    string;
    /** Moves only: where it was. */
    from?:   string;
    /** What is there now; not for removed and rescan. */
    entry?:  Entry;
    /** Who changed it. */
    login?:  string;
    time:    string;
}

/** GET /api/v1/list/{path}: the entry, and for a directory what is in it. */
export interface Listing {
    path:      string;
    entry:     Entry;
    entries?:  Entry[];
}

/** A link for people without a login, as its login sees it: GET /api/v1/shares. */
export interface Share {
    id:        string;
    /** What it shares, in the login's view. */
    path:      string;
    created:   string;
    /** When it stops working; null for never. */
    expires:   string | null;
    /** Whether it asks for a password. */
    password:  boolean;
}

/** A share just made: with the token of its link - which the server shows this once. */
export interface CreatedShare extends Share {
    token:  string;
    /** "/s/<token>": the page of the link, on this server. */
    link:   string;
}

/** A file or directory below a link: its path relative to what is shared. */
export interface SharedEntry {
    name:      string;
    path:      string;
    type:      'file' | 'directory';
    modified:  string;
    size?:     number;
    etag?:     string;
}

/** GET /api/v1/shared/{token}: what a link is - before its password only that it asks for one. */
export interface SharedInfo {
    locked:   boolean;
    expires:  string | null;
    entry?:   SharedEntry;
}

/** GET /api/v1/shared/{token}/list/{path}. */
export interface SharedListing {
    path:      string;
    entry:     SharedEntry;
    entries?:  SharedEntry[];
}

/** A request the server answered with something other than 2xx. */
export class ApiError extends Error {

    constructor(public readonly status:  number,
                /** The server's name for it: NotFound, AccessDenied, AlreadyExists, ... */
                public readonly code:    string,
                message:                 string) {
        super(message);
        this.name = 'ApiError';
    }

    get isUnauthorized(): boolean {
        return this.status === 401;
    }

}

async function request<T>(method: string, path: string, body?: BodyInit | null, headers: Record<string, string> = {}): Promise<T> {

    const response = await fetch(config.apiBase + path, {
        method,
        body,
        headers:      { 'Accept': 'application/json', ...headers },
        credentials:  'same-origin'
    });

    if (!response.ok) {

        let code     = String(response.status);
        let message  = `${response.status} ${response.statusText}`;

        try {
            const problem = await response.json() as { error?: string; message?: string };
            code     = problem.error   ?? code;
            message  = problem.message ?? message;
        }
        catch {
            // Not the server's JSON - a proxy's error page, say.
        }

        throw new ApiError(response.status, code, message);

    }

    return response.status === 204
               ? undefined as T
               : await response.json() as T;

}

/** How an upload goes: what is sent so far, of how much. */
export type UploadProgress = (sent: number, total: number) => void;

export interface UploadOptions {
    /** Over a file that is there already; without it, such an upload fails with AlreadyExists. */
    overwrite?:   boolean;
    onProgress?:  UploadProgress;
    signal?:      AbortSignal;
}

/**
 * PUT with XMLHttpRequest rather than fetch: only XMLHttpRequest says how
 * far an upload has got, and an upload of gigabytes without that is a
 * spinner nobody trusts.
 */
function put(path: string, content: Blob, options: UploadOptions): Promise<Entry> {

    return new Promise<Entry>((resolve, reject) => {

        const xhr = new XMLHttpRequest();

        xhr.open('PUT', config.apiBase + path);
        xhr.setRequestHeader('Accept', 'application/json');

        if (!options.overwrite)
            xhr.setRequestHeader('If-None-Match', '*');

        xhr.upload.onprogress = event => options.onProgress?.(event.loaded, event.lengthComputable ? event.total : content.size);

        xhr.onload = () => {

            let body: Record<string, unknown> = {};

            try {
                body = JSON.parse(xhr.responseText) as Record<string, unknown>;
            }
            catch {
                // Not the server's JSON.
            }

            if (xhr.status >= 200 && xhr.status < 300)
                resolve(body as unknown as Entry);

            else if (xhr.status === 412)
                reject(new ApiError(412, 'AlreadyExists', 'There is a file of this name already.'));

            else
                reject(new ApiError(xhr.status,
                                    typeof body['error']   === 'string' ? body['error']   : String(xhr.status),
                                    typeof body['message'] === 'string' ? body['message'] : `${xhr.status} ${xhr.statusText}`));

        };

        xhr.onerror  = () => reject(new ApiError(0, 'NetworkError', 'The connection to the server broke off.'));
        xhr.onabort  = () => reject(new DOMException('The upload was cancelled.', 'AbortError'));

        if (options.signal?.aborted) {
            reject(new DOMException('The upload was cancelled.', 'AbortError'));
            return;
        }

        options.signal?.addEventListener('abort', () => xhr.abort(), { once: true });

        xhr.send(content);

    });

}

function json(value: unknown): [string, Record<string, string>] {
    return [JSON.stringify(value), { 'Content-Type': 'application/json' }];
}

export const api = {

    status:        (): Promise<ServerStatus> =>
                       request('GET', '/status'),

    signIn:        (login: string, password: string): Promise<SessionInfo> =>
                       request('POST', '/session', ...json({ login, password })),

    session:       (): Promise<SessionInfo> =>
                       request('GET', '/session'),

    signOut:       (): Promise<void> =>
                       request('DELETE', '/session'),

    /** The changes as Server-Sent Events, for an EventSource. */
    changesStreamURL: (): string =>
                       config.apiBase + '/changes/stream',

    list:          (path: string): Promise<Listing> =>
                       request('GET', '/list' + encodePath(path)),

    /** Where a file is downloaded from - for a link, an <img>, a <video>. */
    fileURL:       (path: string, download = false): string =>
                       config.apiBase + '/files' + encodePath(path) + (download ? '?download' : ''),

    /** A file uploaded; over one that is there only with overwrite. */
    upload:        (path: string, content: Blob, options: UploadOptions = {}): Promise<Entry> =>
                       put('/files' + encodePath(path), content, options),

    /**
     * Whether there is a file at the path. Asked before an upload that must
     * not replace one: the server answers such a PUT before it has read the
     * body, and a browser that is still sending then sees a broken
     * connection rather than the answer.
     */
    exists:        async (path: string): Promise<boolean> => {
                       const response = await fetch(config.apiBase + '/files' + encodePath(path), { method: 'HEAD', credentials: 'same-origin' });
                       if (response.status === 404)
                           return false;
                       if (response.ok || response.status === 409)
                           return true;
                       throw new ApiError(response.status, String(response.status), `${response.status} ${response.statusText}`);
                   },

    /** The content of a file as text - for a preview, so only for small ones. */
    text:          async (path: string): Promise<string> => {
                       const response = await fetch(config.apiBase + '/files' + encodePath(path), { credentials: 'same-origin' });
                       if (!response.ok)
                           throw new ApiError(response.status, String(response.status), `${response.status} ${response.statusText}`);
                       return await response.text();
                   },

    createFolder:  (path: string): Promise<Entry> =>
                       request('POST', '/folders' + encodePath(path)),

    remove:        (path: string, recursive = false): Promise<void> =>
                       request('DELETE', '/files' + encodePath(path) + (recursive ? '?recursive' : '')),

    move:          (from: string, to: string, overwrite = false): Promise<Entry> =>
                       request('POST', '/move', ...json({ from, to, overwrite })),

    shares:        async (): Promise<Share[]> =>
                       (await request<{ shares: Share[] }>('GET', '/shares')).shares,

    /** A new link; expires an ISO date or null, password null or "" for none. */
    createShare:   (path: string, expires: string | null, password: string | null): Promise<CreatedShare> =>
                       request('POST', '/shares', ...json({ path, expires, password })),

    removeShare:   (id: string): Promise<void> =>
                       request('DELETE', '/shares/' + encodeURIComponent(id)),

    /** What a visitor without a login does with a link. */
    shared: {

        info:      (token: string): Promise<SharedInfo> =>
                       request('GET', '/shared/' + encodeURIComponent(token)),

        list:      (token: string, path: string): Promise<SharedListing> =>
                       request('GET', '/shared/' + encodeURIComponent(token) + '/list' + encodePath(path)),

        /** The password of a link: a cookie that opens it in this browser. */
        unlock:    (token: string, password: string): Promise<void> =>
                       request('POST', '/shared/' + encodeURIComponent(token) + '/unlock', ...json({ password })),

        fileURL:   (token: string, path: string, download = false): string =>
                       config.apiBase + '/shared/' + encodeURIComponent(token) + '/files' + encodePath(path) + (download ? '?download' : '')

    }

};
