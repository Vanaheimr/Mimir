import { config } from '../config.ts';
import { encodePath } from './paths.ts';

/** What GET /api/v1/status answers: who the server is, asked before anybody signed in. */
export interface ServerStatus {
    service:    string;
    version:    string;
    hermod:     string | null;
    /** Whether one signs in with a passkey here: not where the server is at an address rather than a name. */
    passkeys?:  boolean;
    startedAt:  string;
    timestamp:  string;
}

/** Who is signed in: GET /api/v1/session. */
export interface SessionInfo {
    login:     string;
    groups:    string[];
    /** "session" for this browser's cookie, "passkey" where a passkey began it; "basic" for HTTP Basic. */
    via:       'session' | 'passkey' | 'key' | 'basic' | 'totp';
    /** Whether the login has a password - which it can change then. */
    password?: boolean;
    /** Whether this server keeps passkeys. */
    passkeys?: boolean;
    /** Whether the login administers the server here. */
    admin?:    boolean;
    /** For how many days what was removed or replaced can be had back; 0 for not at all. */
    keepDays?: number;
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
    /** "drop" for a letter box: whoever has the link puts files in, and sees nothing. */
    kind?:      'read' | 'drop';
    /** Letter boxes only: what visitors read above it. */
    label?:     string | null;
    /** Letter boxes only: how much may arrive, in bytes; null for as much as there is room for. */
    maxBytes?:  number | null;
    /** Letter boxes only: how much arrived. */
    received?:  number;
}

/** What a new letter box is. */
export interface LetterBox {
    label:     string | null;
    maxBytes:  number | null;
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
    kind?:    'read' | 'drop';
    label?:   string | null;
    entry?:   SharedEntry;
}

/** GET /api/v1/shared/{token}/list/{path}. */
export interface SharedListing {
    path:      string;
    entry:     SharedEntry;
    entries?:  SharedEntry[];
}

/** An old version of a file, or something in the trash. */
export interface Kept {
    id:          string;
    name:        string;
    /** Where it was. */
    path:        string;
    type:        'file' | 'directory';
    size:        number;
    modified:    string;
    /** When it was replaced or removed. */
    until:       string;
    /** Who did that. */
    by:          string | null;
    canRestore:  boolean;
}

/** GET /api/v1/versions/{path}. */
export interface VersionList {
    path:      string;
    keepDays:  number;
    versions:  Kept[];
}

/** GET /api/v1/trash. */
export interface TrashList {
    path:      string;
    keepDays:  number;
    entries:   Kept[];
}

/** One of the login's passkeys. */
export interface PasskeyInfo {
    id:        string;
    name:      string;
    /** The host name it works at. */
    domain:    string;
    created:   string;
    lastUsed:  string | null;
    synced:    boolean;
}

/** What the browser is to ask an authenticator for, and what the answer is called. */
export interface Ceremony {
    ceremony:  string;
    options:   Record<string, unknown>;
}

/** A login, as those who administer the server see it. */
export interface AdminAccount {
    login:       string;
    groups:      string[];
    created:     string;
    password:    boolean;
    quota:       number | null;
    used:        number;
    sshKeys:     number;
    totp:        boolean;
    passkeys:    number;
    sessions:    number;
    /** The password the server made up: in the answer to that request, and never again. */
    generated?:  string;
}

export interface AdminAccounts {
    /** The group whose logins administer the server. */
    group:              string;
    minPasswordLength:  number;
    accounts:           AdminAccount[];
}

export interface AccountChange {
    password?:  string;
    generate?:  boolean;
    groups?:    string[];
    quota?:     number | null;
}

export interface Grant {
    /** A login, "@" and a group, or "*" for everybody. */
    principal:  string;
    access:     'r' | 'rw';
}

export interface AdminMount {
    path:       string;
    directory:  string;
    /** Whether the directory is there. */
    available:  boolean;
    grants:     Grant[];
}

export interface AdminMounts {
    dataDirectory:  string;
    mounts:         AdminMount[];
}

export interface AdminPeer {
    name:         string;
    url:          string;
    node:         string | null;
    behind:       number;
    lastContact:  string | null;
    lastError:    string | null;
    applied:      number;
    conflicts:    number;
}

export interface AdminPeers {
    /** Whether this server replicates at all. */
    available:    boolean;
    node:         string | null;
    /** Where the others find this one. */
    url:          string;
    /** What they pin, where nobody vouches for its certificate. */
    certificate:  string | null;
    peers:        AdminPeer[];
    /** The secret the server made up: in the answer to that request, and never again. */
    secret?:      string;
    /** After a sync: what did not work. */
    problem?:     string;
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

    let response: Response;

    try {
        response = await fetch(config.apiBase + path, {
            method,
            body,
            headers:      { 'Accept': 'application/json', ...headers },
            credentials:  'same-origin'
        });
    }
    catch {
        throw new ApiError(0, 'NetworkError', 'The server did not answer. Is it running, and are you online?');
    }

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

/** What came back for something sent: the status, and the JSON of it. */
export interface SentAnswer {
    status:  number;
    body:    Record<string, unknown>;
}

/**
 * XMLHttpRequest rather than fetch: only XMLHttpRequest says how far an
 * upload has got, and an upload of gigabytes without that is a spinner
 * nobody trusts.
 */
export function send(method: 'PUT' | 'PATCH', path: string, content: Blob,
                     options: { headers?: Record<string, string>; onProgress?: UploadProgress; signal?: AbortSignal }): Promise<SentAnswer> {

    return new Promise<SentAnswer>((resolve, reject) => {

        const xhr = new XMLHttpRequest();

        xhr.open(method, config.apiBase + path);
        xhr.setRequestHeader('Accept', 'application/json');

        for (const [name, value] of Object.entries(options.headers ?? {}))
            xhr.setRequestHeader(name, value);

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
                resolve({ status: xhr.status, body });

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

/** A file in one request; over one that is there already only with overwrite. */
async function put(path: string, content: Blob, options: UploadOptions): Promise<Entry> {
    return (await send('PUT', path, content, { ...options, headers: options.overwrite ? {} : { 'If-None-Match': '*' } })).body as unknown as Entry;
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

    /** What to ask for a passkey with, to sign in. */
    passkeySignInOptions: (): Promise<Ceremony> =>
                       request('POST', '/session/passkey/options'),

    signInWithPasskey: (ceremony: string, credential: unknown): Promise<SessionInfo> =>
                       request('POST', '/session/passkey', ...json({ ceremony, credential })),

    /** Another password; how many other browsers were signed out by it. */
    changePassword: async (current: string, next: string): Promise<number> =>
                       (await request<{ ended: number }>('POST', '/session/password', ...json({ current, new: next }))).ended,

    passkeys:      (): Promise<{ domain: string | null; passkeys: PasskeyInfo[] }> =>
                       request('GET', '/passkeys'),

    /** What to ask for a new passkey with; the password says that it is not just anybody at this browser. */
    passkeyOptions: (password: string): Promise<Ceremony> =>
                       request('POST', '/passkeys/options', ...json({ password })),

    addPasskey:    (ceremony: string, name: string, credential: unknown): Promise<PasskeyInfo> =>
                       request('POST', '/passkeys', ...json({ ceremony, name, credential })),

    removePasskey: (id: string): Promise<void> =>
                       request('DELETE', '/passkeys/' + encodeURIComponent(id)),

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

    /** An upload to be sent in pieces; its id. */
    beginUpload:   async (path: string, length: number, overwrite: boolean): Promise<string> => {
                       const [body, headers] = json({ path, length });
                       return (await request<{ id: string }>('POST', '/uploads', body, overwrite ? headers : { ...headers, 'If-None-Match': '*' })).id;
                   },

    /** How much of an upload arrived. */
    uploadOffset:  async (upload: string): Promise<number> =>
                       (await request<{ offset: number }>('GET', upload)).offset,

    /** An upload given up. */
    cancelUpload:  (upload: string): Promise<void> =>
                       request('DELETE', upload),

    /** How large the file at the path is; null for none. */
    sizeOf:        async (path: string): Promise<number | null> => {
                       const response = await fetch(config.apiBase + '/files' + encodePath(path), { method: 'HEAD', credentials: 'same-origin' });
                       return response.ok ? Number(response.headers.get('Content-Length')) : null;
                   },

    versions:      (path: string): Promise<VersionList> =>
                       request('GET', '/versions' + encodePath(path)),

    /** Where an old version is downloaded from. */
    versionURL:    (path: string, id: string): string =>
                       config.apiBase + '/versions' + encodePath(path) + '?id=' + encodeURIComponent(id),

    restoreVersion: (path: string, id: string): Promise<Entry> =>
                       request('POST', '/versions' + encodePath(path), ...json({ restore: id })),

    trash:         (): Promise<TrashList> =>
                       request('GET', '/trash'),

    restoreTrash:  (id: string, below = '/'): Promise<Entry> =>
                       request('POST', '/trash' + encodePath(below), ...json({ restore: id })),

    /** Gone for good: one thing, or - without an id - everything. */
    purgeTrash:    (id: string | null): Promise<void> =>
                       request('DELETE', '/trash' + (id === null ? '?all' : '?id=' + encodeURIComponent(id))),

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
    createShare:   (path: string, expires: string | null, password: string | null, letterBox: LetterBox | null = null): Promise<CreatedShare> =>
                       request('POST', '/shares', ...json({ path, expires, password, ...(letterBox ? { kind: 'drop', ...letterBox } : {}) })),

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

        /** A file to be put into a letter box in pieces; its id. */
        beginUpload: async (token: string, name: string, length: number): Promise<string> =>
                       (await request<{ id: string }>('POST', '/shared/' + encodeURIComponent(token) + '/uploads', ...json({ name, length }))).id,

        fileURL:   (token: string, path: string, download = false): string =>
                       config.apiBase + '/shared/' + encodeURIComponent(token) + '/files' + encodePath(path) + (download ? '?download' : '')

    },

    /** What those who administer the server do. */
    admin: {

        /** The password once more: changes need one given lately. */
        confirm:        (password: string): Promise<void> =>
                            request('POST', '/admin/confirm', ...json({ password })),

        accounts:       (): Promise<AdminAccounts> =>
                            request('GET', '/admin/accounts'),

        addAccount:     (login: string, account: AccountChange): Promise<AdminAccount> =>
                            request('POST', '/admin/accounts', ...json({ login, ...account })),

        changeAccount:  (login: string, change: AccountChange): Promise<AdminAccount> =>
                            request('PATCH', '/admin/accounts/' + encodeURIComponent(login), ...json(change)),

        removeAccount:  (login: string): Promise<void> =>
                            request('DELETE', '/admin/accounts/' + encodeURIComponent(login)),

        endSessions:    (login: string): Promise<void> =>
                            request('DELETE', '/admin/accounts/' + encodeURIComponent(login) + '/sessions'),

        mounts:         (): Promise<AdminMounts> =>
                            request('GET', '/admin/mounts'),

        addMount:       (path: string, directory: string, create: boolean, grants: Grant[]): Promise<AdminMount> =>
                            request('POST', '/admin/mounts', ...json({ path, directory, create, grants })),

        setGrants:      (path: string, grants: Grant[]): Promise<AdminMount> =>
                            request('PATCH', '/admin/mounts' + encodePath(path), ...json({ grants })),

        removeMount:    (path: string): Promise<void> =>
                            request('DELETE', '/admin/mounts' + encodePath(path)),

        peers:          (): Promise<AdminPeers> =>
                            request('GET', '/admin/peers'),

        addPeer:        (peer: { name: string; url: string; secret?: string; certificate?: string }): Promise<AdminPeers> =>
                            request('POST', '/admin/peers', ...json(peer)),

        removePeer:     (name: string): Promise<void> =>
                            request('DELETE', '/admin/peers/' + encodeURIComponent(name)),

        syncPeers:      (): Promise<AdminPeers> =>
                            request('POST', '/admin/peers/sync')

    }

};
